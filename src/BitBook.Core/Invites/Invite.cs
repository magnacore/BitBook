// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Invites;

/// <summary>
/// A face-to-face invite (SPEC §9.2, E8): shown as a QR code holding <c>bitbook:invite?d=&lt;base64url(JSON)&gt;</c>.
/// It isn't signed; its authenticity comes from the physical scan. Its token is single-use and expires.
/// </summary>
public sealed class Invite
{
    /// <summary>The URI prefix.</summary>
    public const string UriPrefix = "bitbook:invite?d=";

    /// <summary>The longest URI read (a QR code can't carry much more).</summary>
    public const int MaxUriLength = 4096;

    /// <summary>How long a new invite is valid by default.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);

    private const int MaxNameBytes = 64;
    private const int MaxEndpoints = 16;
    private const int MaxAddresses = 16;
    private const int TokenBytes = 16;

    private Invite(IdentityKey identity, string name, IReadOnlyList<EndpointKey> endpoints, IReadOnlyList<string> addresses, Uri? relay, byte[] token, DateTimeOffset expires)
    {
        Identity = identity;
        Name = name;
        Endpoints = endpoints;
        Addresses = addresses;
        Relay = relay;
        Token = token;
        Expires = expires;
    }

    /// <summary>The inviter's identity.</summary>
    public IdentityKey Identity { get; }

    /// <summary>The inviter's display name.</summary>
    public string Name { get; }

    /// <summary>The inviter's device endpoints.</summary>
    public IReadOnlyList<EndpointKey> Endpoints { get; }

    /// <summary>Direct addresses (<c>ip:port</c>) where the inviter can be reached now.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>The inviter's relay, if any.</summary>
    public Uri? Relay { get; }

    /// <summary>The single-use token (16 bytes).</summary>
    public ReadOnlyMemory<byte> Token { get; }

    /// <summary>The token as written (unpadded base64url): the key of <c>.local/invites.json</c>.</summary>
    public string TokenText => Base64Url.Encode(Token.Span);

    /// <summary>When it stops being valid.</summary>
    public DateTimeOffset Expires { get; }

    /// <summary>Creates an invite with a new random token.</summary>
    /// <exception cref="ArgumentException">A field breaks the rules of SPEC §9.2.</exception>
    public static Invite Create(IdentityKey identity, string name, IReadOnlyList<EndpointKey> endpoints, IReadOnlyList<string> addresses, Uri? relay, DateTimeOffset now, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(addresses);
        string? error = CheckName(name) ?? CheckCounts(endpoints.Count, addresses.Count) ?? addresses.Select(CheckAddress).FirstOrDefault(e => e is not null)
            ?? (relay is null ? null : CheckRelay(relay.OriginalString));
        if (error is not null)
        {
            throw new ArgumentException(error);
        }

        DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds((now + (lifetime ?? DefaultLifetime)).ToUnixTimeSeconds());
        return new Invite(identity, name, [.. endpoints], [.. addresses], relay, RandomNumberGenerator.GetBytes(TokenBytes), expires);
    }

    /// <summary>Parses an invite URI strictly (SPEC §9.2, E8). It never throws on hostile input.</summary>
    public static bool TryParseUri(string? uri, [NotNullWhen(true)] out Invite? invite, [NotNullWhen(false)] out string? error)
    {
        invite = null;
        if (uri is null || uri.Length > MaxUriLength || !uri.StartsWith(UriPrefix, StringComparison.Ordinal))
        {
            error = "not a BitBook invite";
            return false;
        }

        if (!Base64Url.TryDecode(uri[UriPrefix.Length..], out byte[]? json) || !StrictJson.TryParse(json, out JsonValue? value, out _) || value is not JsonObject o)
        {
            error = "the invite isn't valid base64url JSON";
            return false;
        }

        return TryRead(o, out invite, out error);
    }

    /// <summary>Whether the invite has expired at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now)
    {
        return now >= Expires;
    }

    /// <summary>The canonical JSON (SPEC §2.4).</summary>
    public string ToJson()
    {
        JsonObject o = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("invite")),
            new("identity", new JsonString(Identity.ToString())),
            new("name", new JsonString(Name)),
            new("endpoints", new JsonArray(Endpoints.Select(e => (JsonValue)new JsonString(e.ToString())))),
            new("addrs", new JsonArray(Addresses.Select(a => (JsonValue)new JsonString(a)))),
            new("relay", Relay is null ? JsonNull.Instance : new JsonString(Relay.OriginalString)),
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

    private static bool TryRead(JsonObject o, [NotNullWhen(true)] out Invite? invite, [NotNullWhen(false)] out string? error)
    {
        invite = null;
        if (o.GetInt("format") != ProtocolConstants.FormatVersion || o.GetString("type") != "invite")
        {
            error = "not a format-1 invite";
            return false;
        }

        if (!IdentityKey.TryParse(o.GetString("identity"), out IdentityKey identity))
        {
            error = "a malformed identity";
            return false;
        }

        string? name = o.GetString("name");
        if (name is null)
        {
            error = "the name is missing";
            return false;
        }

        error = CheckName(name);
        if (error is not null)
        {
            return false;
        }

        if (!TryStrings(o, "endpoints", out List<string>? endpointTexts) || !TryStrings(o, "addrs", out List<string>? addresses))
        {
            error = "endpoints and addrs must be lists of strings";
            return false;
        }

        List<EndpointKey> endpoints = [];
        foreach (string text in endpointTexts)
        {
            if (!EndpointKey.TryParse(text, out EndpointKey endpoint))
            {
                error = "a malformed endpoint";
                return false;
            }

            endpoints.Add(endpoint);
        }

        error = CheckCounts(endpoints.Count, addresses.Count) ?? addresses.Select(CheckAddress).FirstOrDefault(e => e is not null);
        if (error is not null)
        {
            return false;
        }

        Uri? relay = null;
        if (o.TryGet("relay", out JsonValue? relayValue) && relayValue is not JsonNull)
        {
            if (relayValue is not JsonString relayText || CheckRelay(relayText.Value) is not null)
            {
                error = "the relay must be an https:// URL or null";
                return false;
            }

            relay = new Uri(relayText.Value);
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

        invite = new Invite(identity, name, endpoints, addresses, relay, token, expires);
        return true;
    }

    private static string? CheckName(string name)
    {
        int bytes = Encoding.UTF8.GetByteCount(name);
        return bytes is >= 1 and <= MaxNameBytes ? null : "the name is 1 to 64 bytes of UTF-8 (SPEC §6.5)";
    }

    private static string? CheckCounts(int endpoints, int addresses)
    {
        if (endpoints is < 1 or > MaxEndpoints)
        {
            return "an invite lists 1 to 16 endpoints";
        }

        return addresses > MaxAddresses ? "an invite lists at most 16 addresses" : null;
    }

    /// <summary>An address must be <c>ip:port</c> in its canonical spelling (IPv6 in brackets).</summary>
    private static string? CheckAddress(string address)
    {
        return IPEndPoint.TryParse(address, out IPEndPoint? endpoint) && endpoint.Port != 0 && endpoint.ToString() == address
            ? null
            : $"'{address}' isn't an ip:port address";
    }

    private static string? CheckRelay(string text)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? null
            : "the relay must be an https:// URL";
    }

    private static bool TryStrings(JsonObject o, string name, [NotNullWhen(true)] out List<string>? values)
    {
        values = null;
        if (!o.TryGet(name, out JsonValue? value) || value is not JsonArray array || array.Items.Any(i => i is not JsonString))
        {
            return false;
        }

        values = [.. array.Items.Cast<JsonString>().Select(s => s.Value)];
        return true;
    }
}
