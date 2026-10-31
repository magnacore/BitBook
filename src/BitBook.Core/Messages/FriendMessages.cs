// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Records;

namespace BitBook.Core.Messages;

/// <summary>
/// A person as a friend message introduces them (SPEC §9.3): their identity-signed <c>devices.json</c> and their
/// <c>profile.md</c>, signed by one of those devices. Both are verified on reading.
/// </summary>
/// <param name="Devices">The verified device list.</param>
/// <param name="Profile">The verified profile.</param>
public sealed record Introduction(DeviceList Devices, ProfileRecord Profile)
{
    /// <summary>The person.</summary>
    public IdentityKey Identity => Devices.Identity;

    /// <summary>
    /// Whether <paramref name="endpoint"/>, the connection's authenticated sender, is a non-revoked device of this
    /// list (SPEC §9.3, "binding the connection to the documents").
    /// </summary>
    public bool IsSentBy(EndpointKey endpoint)
    {
        return Devices.FindByEndpoint(endpoint) is { IsRevoked: false };
    }

    /// <summary>The <c>devices</c> and <c>profile</c> fields.</summary>
    internal IEnumerable<KeyValuePair<string, JsonValue>> Fields()
    {
        yield return new("devices", StrictJson.Parse(Devices.StoredBytes.Span));
        yield return new("profile", new JsonString(Encoding.UTF8.GetString(Profile.Common.Source.FileBytes.Span)));
    }

    /// <summary>Reads and verifies <c>devices</c> and <c>profile</c>.</summary>
    internal static bool TryRead(JsonObject message, [NotNullWhen(true)] out Introduction? introduction, [NotNullWhen(false)] out string? error)
    {
        introduction = null;
        if (!FriendFields.TryReadDevices(message, out DeviceList? devices, out error))
        {
            return false;
        }

        if (message.GetString("profile") is not string text || !RecordReader.TryRead(Encoding.UTF8.GetBytes(text), out Record? record, out error) || record is not ProfileRecord profile)
        {
            error = "profile must be the text of a profile.md";
            return false;
        }

        error = RecordValidator.Validate(profile, new RecordContext(devices.Identity, FeedName.Main.Name, "profile.md"));
        if (error is not null)
        {
            return false;
        }

        if (profile.Author != devices.Identity || devices.FindBySigning(profile.Signer) is not { Role: DeviceRole.Full, IsRevoked: false } || !profile.Common.Source.Verify(profile.Signer.Key))
        {
            error = "the profile isn't signed by a full device of the same identity";
            return false;
        }

        introduction = new Introduction(devices, profile);
        return true;
    }
}

/// <summary><c>FRIEND_REQUEST</c>: the invitee answers a scanned invite (SPEC §9.3).</summary>
/// <param name="Token">The invite's token (16 bytes).</param>
/// <param name="From">The invitee.</param>
/// <param name="Relay">The invitee's relay, if any.</param>
/// <param name="Addresses">The invitee's direct addresses (at most 16).</param>
public sealed record FriendRequest(ReadOnlyMemory<byte> Token, Introduction From, Uri? Relay, IReadOnlyList<string> Addresses)
{
    /// <summary>The token as written (unpadded base64url).</summary>
    public string TokenText => Base64Url.Encode(Token.Span);

    /// <summary>The message.</summary>
    public JsonObject ToJson()
    {
        return (JsonObject)StrictJson.Parse(ToBytes());
    }

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        return Message.Write(MessageTypes.FriendRequest, [
            new("token", new JsonString(TokenText)),
            .. From.Fields(),
            FriendFields.RelayField(Relay),
            new("addrs", new JsonArray(Addresses.Select(a => (JsonValue)new JsonString(a)))),
        ]);
    }

    /// <summary>Reads and verifies a <c>FRIEND_REQUEST</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out FriendRequest? request, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        request = null;
        if (!Base64Url.TryDecode(message.GetString("token"), out byte[]? token) || token.Length != 16)
        {
            error = "the token must be 16 bytes";
            return false;
        }

        if (!Introduction.TryRead(message, out Introduction? from, out error) || !FriendFields.TryReadRelay(message, out Uri? relay, out error)
            || !FriendFields.TryReadAddresses(message, out List<string>? addresses, out error))
        {
            return false;
        }

        request = new FriendRequest(token, from, relay, addresses);
        return true;
    }
}

/// <summary><c>FRIEND_ACCEPT</c>: the inviter approved (SPEC §9.3).</summary>
/// <param name="From">The inviter.</param>
/// <param name="Audiences">The inviter's feeds the invitee may read.</param>
/// <param name="Relay">The inviter's relay, if any.</param>
public sealed record FriendAccept(Introduction From, IReadOnlyList<string> Audiences, Uri? Relay)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(From);
        return Message.Write(MessageTypes.FriendAccept, [.. From.Fields(), FriendFields.AudiencesField(Audiences), FriendFields.RelayField(Relay)]);
    }

    /// <summary>Reads and verifies a <c>FRIEND_ACCEPT</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out FriendAccept? accept, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        accept = null;
        if (!Introduction.TryRead(message, out Introduction? from, out error) || !FriendFields.TryReadAudiences(message, out List<string>? audiences, out error)
            || !FriendFields.TryReadRelay(message, out Uri? relay, out error))
        {
            return false;
        }

        accept = new FriendAccept(from, audiences, relay);
        return true;
    }
}

/// <summary><c>FRIEND_ACCEPT_ACK</c>: the invitee's answer to an accept (SPEC §9.3).</summary>
/// <param name="Audiences">The invitee's feeds the inviter may read.</param>
/// <param name="Relay">The invitee's relay, if any.</param>
public sealed record FriendAcceptAck(IReadOnlyList<string> Audiences, Uri? Relay)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        return Message.Write(MessageTypes.FriendAcceptAck, FriendFields.AudiencesField(Audiences), FriendFields.RelayField(Relay));
    }

    /// <summary>Reads a <c>FRIEND_ACCEPT_ACK</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out FriendAcceptAck? ack, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        ack = null;
        if (!FriendFields.TryReadAudiences(message, out List<string>? audiences, out error) || !FriendFields.TryReadRelay(message, out Uri? relay, out error))
        {
            return false;
        }

        ack = new FriendAcceptAck(audiences, relay);
        return true;
    }
}

/// <summary><c>FRIEND_REJECT</c>: the inviter declined (SPEC §9.3). The device list binds the sender.</summary>
/// <param name="Devices">The inviter's device list.</param>
public sealed record FriendReject(DeviceList Devices)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Devices);
        return Message.Write(MessageTypes.FriendReject, new KeyValuePair<string, JsonValue>("devices", StrictJson.Parse(Devices.StoredBytes.Span)));
    }

    /// <summary>Whether <paramref name="endpoint"/> is a non-revoked device of the list.</summary>
    public bool IsSentBy(EndpointKey endpoint)
    {
        return Devices.FindByEndpoint(endpoint) is { IsRevoked: false };
    }

    /// <summary>Reads and verifies a <c>FRIEND_REJECT</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out FriendReject? reject, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        reject = null;
        if (!FriendFields.TryReadDevices(message, out DeviceList? devices, out error))
        {
            return false;
        }

        reject = new FriendReject(devices);
        return true;
    }
}

/// <summary>The field rules the friend messages share.</summary>
internal static class FriendFields
{
    /// <summary>The most audiences a message lists.</summary>
    private const int MaxAudiences = Limits.AudienceNames;

    public static KeyValuePair<string, JsonValue> RelayField(Uri? relay)
    {
        return new("relay", relay is null ? JsonNull.Instance : new JsonString(relay.OriginalString));
    }

    public static KeyValuePair<string, JsonValue> AudiencesField(IReadOnlyList<string> audiences)
    {
        ArgumentNullException.ThrowIfNull(audiences);
        return new("audiences", new JsonArray(audiences.Select(a => (JsonValue)new JsonString(a))));
    }

    /// <summary>An embedded <c>devices.json</c>, verified over its canonical form (SPEC §9.1).</summary>
    public static bool TryReadDevices(JsonObject message, [NotNullWhen(true)] out DeviceList? devices, [NotNullWhen(false)] out string? error)
    {
        devices = null;
        if (!message.TryGet("devices", out JsonValue? value) || value is not JsonObject document)
        {
            error = "devices must be a devices.json object";
            return false;
        }

        return DeviceList.TryParse(Jcs.SerializeUtf8(document), out devices, out error);
    }

    /// <summary><c>relay</c>: an https URL, or null or absent.</summary>
    public static bool TryReadRelay(JsonObject message, out Uri? relay, [NotNullWhen(false)] out string? error)
    {
        relay = null;
        error = null;
        if (!message.TryGet("relay", out JsonValue? value) || value is JsonNull)
        {
            return true;
        }

        if (value is not JsonString text || AddressRules.CheckRelay(text.Value) is not null)
        {
            error = "the relay must be an https:// URL or null";
            return false;
        }

        relay = new Uri(text.Value);
        return true;
    }

    /// <summary><c>addrs</c>: optional, at most 16 <c>ip:port</c> addresses.</summary>
    public static bool TryReadAddresses(JsonObject message, [NotNullWhen(true)] out List<string>? addresses, [NotNullWhen(false)] out string? error)
    {
        addresses = [];
        error = null;
        if (!message.TryGet("addrs", out JsonValue? value))
        {
            return true;
        }

        if (value is not JsonArray list || list.Items.Count > AddressRules.MaxAddresses || list.Items.Any(i => i is not JsonString s || AddressRules.CheckAddress(s.Value) is not null))
        {
            addresses = null;
            error = "addrs lists at most 16 ip:port addresses";
            return false;
        }

        addresses.AddRange(list.Items.Cast<JsonString>().Select(s => s.Value));
        return true;
    }

    /// <summary><c>audiences</c>: distinct feed names a friend may read (<c>main</c> or <c>aud-*</c>).</summary>
    public static bool TryReadAudiences(JsonObject message, [NotNullWhen(true)] out List<string>? audiences, [NotNullWhen(false)] out string? error)
    {
        audiences = null;
        if (!message.TryGet("audiences", out JsonValue? value) || value is not JsonArray list || list.Items.Count > MaxAudiences)
        {
            error = "audiences must be a list of feed names";
            return false;
        }

        List<string> names = [];
        foreach (JsonValue item in list.Items)
        {
            if (item is not JsonString s || !FeedName.TryParse(s.Value, out FeedName? feed) || feed.Kind is not (FeedKind.Main or FeedKind.Audience) || names.Contains(s.Value))
            {
                error = "audiences lists distinct main or aud-* feed names";
                return false;
            }

            names.Add(s.Value);
        }

        audiences = names;
        error = null;
        return true;
    }
}
