// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Encodings;
using BitBook.Core.Invites;

namespace BitBook.Core.Tests.Invites;

/// <summary>Face-to-face invites (SPEC §9.2, E8), against <c>encodings.json</c> → <c>invite</c>.</summary>
public sealed class InviteTests
{
    private static readonly JsonElement Vector = TestVectors.Json("encodings.json").GetProperty("invite");

    [Fact]
    public void TheVectorInviteParsesAndIsWrittenBackByteForByte()
    {
        Assert.True(Invite.TryParseUri(Vector.Str("uri"), out Invite? invite, out string? error), error);
        Assert.Equal("Alice", invite.Name);
        Assert.Equal(IdentityKey.Parse("bb1yczn0lgzf9xdtnaud35n5zxruky80acte5sxzzfze7aa5278prvq6ex8l2"), invite.Identity);
        Assert.Equal(["192.168.1.20:41641", "[2001:db8::7]:41641"], invite.Addresses);
        Assert.Equal(new Uri("https://relay.example.org"), invite.Relay);
        Assert.Equal(16, invite.Token.Length);
        Assert.Equal(Rfc3339.Parse("2026-09-26T10:00:00Z"), invite.Expires);

        Assert.Equal(Vector.Str("json"), invite.ToJson());
        Assert.Equal(Vector.Str("uri"), invite.ToUri());
    }

    [Fact]
    public void UnknownFieldsAreIgnored()
    {
        Assert.True(Invite.TryParseUri(Vector.Str("with_unknown_field"), out Invite? invite, out string? error), error);
        Assert.Equal(Vector.Str("uri"), invite.ToUri());
    }

    [Fact]
    public void EveryInvalidVectorIsRefused()
    {
        foreach (JsonElement bad in Vector.GetProperty("invalid").EnumerateArray())
        {
            Assert.False(Invite.TryParseUri(bad.Str("uri"), out _, out _), bad.Str("reason"));
        }
    }

    [Fact]
    public void ANewInviteHasARandomTokenAndExpiresIn24HoursByDefault()
    {
        DateTimeOffset now = Rfc3339.Parse("2026-10-21T08:00:00Z");
        Assert.True(Invite.TryParseUri(Vector.Str("uri"), out Invite? template, out _));
        Invite a = Invite.Create(template.Identity, "Alice", template.Endpoints, [], null, now);
        Invite b = Invite.Create(template.Identity, "Alice", template.Endpoints, [], null, now);
        Assert.NotEqual(a.TokenText, b.TokenText);
        Assert.Equal(now.AddHours(24), a.Expires);
        Assert.Null(a.Relay);

        // No relay is written as null and read back.
        Assert.Contains("\"relay\":null", a.ToJson(), StringComparison.Ordinal);
        Assert.True(Invite.TryParseUri(a.ToUri(), out Invite? again, out string? error), error);
        Assert.Equal(a.ToUri(), again.ToUri());
        Assert.True(a.IsExpired(now.AddHours(24)));
        Assert.False(a.IsExpired(now.AddHours(23)));
    }

    [Fact]
    public void BadInputsToCreateAreRefused()
    {
        Assert.True(Invite.TryParseUri(Vector.Str("uri"), out Invite? t, out _));
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        Assert.Throws<ArgumentException>(() => Invite.Create(t.Identity, "", t.Endpoints, [], null, now));
        Assert.Throws<ArgumentException>(() => Invite.Create(t.Identity, new string('é', 33), t.Endpoints, [], null, now));
        Assert.Throws<ArgumentException>(() => Invite.Create(t.Identity, "A", [], [], null, now));
        Assert.Throws<ArgumentException>(() => Invite.Create(t.Identity, "A", t.Endpoints, ["not an address"], null, now));
        Assert.Throws<ArgumentException>(() => Invite.Create(t.Identity, "A", t.Endpoints, [], new Uri("http://relay.example.org"), now));
    }

    [Fact]
    public void LongOrHostileInputNeverThrows()
    {
        Assert.False(Invite.TryParseUri("bitbook:invite?d=" + new string('A', 5000), out _, out _));
        Assert.False(Invite.TryParseUri("", out _, out _));
        Assert.False(Invite.TryParseUri("bitbook:invite?d=", out _, out _));
        Assert.False(Invite.TryParseUri("bitbook:invite?d=W10", out _, out _)); // "[]": not an object
        Random random = new(25);
        string uri = Vector.Str("uri");
        for (int i = 0; i < 2000; i++)
        {
            char[] chars = uri.ToCharArray();
            chars[random.Next(chars.Length)] = "AZaz09-_?=:%"[random.Next(12)];
            if (Invite.TryParseUri(new string(chars), out Invite? mutated, out _))
            {
                // Whatever parses writes back to something that parses to the same invite.
                Assert.True(Invite.TryParseUri(mutated.ToUri(), out Invite? again, out string? error), error);
                Assert.Equal(mutated.ToUri(), again.ToUri());
            }
        }
    }
}
