// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Tests.Encodings;

/// <summary>SPEC §2.2 encodings against <c>docs/test-vectors/v1/encodings.json</c> and <c>keys.json</c>.</summary>
public sealed class EncodingVectorTests
{
    private static readonly JsonElement Encodings = TestVectors.Json("encodings.json");

    [Fact]
    public void Bech32mValidKeysEncodeAndDecode()
    {
        foreach (JsonElement c in Encodings.GetProperty("bech32m").GetProperty("valid").EnumerateArray())
        {
            string hrp = c.Str("hrp");
            byte[] key = c.Hex("hex");
            Assert.Equal(c.Str("string"), Bech32m.Encode(hrp, key));
            Assert.True(Bech32m.TryDecodeKey(c.Str("string"), hrp, out Key32 decoded, out string? error), error);
            Assert.Equal(key, decoded.ToArray());
        }
    }

    [Fact]
    public void Bech32mInvalidStringsAreRejected()
    {
        foreach (JsonElement c in Encodings.GetProperty("bech32m").GetProperty("invalid").EnumerateArray())
        {
            bool ok = Bech32m.TryDecodeKey(c.Str("string"), c.Str("expected_hrp"), out _, out _);
            Assert.False(ok, c.Str("reason"));
        }
    }

    [Fact]
    public void Bech32mChecksumsOfBip350VectorsAreValid()
    {
        foreach (JsonElement c in Encodings.GetProperty("bech32m").GetProperty("bip350_valid_checksums").EnumerateArray())
        {
            Assert.True(Bech32m.ChecksumIsValid(c.GetString()!), c.GetString());
        }
    }

    [Fact]
    public void EveryKeyInKeysJsonParsesToItsTypedKey()
    {
        foreach (JsonElement user in TestVectors.Json("keys.json").GetProperty("users").EnumerateArray())
        {
            JsonElement id = user.GetProperty("identity");
            Assert.Equal(id.Hex("public_hex"), IdentityKey.Parse(id.Str("bech32m")).Key.ToArray());
            foreach (JsonElement d in user.GetProperty("devices").EnumerateArray())
            {
                Assert.Equal(d.GetProperty("endpoint").Hex("public_hex"), EndpointKey.Parse(d.GetProperty("endpoint").Str("bech32m")).Key.ToArray());
                Assert.Equal(d.GetProperty("signing").Hex("public_hex"), SigningKey.Parse(d.GetProperty("signing").Str("bech32m")).Key.ToArray());
                Assert.Equal(d.GetProperty("kem").Hex("public_hex"), KemKey.Parse(d.GetProperty("kem").Str("bech32m")).Key.ToArray());
            }
        }
    }

    [Fact]
    public void TypedKeysRefuseTheWrongHrp()
    {
        string signing = TestVectors.Json("keys.json").GetProperty("users")[0].GetProperty("devices")[0].GetProperty("signing").Str("bech32m");
        Assert.False(IdentityKey.TryParse(signing, out _));
        Assert.Throws<FormatException>(() => EndpointKey.Parse(signing));
        Assert.Equal(signing, SigningKey.Parse(signing).ToString());
    }

    [Fact]
    public void Base64UrlCasesRoundTrip()
    {
        foreach (JsonElement c in Encodings.GetProperty("base64url").EnumerateArray())
        {
            byte[] bytes = c.Hex("hex");
            Assert.Equal(c.Str("base64url"), Base64Url.Encode(bytes));
            Assert.Equal(bytes, Base64Url.Decode(c.Str("base64url")));
        }
    }

    [Theory]
    [InlineData("AA==", "padding")]
    [InlineData("A+8", "standard alphabet")]
    [InlineData("A/8", "standard alphabet")]
    [InlineData("AB", "non-zero trailing bits (only 'AA' encodes the byte 0x00)")]
    [InlineData("A", "a length of 1 mod 4 can't be valid")]
    [InlineData("AA A", "whitespace")]
    public void Base64UrlRejectsNonCanonicalInput(string text, string reason)
    {
        Assert.False(Base64Url.TryDecode(text, out _), reason);
    }

    [Fact]
    public void HashStringMatchesVector()
    {
        JsonElement c = Encodings.GetProperty("hash_string");
        HashValue hash = Hashing.Blake3(System.Text.Encoding.UTF8.GetBytes(c.Str("input_utf8")));
        Assert.Equal(c.Str("value"), hash.ToString());
        Assert.Equal(hash, HashValue.Parse(c.Str("value")));
    }

    [Theory]
    [InlineData("blake3:AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADC112B7CC9A93CAE41F3262")]
    [InlineData("sha256:af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262")]
    [InlineData("blake3:af1349b9")]
    [InlineData("af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262")]
    public void HashStringsAreStrict(string text)
    {
        Assert.False(HashValue.TryParse(text, out _));
    }

    [Fact]
    public void UlidCasesEncodeAndParse()
    {
        foreach (JsonElement c in Encodings.GetProperty("ulid").EnumerateArray())
        {
            long ms = c.GetProperty("unix_ms").GetInt64();
            Assert.Equal(ms, Rfc3339.Parse(c.Str("time")).ToUnixTimeMilliseconds());
            Ulid ulid = Ulid.FromParts(ms, c.Hex("random_hex"));
            Assert.Equal(c.Str("ulid"), ulid.ToString());
            Assert.Equal(ulid, Ulid.Parse(c.Str("ulid")));
            Assert.Equal(ms, ulid.UnixTimeMilliseconds);
        }
    }

    [Fact]
    public void NonCanonicalUlidsAreRejected()
    {
        foreach (JsonElement c in Encodings.GetProperty("ulid_invalid").EnumerateArray())
        {
            Assert.False(Ulid.TryParse(c.Str("string"), out _), c.Str("reason"));
        }
    }

    [Fact]
    public void UlidsOrderLikeTheirStrings()
    {
        Ulid early = Ulid.FromParts(1, new byte[10]);
        Ulid late = Ulid.FromParts(2, new byte[10]);
        Assert.True(early.CompareTo(late) < 0);
        Assert.True(string.CompareOrdinal(early.ToString(), late.ToString()) < 0);
    }

    [Fact]
    public void TimestampsAreSecondPrecisionUtcWithZ()
    {
        JsonElement t = Encodings.GetProperty("timestamps");
        foreach (JsonElement v in t.GetProperty("valid").EnumerateArray())
        {
            Assert.Equal(v.GetString(), Rfc3339.Format(Rfc3339.Parse(v.GetString()!)));
        }

        foreach (JsonElement v in t.GetProperty("invalid").EnumerateArray())
        {
            Assert.False(Rfc3339.TryParse(v.GetString()!, out _), v.GetString());
        }
    }

    [Fact]
    public void SignatureStringsAreStrict()
    {
        string sig = "ed25519:" + Base64Url.Encode(new byte[64]);
        Assert.Equal(sig, SignatureValue.Parse(sig).ToString());
        Assert.False(SignatureValue.TryParse("ed25519:" + Base64Url.Encode(new byte[63]), out _));
        Assert.False(SignatureValue.TryParse("ed448:" + Base64Url.Encode(new byte[64]), out _));
        Assert.False(SignatureValue.TryParse(sig + "=", out _));
    }
}
