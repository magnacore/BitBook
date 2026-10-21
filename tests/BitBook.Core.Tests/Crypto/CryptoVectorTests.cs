// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Tests.Crypto;

/// <summary>SPEC §2.1–§2.3 primitives against <c>keys.json</c>, <c>derive.json</c> and <c>documents.json</c>.</summary>
public sealed class CryptoVectorTests
{
    private static readonly JsonElement Keys = TestVectors.Json("keys.json");
    private static readonly JsonElement Derive = TestVectors.Json("derive.json");

    [Fact]
    public void Ed25519SeedsGiveTheirPublicKeys()
    {
        foreach (JsonElement user in Keys.GetProperty("users").EnumerateArray())
        {
            AssertEd25519(user.GetProperty("identity"));
            foreach (JsonElement d in user.GetProperty("devices").EnumerateArray())
            {
                AssertEd25519(d.GetProperty("endpoint"));
                AssertEd25519(d.GetProperty("signing"));
            }
        }
    }

    [Fact]
    public void X25519SecretsGiveTheirPublicKeys()
    {
        foreach (JsonElement user in Keys.GetProperty("users").EnumerateArray())
        {
            foreach (JsonElement d in user.GetProperty("devices").EnumerateArray())
            {
                JsonElement kem = d.GetProperty("kem");
                Assert.Equal(kem.Hex("public_hex"), X25519.PublicKeyFromSecret(kem.Hex("secret_hex")).ToArray());
            }
        }
    }

    [Fact]
    public void PublishedPrimitiveVectorsPass()
    {
        JsonElement p = Keys.GetProperty("primitive_checks");
        JsonElement rfc8032 = p.GetProperty("ed25519_rfc8032_test1");
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(rfc8032.Hex("seed_hex"));
        Assert.Equal(rfc8032.Hex("public_hex"), key.PublicKey.ToArray());
        Assert.Equal(rfc8032.Hex("signature_hex"), key.SignRaw(rfc8032.Hex("message_hex")));

        JsonElement rfc7748 = p.GetProperty("x25519_rfc7748_alice");
        Assert.Equal(rfc7748.Hex("public_hex"), X25519.PublicKeyFromSecret(rfc7748.Hex("secret_hex")).ToArray());

        Assert.Equal(p.Str("blake3_empty_hex"), Hashing.Blake3([]).ToHex());
    }

    [Fact]
    public void EveryDeriveKeyVectorMatches()
    {
        int checkedCases = 0;
        foreach (JsonElement c in DeriveCases(Derive))
        {
            Key32 output = Hashing.DeriveKey(c.Str("context"), c.Hex("input_hex"));
            Assert.Equal(c.Str("output_hex"), output.ToHex());
            checkedCases++;
        }

        Assert.True(checkedCases >= 18, $"only {checkedCases} derive cases found");
    }

    [Fact]
    public void EveryContextInTheVectorsIsRegistered()
    {
        foreach (JsonElement c in DeriveCases(Derive))
        {
            Assert.Contains(c.Str("context"), DomainTags.DeriveContexts);
        }
    }

    [Fact]
    public void SixDigitCodesMatchIncludingZeroPadding()
    {
        foreach (string name in new[] { "pair_code", "friend_code", "friend_code_zero_padded" })
        {
            JsonElement c = Derive.GetProperty(name);
            Key32 derived = Hashing.DeriveKey(c.Str("context"), c.Hex("input_hex"));
            Assert.Equal(c.Str("code"), ConfirmationCode.SixDigits(derived));
        }

        Assert.StartsWith("0", Derive.GetProperty("friend_code_zero_padded").Str("code"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheFriendCodeTakesInviterInviteeAndToken()
    {
        JsonElement c = Derive.GetProperty("friend_code");
        byte[] token = Base64Url.Decode(c.Str("token_b64u"));
        Assert.Equal(c.Str("code"), ConfirmationCode.Friend(IdentityKey.Parse(c.Str("inviter")), IdentityKey.Parse(c.Str("invitee")), token));
    }

    [Fact]
    public void EveryDocumentSignatureVerifiesStrictly()
    {
        int verified = 0;
        foreach (JsonElement d in TestVectors.Json("documents.json").GetProperty("documents").EnumerateArray())
        {
            if (!d.TryGetProperty("sig", out JsonElement sig))
            {
                continue;
            }

            Key32 key = AnyKey(d.Str("verify_with"));
            byte[] payload = Encoding.UTF8.GetBytes(d.Str("payload"));
            Assert.True(Ed25519Verifier.Verify(key, d.Str("tag"), payload, SignatureValue.Parse(sig.GetString()!)), d.Str("file"));
            string otherTag = d.Str("tag") == DomainTags.Plugin ? DomainTags.Batch : DomainTags.Plugin;
            Assert.False(Ed25519Verifier.Verify(key, otherTag, payload, SignatureValue.Parse(sig.GetString()!)), "domain separation");
            verified++;
        }

        Assert.True(verified >= 20);
    }

    [Fact]
    public void NonCanonicalSIsRejected()
    {
        JsonElement valid = FindDocument("files/a-audience-main-1.json");
        using JsonDocument malleated = JsonDocument.Parse(TestVectors.Bytes("files/invalid/audience-sig-s-not-canonical.json"));
        SignatureValue sPlusL = SignatureValue.Parse(malleated.RootElement.Str("sig"));
        Key32 key = AnyKey(valid.Str("verify_with"));
        Assert.False(Ed25519Verifier.Verify(key, valid.Str("tag"), Encoding.UTF8.GetBytes(valid.Str("payload")), sPlusL));
    }

    [Fact]
    public void SmallOrderPublicKeyIsRejectedForAnyMessage()
    {
        // The neutral point with R = neutral and S = 0 "verifies" everything under lenient checks (SPEC §2.1).
        byte[] neutral = new byte[32];
        neutral[0] = 1;
        byte[] signature = [.. neutral, .. new byte[32]];
        Assert.False(Ed25519Verifier.Verify(new Key32(neutral), "bitbook/v1/devices", "anything"u8, new SignatureValue(signature)));
    }

    [Fact]
    public void UnregisteredTagsAndContextsAreRefused()
    {
        Assert.Throws<ArgumentException>(() => SigningInput.Build("bitbook/v1/other", "x"u8));
        Assert.Throws<ArgumentException>(() => Hashing.DeriveKey("bitbook/v1/other", "x"u8));
    }

    [Fact]
    public void SigningInputIsTagNulPayload()
    {
        Assert.Equal("bitbook/v1/record\0abc"u8.ToArray(), SigningInput.Build("bitbook/v1/record", "abc"u8));
    }

    [Fact]
    public void SignAndVerifyRoundTrip()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(new byte[32]);
        SignatureValue sig = key.Sign(DomainTags.Record, "hello"u8);
        Assert.True(Ed25519Verifier.Verify(key.PublicKey, DomainTags.Record, "hello"u8, sig));
        Assert.False(Ed25519Verifier.Verify(key.PublicKey, DomainTags.Record, "hellO"u8, sig));
    }

    private static void AssertEd25519(JsonElement k)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(k.Hex("seed_hex"));
        Assert.Equal(k.Hex("public_hex"), key.PublicKey.ToArray());
    }

    private static Key32 AnyKey(string bech)
    {
        string hrp = bech[..bech.LastIndexOf('1')];
        Assert.True(Bech32m.TryDecodeKey(bech, hrp, out Key32 key, out string? error), error);
        return key;
    }

    private static JsonElement FindDocument(string file)
    {
        foreach (JsonElement d in TestVectors.Json("documents.json").GetProperty("documents").EnumerateArray())
        {
            if (d.Str("file") == file)
            {
                return d;
            }
        }

        throw new InvalidOperationException(file);
    }

    /// <summary>Every object in <c>derive.json</c> (at any depth) that has a <c>context</c>.</summary>
    private static IEnumerable<JsonElement> DeriveCases(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("context", out _) && element.TryGetProperty("output_hex", out _))
            {
                yield return element;
            }

            foreach (JsonProperty p in element.EnumerateObject())
            {
                foreach (JsonElement c in DeriveCases(p.Value))
                {
                    yield return c;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                foreach (JsonElement c in DeriveCases(item))
                {
                    yield return c;
                }
            }
        }
    }
}
