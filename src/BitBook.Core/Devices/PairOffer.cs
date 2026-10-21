// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Invites;
using BitBook.Core.Messages;

namespace BitBook.Core.Devices;

/// <summary>
/// A new device's pairing offer (SPEC §3.5, E9): shown as a QR code holding <c>bitbook:pair?d=&lt;base64url(JSON)&gt;</c>
/// and scanned by an existing device of the same user. Like an invite it isn't signed (the physical scan and the
/// confirmation code authenticate it), and its token is single-use and expires.
/// </summary>
public sealed class PairOffer
{
    /// <summary>The URI prefix.</summary>
    public const string UriPrefix = "bitbook:pair?d=";

    /// <summary>The longest URI read.</summary>
    public const int MaxUriLength = 4096;

    /// <summary>How long a new offer is valid (SPEC §3.5).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private const int TokenBytes = 16;

    private PairOffer(string name, EndpointKey endpoint, SigningKey signing, KemKey kem, IReadOnlyList<string> addresses, byte[] token, DateTimeOffset expires)
    {
        Name = name;
        Endpoint = endpoint;
        Signing = signing;
        Kem = kem;
        Addresses = addresses;
        Token = token;
        Expires = expires;
    }

    /// <summary>The new device's display name.</summary>
    public string Name { get; }

    /// <summary>The new device's endpoint key.</summary>
    public EndpointKey Endpoint { get; }

    /// <summary>The new device's signing key.</summary>
    public SigningKey Signing { get; }

    /// <summary>The new device's KEM key.</summary>
    public KemKey Kem { get; }

    /// <summary>Direct addresses (<c>ip:port</c>) where the new device can be reached now.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>The single-use token (16 bytes).</summary>
    public ReadOnlyMemory<byte> Token { get; }

    /// <summary>The token as written (unpadded base64url).</summary>
    public string TokenText => Base64Url.Encode(Token.Span);

    /// <summary>When it stops being valid.</summary>
    public DateTimeOffset Expires { get; }

    /// <summary>Creates an offer with a new random token.</summary>
    /// <exception cref="ArgumentException">A field breaks the rules of SPEC §3.5 (E9).</exception>
    public static PairOffer Create(string name, EndpointKey endpoint, SigningKey signing, KemKey kem, IReadOnlyList<string> addresses, DateTimeOffset now, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(addresses);
        string? error = Invite.CheckName(name) ?? CheckAddresses(addresses);
        if (error is not null)
        {
            throw new ArgumentException(error);
        }

        DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds((now + (lifetime ?? DefaultLifetime)).ToUnixTimeSeconds());
        return new PairOffer(name, endpoint, signing, kem, [.. addresses], RandomNumberGenerator.GetBytes(TokenBytes), expires);
    }

    /// <summary>Parses a pairing URI strictly (SPEC §3.5, E9). It never throws on hostile input.</summary>
    public static bool TryParseUri(string? uri, [NotNullWhen(true)] out PairOffer? offer, [NotNullWhen(false)] out string? error)
    {
        offer = null;
        if (uri is null || uri.Length > MaxUriLength || !uri.StartsWith(UriPrefix, StringComparison.Ordinal))
        {
            error = "not a BitBook pairing code";
            return false;
        }

        if (!Base64Url.TryDecode(uri[UriPrefix.Length..], out byte[]? json) || !StrictJson.TryParse(json, out JsonValue? value, out _) || value is not JsonObject o)
        {
            error = "the pairing code isn't valid base64url JSON";
            return false;
        }

        return TryRead(o, out offer, out error);
    }

    /// <summary>Whether the offer has expired at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now)
    {
        return now >= Expires;
    }

    /// <summary>The code both screens show (SPEC §3.5) once an existing device of <paramref name="identity"/> scanned this offer.</summary>
    public string ConfirmationCodeFor(IdentityKey identity)
    {
        return ConfirmationCode.Pair(identity, Endpoint, Signing, Kem, Token.Span);
    }

    /// <summary>The canonical JSON (SPEC §2.4).</summary>
    public string ToJson()
    {
        JsonObject o = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("pair")),
            new("name", new JsonString(Name)),
            new("endpoint", new JsonString(Endpoint.ToString())),
            new("signing", new JsonString(Signing.ToString())),
            new("kem", new JsonString(Kem.ToString())),
            new("addrs", new JsonArray(Addresses.Select(a => (JsonValue)new JsonString(a)))),
            new("token", new JsonString(TokenText)),
            new("expires", new JsonString(Rfc3339.Format(Expires))),
        ]);
        return Jcs.Serialize(o);
    }

    /// <summary>The URI to show as a QR code.</summary>
    public string ToUri()
    {
        return UriPrefix + Base64Url.Encode(Encoding.UTF8.GetBytes(ToJson()));
    }

    private static bool TryRead(JsonObject o, [NotNullWhen(true)] out PairOffer? offer, [NotNullWhen(false)] out string? error)
    {
        offer = null;
        if (o.GetInt("format") != ProtocolConstants.FormatVersion || o.GetString("type") != "pair")
        {
            error = "not a format-1 pairing code";
            return false;
        }

        string? name = o.GetString("name");
        if (name is null)
        {
            error = "the name is missing";
            return false;
        }

        error = Invite.CheckName(name);
        if (error is not null)
        {
            return false;
        }

        if (!EndpointKey.TryParse(o.GetString("endpoint"), out EndpointKey endpoint) || !SigningKey.TryParse(o.GetString("signing"), out SigningKey signing)
            || !KemKey.TryParse(o.GetString("kem"), out KemKey kem))
        {
            error = "a missing or malformed device key";
            return false;
        }

        if (!Invite.TryStrings(o, "addrs", out List<string>? addresses))
        {
            error = "addrs must be a list of strings";
            return false;
        }

        error = CheckAddresses(addresses);
        if (error is not null)
        {
            return false;
        }

        if (!Base64Url.TryDecode(o.GetString("token"), out byte[]? token) || token.Length != TokenBytes)
        {
            error = "the token must be 16 bytes";
            return false;
        }

        if (!Rfc3339.TryParse(o.GetString("expires"), out DateTimeOffset expires))
        {
            error = "a malformed expiry time";
            return false;
        }

        offer = new PairOffer(name, endpoint, signing, kem, addresses, token, expires);
        return true;
    }

    private static string? CheckAddresses(IReadOnlyList<string> addresses)
    {
        return addresses.Count > AddressRules.MaxAddresses ? "a pairing code lists at most 16 addresses" : addresses.Select(AddressRules.CheckAddress).FirstOrDefault(e => e is not null);
    }
}
