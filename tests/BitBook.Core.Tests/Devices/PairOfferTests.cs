// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;

namespace BitBook.Core.Tests.Devices;

/// <summary>Pairing offers (SPEC §3.5, E9), against <c>encodings.json</c> → <c>pair</c> and <c>derive.json</c> → <c>pair_code</c>.</summary>
public sealed class PairOfferTests
{
    private static readonly JsonElement Vector = TestVectors.Json("encodings.json").GetProperty("pair");
    private static readonly JsonElement Code = TestVectors.Json("derive.json").GetProperty("pair_code");

    [Fact]
    public void TheVectorOfferParsesAndIsWrittenBackByteForByte()
    {
        Assert.True(PairOffer.TryParseUri(Vector.Str("uri"), out PairOffer? offer, out string? error), error);
        Assert.Equal("Pi node", offer.Name);
        Assert.Equal(["192.168.1.30:41641"], offer.Addresses);
        Assert.Equal(Code.Str("token_b64u"), offer.TokenText);
        Assert.Equal(Rfc3339.Parse("2026-09-25T14:42:00Z"), offer.Expires);
        Assert.Contains(offer.Endpoint.ToString(), Code.Str("new_device"), StringComparison.Ordinal);

        Assert.Equal(Vector.Str("json"), offer.ToJson());
        Assert.Equal(Vector.Str("uri"), offer.ToUri());
    }

    [Fact]
    public void BothScreensShowTheVectorCode()
    {
        Assert.True(PairOffer.TryParseUri(Vector.Str("uri"), out PairOffer? offer, out _));
        Assert.Equal(Code.Str("code"), offer.ConfirmationCodeFor(IdentityKey.Parse(Code.Str("identity"))));

        // Another identity sees another code: a photographed offer shows the impostor a code that doesn't match.
        using Ed25519KeyPair impostor = Ed25519KeyPair.Generate();
        Assert.NotEqual(Code.Str("code"), offer.ConfirmationCodeFor(new IdentityKey(impostor.PublicKey)));
    }

    [Fact]
    public void UnknownFieldsAreIgnored()
    {
        Assert.True(PairOffer.TryParseUri(Vector.Str("with_unknown_field"), out PairOffer? offer, out string? error), error);
        Assert.Equal(Vector.Str("uri"), offer.ToUri());
    }

    [Fact]
    public void EveryInvalidVectorIsRefused()
    {
        foreach (JsonElement bad in Vector.GetProperty("invalid").EnumerateArray())
        {
            Assert.False(PairOffer.TryParseUri(bad.Str("uri"), out _, out _), bad.Str("reason"));
        }
    }

    [Fact]
    public void ANewOfferHasARandomTokenAndExpiresIn10Minutes()
    {
        DateTimeOffset now = Rfc3339.Parse("2026-10-21T08:00:00Z");
        Assert.True(PairOffer.TryParseUri(Vector.Str("uri"), out PairOffer? t, out _));
        PairOffer a = PairOffer.Create("Laptop", t.Endpoint, t.Signing, t.Kem, [], now);
        PairOffer b = PairOffer.Create("Laptop", t.Endpoint, t.Signing, t.Kem, [], now);
        Assert.NotEqual(a.TokenText, b.TokenText);
        Assert.Equal(now.AddMinutes(10), a.Expires);
        Assert.True(a.IsExpired(now.AddMinutes(10)));
        Assert.False(a.IsExpired(now.AddMinutes(9)));
        Assert.True(PairOffer.TryParseUri(a.ToUri(), out PairOffer? again, out string? error), error);
        Assert.Equal(a.ToUri(), again.ToUri());
    }

    [Fact]
    public void BadInputsToCreateAreRefused()
    {
        Assert.True(PairOffer.TryParseUri(Vector.Str("uri"), out PairOffer? t, out _));
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        Assert.Throws<ArgumentException>(() => PairOffer.Create("", t.Endpoint, t.Signing, t.Kem, [], now));
        Assert.Throws<ArgumentException>(() => PairOffer.Create(new string('é', 33), t.Endpoint, t.Signing, t.Kem, [], now));
        Assert.Throws<ArgumentException>(() => PairOffer.Create("A", t.Endpoint, t.Signing, t.Kem, ["not an address"], now));
        Assert.Throws<ArgumentException>(() => PairOffer.Create("A", t.Endpoint, t.Signing, t.Kem, [.. Enumerable.Repeat("10.0.0.1:1", 17)], now));
    }

    [Fact]
    public void LongOrHostileInputNeverThrows()
    {
        Assert.False(PairOffer.TryParseUri("bitbook:pair?d=" + new string('A', 5000), out _, out _));
        Assert.False(PairOffer.TryParseUri(null, out _, out _));
        Assert.False(PairOffer.TryParseUri("bitbook:pair?d=", out _, out _));
        Assert.False(PairOffer.TryParseUri("bitbook:pair?d=W10", out _, out _));
        Random random = new(35);
        string uri = Vector.Str("uri");
        for (int i = 0; i < 2000; i++)
        {
            char[] chars = uri.ToCharArray();
            chars[random.Next(chars.Length)] = "AZaz09-_?=:%"[random.Next(12)];
            if (PairOffer.TryParseUri(new string(chars), out PairOffer? mutated, out _))
            {
                Assert.True(PairOffer.TryParseUri(mutated.ToUri(), out PairOffer? again, out string? error), error);
                Assert.Equal(mutated.ToUri(), again.ToUri());
            }
        }
    }
}
