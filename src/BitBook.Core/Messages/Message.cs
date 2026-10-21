// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Formats;

namespace BitBook.Core.Messages;

/// <summary>The <c>bitbook/1</c> message types (SPEC §9.3).</summary>
public static class MessageTypes
{
    /// <summary>Invitee → inviter: a friend request with the invite token.</summary>
    public const string FriendRequest = "FRIEND_REQUEST";

    /// <summary>The reply to a friend request: the inviter's user decides later.</summary>
    public const string FriendPending = "FRIEND_PENDING";

    /// <summary>Inviter → invitee, after the user approves.</summary>
    public const string FriendAccept = "FRIEND_ACCEPT";

    /// <summary>The invitee's reply to an accept.</summary>
    public const string FriendAcceptAck = "FRIEND_ACCEPT_ACK";

    /// <summary>Inviter → invitee: the request was declined.</summary>
    public const string FriendReject = "FRIEND_REJECT";

    /// <summary>Either way: a courtesy notice of removal.</summary>
    public const string Unfriend = "UNFRIEND";

    /// <summary>A reply with no fields.</summary>
    public const string Ok = "OK";

    /// <summary>A refusal: <c>code</c> and <c>message</c>.</summary>
    public const string Error = "ERROR";

    /// <summary>A heads query.</summary>
    public const string HeadsQuery = "HEADS_QUERY";

    /// <summary>A friend's new device announces itself.</summary>
    public const string DeviceAnnounce = "DEVICE_ANNOUNCE";

    /// <summary>The answer to an announcement that isn't newer: the receiver's held <c>devices.json</c>.</summary>
    public const string DevicesCurrent = "DEVICES_CURRENT";

    /// <summary>Pairing: the new device's claim is requested.</summary>
    public const string DeviceClaimRequest = "DEVICE_CLAIM_REQUEST";

    /// <summary>Pairing: the new device's answer to a claim request.</summary>
    public const string DeviceClaim = "DEVICE_CLAIM";

    /// <summary>Pairing: the new device list is delivered.</summary>
    public const string DevicePair = "DEVICE_PAIR";

    /// <summary>Pairing: the new device took the device list (no fields).</summary>
    public const string PairAck = "PAIR_ACK";

    /// <summary>The only messages a stranger (an endpoint not on the allowlist) may send (SPEC §9.3).</summary>
    public static IReadOnlySet<string> StrangerAllowed { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        FriendRequest, FriendAccept, FriendReject, DeviceAnnounce, DeviceClaimRequest, DevicePair,
    };
}

/// <summary>The <c>ERROR</c> codes (SPEC §9.3).</summary>
public static class ErrorCodes
{
    /// <summary>Malformed or missing fields.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>The token isn't known (never issued, used, or revoked).</summary>
    public const string InvalidToken = "invalid_token";

    /// <summary>The token has expired.</summary>
    public const string ExpiredToken = "expired_token";

    /// <summary>The sender may not do this.</summary>
    public const string NotAllowed = "not_allowed";

    /// <summary>The message is too large.</summary>
    public const string TooLarge = "too_large";

    /// <summary>Too many attempts.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>Something failed on the responder's side.</summary>
    public const string Internal = "internal";
}

/// <summary>
/// The envelope of every <c>bitbook/1</c> message (SPEC §9.1): a UTF-8 JSON object of at most 1 MiB with a
/// <c>type</c>. Unknown fields are ignored. Messages are written in canonical form, so the same message is always the
/// same bytes.
/// </summary>
public static class Message
{
    /// <summary>Parses a message strictly (no duplicate keys). It never throws on hostile input.</summary>
    public static bool TryParse(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out JsonObject? message, [NotNullWhen(true)] out string? type, [NotNullWhen(false)] out string? error)
    {
        message = null;
        type = null;
        if (bytes.Length > Limits.MessageBytes)
        {
            error = "a message is at most 1 MiB";
            return false;
        }

        if (!StrictJson.TryParse(bytes, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject o || o.GetString("type") is not { Length: > 0 } t)
        {
            error = "a message is a JSON object with a type";
            return false;
        }

        message = o;
        type = t;
        return true;
    }

    /// <summary>A message of <paramref name="type"/> with these fields, in canonical form.</summary>
    public static byte[] Write(string type, params IEnumerable<KeyValuePair<string, JsonValue>> fields)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        return Jcs.SerializeUtf8(new JsonObject([new("type", new JsonString(type)), .. fields]));
    }

    /// <summary>An <c>ERROR</c> reply.</summary>
    public static byte[] Error(string code, string text)
    {
        return Write(MessageTypes.Error, new("code", new JsonString(code)), new("message", new JsonString(text)));
    }

    /// <summary>Reads an <c>ERROR</c> reply's code and message (an empty code if missing).</summary>
    public static (string Code, string Text) ReadError(JsonObject message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return (message.GetString("code") ?? string.Empty, message.GetString("message") ?? string.Empty);
    }
}
