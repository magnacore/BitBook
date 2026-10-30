// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.SelfFeed;

/// <summary>The self-feed event names of SPEC §7.5.</summary>
public static class SelfEventNames
{
    /// <summary>A friend request arrived.</summary>
    public const string RequestReceived = "friend.request_received";

    /// <summary>A friend request was sent.</summary>
    public const string RequestSent = "friend.request_sent";

    /// <summary>A friend was accepted.</summary>
    public const string Accepted = "friend.accepted";

    /// <summary>A friend request was rejected.</summary>
    public const string Rejected = "friend.rejected";

    /// <summary>A friend was removed.</summary>
    public const string Removed = "friend.removed";

    /// <summary>An identity was blocked.</summary>
    public const string Blocked = "friend.blocked";

    /// <summary>An identity was unblocked.</summary>
    public const string Unblocked = "friend.unblocked";

    /// <summary>An audience feed was created.</summary>
    public const string AudienceCreated = "audience.created";

    /// <summary>An audience feed was deleted.</summary>
    public const string AudienceDeleted = "audience.deleted";

    /// <summary>A member was added to an audience.</summary>
    public const string MemberAdded = "audience.member_added";

    /// <summary>A member was removed from an audience.</summary>
    public const string MemberRemoved = "audience.member_removed";

    /// <summary>The user chose whether an audience's feed may be mesh-served (E11; <c>main</c> included).</summary>
    public const string AudienceMesh = "audience.mesh";

    /// <summary>A read marker moved.</summary>
    public const string ReadMarker = "read.marker";

    /// <summary>A shared setting changed.</summary>
    public const string SettingSet = "setting.set";

    /// <summary>The events that decide an identity's friend status.</summary>
    public static IReadOnlySet<string> FriendStatus { get; } = new HashSet<string>(StringComparer.Ordinal) { Accepted, Rejected, Removed, Blocked, Unblocked };

    /// <summary>Every known event.</summary>
    public static IReadOnlySet<string> Known { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        RequestReceived, RequestSent, Accepted, Rejected, Removed, Blocked, Unblocked,
        AudienceCreated, AudienceDeleted, MemberAdded, MemberRemoved, AudienceMesh, ReadMarker, SettingSet,
    };
}

/// <summary>A verified self-feed event (SPEC §7.5), stored at <c>events/YYYY/MM/&lt;ULID&gt;.json</c>.</summary>
/// <param name="Id">The event ULID (also its fold order).</param>
/// <param name="Signer">The own device that wrote it.</param>
/// <param name="Time">The claimed time.</param>
/// <param name="Name">The event name.</param>
/// <param name="Data">The event data.</param>
/// <param name="Document">The whole signed document (what <c>state.json</c> embeds).</param>
public sealed record SelfEvent(Ulid Id, SigningKey Signer, DateTimeOffset Time, string Name, JsonObject Data, JsonObject Document)
{
    /// <summary>Whether this version knows the event.</summary>
    public bool IsKnown => SelfEventNames.Known.Contains(Name);

    /// <summary>The total fold order: ULID, then signer string, then payload hash (SPEC §7.5).</summary>
    public static int Compare(SelfEvent a, SelfEvent b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        int byId = a.Id.CompareTo(b.Id);
        if (byId != 0)
        {
            return byId;
        }

        int bySigner = string.CompareOrdinal(a.Signer.ToString(), b.Signer.ToString());
        return bySigner != 0 ? bySigner : Hashing.Blake3(SignedJson.Payload(a.Document)).Bytes.Span.SequenceCompareTo(Hashing.Blake3(SignedJson.Payload(b.Document)).Bytes.Span);
    }

    /// <summary>Parses stored bytes (canonical), verifies the signature, and checks a known event's data.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out SelfEvent? selfEvent, [NotNullWhen(false)] out string? error)
    {
        selfEvent = null;
        if (!StrictJson.TryParse(stored, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject doc || !SigningKey.TryParse(doc.GetString("signer"), out SigningKey signer))
        {
            error = "missing or malformed signer";
            return false;
        }

        if (!SignedJson.TryVerify(stored, DomainTags.Self, signer.Key, out _, out error))
        {
            return false;
        }

        return TryFromDocument(doc, out selfEvent, out error);
    }

    /// <summary>
    /// Builds an event from an already verified document (for example one embedded in <c>state.json</c>, whose
    /// signature the caller verified).
    /// </summary>
    public static bool TryFromDocument(JsonObject doc, [NotNullWhen(true)] out SelfEvent? selfEvent, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(doc);
        selfEvent = null;
        if (doc.GetInt("format") != ProtocolConstants.FormatVersion || doc.GetString("type") != "self-event"
            || !Ulid.TryParse(doc.GetString("id"), out Ulid id) || !SigningKey.TryParse(doc.GetString("signer"), out SigningKey signer)
            || !Rfc3339.TryParse(doc.GetString("time"), out DateTimeOffset time) || doc.GetString("event") is not string name
            || !doc.TryGet("data", out JsonValue? dataValue) || dataValue is not JsonObject data)
        {
            error = "not a well-formed self-event";
            return false;
        }

        error = CheckData(name, data);
        if (error is not null)
        {
            return false;
        }

        selfEvent = new SelfEvent(id, signer, time, name, data, doc);
        return true;
    }

    /// <summary>Verifies an embedded event's own signature (SPEC §7.5: receivers verify each embedded event).</summary>
    public bool VerifyEmbedded()
    {
        return SignatureValue.TryParse(Document.GetString("sig"), out SignatureValue sig)
            && Ed25519Verifier.Verify(Signer.Key, DomainTags.Self, SignedJson.Payload(Document), sig);
    }

    /// <summary>Writes and signs an event.</summary>
    public static byte[] Create(Ulid id, DateTimeOffset time, string name, JsonObject data, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(signer);
        string? error = CheckData(name, data);
        if (error is not null)
        {
            throw new ArgumentException(error, nameof(data));
        }

        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("self-event")),
            new("id", new JsonString(id.ToString())),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
            new("time", new JsonString(Rfc3339.Format(time))),
            new("event", new JsonString(name)),
            new("data", data),
        ]);
        return SignedJson.Sign(doc, DomainTags.Self, signer);
    }

    /// <summary>The data rules of known events; unknown events are accepted as they are (SPEC §7.5).</summary>
    private static string? CheckData(string name, JsonObject d)
    {
        bool identityOk = IdentityKey.TryParse(d.GetString("identity"), out _);
        bool nameOk = d.GetString("name") is { Length: > 0 };
        return name switch
        {
            SelfEventNames.RequestReceived => identityOk && d.TryGet("request", out JsonValue? r) && r is JsonObject ? null : "request_received needs identity and request",
            SelfEventNames.Accepted => identityOk && nameOk && d.TryGet("relay", out JsonValue? relay) && relay is JsonString or JsonNull
                && d.TryGet("audiences", out JsonValue? a) && a is JsonArray list && list.Items.All(i => i is JsonString)
                ? null : "friend.accepted needs identity, name, relay and audiences",
            SelfEventNames.RequestSent or SelfEventNames.Rejected or SelfEventNames.Removed or SelfEventNames.Blocked or SelfEventNames.Unblocked
                => identityOk ? null : $"{name} needs identity",
            SelfEventNames.AudienceCreated or SelfEventNames.AudienceDeleted => nameOk ? null : $"{name} needs name",
            SelfEventNames.MemberAdded or SelfEventNames.MemberRemoved => nameOk && identityOk ? null : $"{name} needs name and identity",
            SelfEventNames.AudienceMesh => nameOk && d.TryGet("mesh", out JsonValue? mesh) && mesh is JsonBool ? null : "audience.mesh needs name and mesh (a boolean)",
            SelfEventNames.ReadMarker => d.GetString("feed") is { Length: 64 } && Ulid.TryParse(d.GetString("upto"), out _) ? null : "read.marker needs feed (64 hex) and upto (ULID)",
            SelfEventNames.SettingSet => d.GetString("key") is { Length: > 0 } && d.TryGet("value", out JsonValue? v)
                && (v is JsonString or JsonInt or JsonBool || (v is JsonArray arr && arr.Items.All(i => i is JsonString)))
                ? null : "setting.set needs key and a string, integer, boolean or string-array value",
            _ => null,
        };
    }
}
