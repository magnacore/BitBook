// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;

namespace BitBook.Core.State;

/// <summary>
/// A verified state document signed by a device key (SPEC §7.1): its canonical bytes, payload, signer and
/// <c>seq</c>. Which device may sign which document is checked separately (<see cref="StateRules"/>).
/// </summary>
/// <param name="Type">The document type.</param>
/// <param name="Seq">The version number.</param>
/// <param name="Signer">The signing device.</param>
/// <param name="Document">The whole document.</param>
/// <param name="Payload">The signed payload.</param>
/// <param name="StoredBytes">The canonical stored bytes.</param>
public sealed record SignedState(string Type, long Seq, SigningKey Signer, JsonObject Document, byte[] Payload, byte[] StoredBytes)
{
    /// <summary>Parses and verifies a device-signed state document of an expected type and tag.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, string type, string tag, [NotNullWhen(true)] out SignedState? state, [NotNullWhen(false)] out string? error)
    {
        state = null;
        if (!StrictJson.TryParse(stored, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject doc || doc.GetInt("format") != ProtocolConstants.FormatVersion || doc.GetString("type") != type)
        {
            error = $"not a format-1 {type} document";
            return false;
        }

        if (!SigningKey.TryParse(doc.GetString("signer"), out SigningKey signer))
        {
            error = "missing or malformed signer";
            return false;
        }

        if (doc.GetInt("seq") is not long seq || seq < 1)
        {
            error = "seq must be a positive integer";
            return false;
        }

        if (!SignedJson.TryVerify(stored, tag, signer.Key, out _, out error))
        {
            return false;
        }

        state = new SignedState(type, seq, signer, doc, SignedJson.Payload(doc), stored.ToArray());
        return true;
    }
}

/// <summary><c>audience.json</c> (SPEC §7.3).</summary>
/// <param name="State">The signed document.</param>
/// <param name="Feed">The feed name.</param>
/// <param name="Owner">The feed owner.</param>
/// <param name="Time">When this version was written (informational).</param>
/// <param name="Members">The members, sorted byte-wise by bech32m string.</param>
/// <param name="Mesh">Whether mesh serving is allowed.</param>
/// <param name="Epoch">The encryption epoch.</param>
/// <param name="TopicKey">The gossip topic key.</param>
public sealed record AudienceDocument(SignedState State, string Feed, IdentityKey Owner, DateTimeOffset Time, IReadOnlyList<IdentityKey> Members, bool Mesh, long Epoch, Key32 TopicKey)
{
    /// <summary>Parses and verifies an <c>audience.json</c>.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out AudienceDocument? audience, [NotNullWhen(false)] out string? error)
    {
        audience = null;
        if (!SignedState.TryParse(stored, "audience", DomainTags.Audience, out SignedState? state, out error))
        {
            return false;
        }

        JsonObject d = state.Document;
        if (d.GetString("feed") is not string feed || !IdentityKey.TryParse(d.GetString("owner"), out IdentityKey owner)
            || !Rfc3339.TryParse(d.GetString("time"), out DateTimeOffset time)
            || !d.TryGet("mesh", out JsonValue? meshValue) || meshValue is not JsonBool mesh
            || d.GetInt("epoch") is not long epoch || epoch < 0
            || !Base64Url.TryDecode(d.GetString("topic_key"), out byte[]? topicKey) || topicKey.Length != 32)
        {
            error = "missing or malformed audience fields";
            return false;
        }

        if (!StateParsing.TryReadSortedStrings(d, "members", out List<string>? memberTexts, out error))
        {
            return false;
        }

        List<IdentityKey> members = [];
        foreach (string m in memberTexts)
        {
            if (!IdentityKey.TryParse(m, out IdentityKey member))
            {
                error = "a member isn't an identity key";
                return false;
            }

            members.Add(member);
        }

        bool privateFeed = feed == "self" || feed.StartsWith("chat-", StringComparison.Ordinal);
        if (privateFeed && (mesh.Value || epoch != 0))
        {
            error = "chat outboxes and self have mesh: false and epoch 0 (SPEC §7.3)";
            return false;
        }

        if (feed == "self" && members.Count != 0)
        {
            error = "the self feed's members are [] (SPEC §7.3)";
            return false;
        }

        if (feed.StartsWith("chat-", StringComparison.Ordinal) && (members.Count != 1 || members[0].ToString() != feed["chat-".Length..]))
        {
            error = "a chat outbox's only member is its recipient (SPEC §7.3)";
            return false;
        }

        audience = new AudienceDocument(state, feed, owner, time, members, mesh.Value, epoch, new Key32(topicKey));
        return true;
    }

    /// <summary>Signs a new version (the primary only, SPEC §3.2.1). Members are sorted here.</summary>
    /// <exception cref="ArgumentException">The content isn't a valid <c>audience.json</c>.</exception>
    public static AudienceDocument Create(string feed, IdentityKey owner, long seq, DateTimeOffset time, IEnumerable<IdentityKey> members, bool mesh, long epoch, Key32 topicKey, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(signer);
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("audience")),
            new("feed", new JsonString(feed)),
            new("owner", new JsonString(owner.ToString())),
            new("seq", new JsonInt(seq)),
            new("time", new JsonString(Rfc3339.Format(time))),
            new("members", new JsonArray(members.Select(m => m.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(m => new JsonString(m)))),
            new("mesh", new JsonBool(mesh)),
            new("epoch", new JsonInt(epoch)),
            new("topic_key", new JsonString(Base64Url.Encode(topicKey.Span))),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Audience, signer);
        return TryParse(stored, out AudienceDocument? audience, out string? error) ? audience : throw new ArgumentException($"Invalid audience.json: {error}.");
    }
}

/// <summary>A presence document (SPEC §10.3).</summary>
/// <param name="State">The signed document.</param>
/// <param name="Owner">The owner's identity.</param>
/// <param name="Endpoint">The device's endpoint.</param>
/// <param name="Time">When it was written.</param>
/// <param name="Addresses">Direct addresses (only for friends).</param>
/// <param name="Relay">The relay URL, if any.</param>
/// <param name="Instance">16 random bytes, new at every start (duplicate detection, SPEC §3.7).</param>
public sealed record PresenceDocument(SignedState State, IdentityKey Owner, EndpointKey Endpoint, DateTimeOffset Time, IReadOnlyList<string> Addresses, string? Relay, byte[] Instance)
{
    /// <summary>
    /// The device's Mainline DHT node (<c>ip:port</c>, at most 16; E10), for friends to bootstrap the DHT from (SPEC
    /// §10.1). Empty when the field is absent: the device runs no DHT node, or predates E10.
    /// </summary>
    public IReadOnlyList<string> DhtAddresses { get; init; } = [];

    /// <summary>Parses and verifies a presence document.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out PresenceDocument? presence, [NotNullWhen(false)] out string? error)
    {
        presence = null;
        if (!SignedState.TryParse(stored, "presence", DomainTags.Presence, out SignedState? state, out error))
        {
            return false;
        }

        JsonObject d = state.Document;
        if (!IdentityKey.TryParse(d.GetString("owner"), out IdentityKey owner) || !EndpointKey.TryParse(d.GetString("endpoint"), out EndpointKey endpoint)
            || !Rfc3339.TryParse(d.GetString("time"), out DateTimeOffset time)
            || !Base64Url.TryDecode(d.GetString("instance"), out byte[]? instance) || instance.Length != 16
            || !d.TryGet("relay", out JsonValue? relayValue) || relayValue is not (JsonString or JsonNull)
            || !d.TryGet("addrs", out JsonValue? addrsValue) || addrsValue is not JsonArray addrs || addrs.Items.Any(a => a is not JsonString))
        {
            error = "missing or malformed presence fields";
            return false;
        }

        List<string> dht = [];
        if (d.TryGet("dht", out JsonValue? dhtValue))
        {
            if (dhtValue is not JsonArray dhtArray || dhtArray.Items.Count > AddressRules.MaxAddresses || dhtArray.Items.Any(a => a is not JsonString text || AddressRules.CheckAddress(text.Value) is not null))
            {
                error = "dht must list at most 16 addresses as ip:port";
                return false;
            }

            dht.AddRange(dhtArray.Items.Cast<JsonString>().Select(a => a.Value));
        }

        presence = new PresenceDocument(state, owner, endpoint, time, [.. addrs.Items.Cast<JsonString>().Select(a => a.Value)], (relayValue as JsonString)?.Value, instance) { DhtAddresses = dht };
        return true;
    }

    /// <summary>Signs a presence document for this device (SPEC §10.3); <paramref name="dht"/> only if it runs a DHT node (E10).</summary>
    /// <exception cref="ArgumentException">The content isn't a valid presence document.</exception>
    public static PresenceDocument Create(
        IdentityKey owner, EndpointKey endpoint, long seq, DateTimeOffset time, IEnumerable<string> addresses, string? relay, ReadOnlySpan<byte> instance, Ed25519KeyPair signer,
        IReadOnlyList<string>? dht = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(signer);
        List<KeyValuePair<string, JsonValue>> fields = [
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("presence")),
            new("owner", new JsonString(owner.ToString())),
            new("endpoint", new JsonString(endpoint.ToString())),
            new("seq", new JsonInt(seq)),
            new("time", new JsonString(Rfc3339.Format(time))),
            new("addrs", new JsonArray(addresses.Select(a => (JsonValue)new JsonString(a)))),
            new("relay", relay is null ? JsonNull.Instance : new JsonString(relay)),
            new("instance", new JsonString(Base64Url.Encode(instance))),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ];
        if (dht is { Count: > 0 })
        {
            fields.Add(new("dht", new JsonArray(dht.Select(a => (JsonValue)new JsonString(a)))));
        }

        byte[] stored = SignedJson.Sign(new JsonObject(fields), DomainTags.Presence, signer);
        return TryParse(stored, out PresenceDocument? presence, out string? error) ? presence : throw new ArgumentException($"Invalid presence document: {error}.");
    }

    /// <summary>
    /// The binding of SPEC §10.3: one non-revoked entry of the owner's device list has this endpoint and this signer,
    /// and the path is <c>presence/&lt;endpoint&gt;.json</c>.
    /// </summary>
    public string? CheckBinding(DeviceList ownerDevices, string path)
    {
        ArgumentNullException.ThrowIfNull(ownerDevices);
        return StateRules.CheckDeviceBinding(ownerDevices, Owner, Endpoint, State.Signer, path, $"presence/{Endpoint}.json");
    }
}

/// <summary>A self-feed progress document (SPEC §7.5).</summary>
/// <param name="State">The signed document.</param>
/// <param name="Endpoint">The device's endpoint.</param>
/// <param name="Time">When it was written.</param>
/// <param name="Held">Per own chain (signer), the highest batch <c>seq</c> held with no gaps.</param>
public sealed record ProgressDocument(SignedState State, EndpointKey Endpoint, DateTimeOffset Time, IReadOnlyDictionary<SigningKey, long> Held)
{
    /// <summary>Parses and verifies a progress document.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out ProgressDocument? progress, [NotNullWhen(false)] out string? error)
    {
        progress = null;
        if (!SignedState.TryParse(stored, "self-progress", DomainTags.Self, out SignedState? state, out error))
        {
            return false;
        }

        JsonObject d = state.Document;
        if (!EndpointKey.TryParse(d.GetString("endpoint"), out EndpointKey endpoint) || !Rfc3339.TryParse(d.GetString("time"), out DateTimeOffset time)
            || !StateParsing.TryReadHeld(d, out Dictionary<SigningKey, long>? held))
        {
            error = "missing or malformed progress fields";
            return false;
        }

        progress = new ProgressDocument(state, endpoint, time, held);
        return true;
    }

    /// <summary>Signs this device's progress document (SPEC §7.5): the self-feed chains it holds, as a version vector.</summary>
    /// <exception cref="ArgumentException">The content isn't a valid progress document.</exception>
    public static ProgressDocument Create(EndpointKey endpoint, long seq, DateTimeOffset time, IReadOnlyDictionary<SigningKey, long> held, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(signer);
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("self-progress")),
            new("endpoint", new JsonString(endpoint.ToString())),
            new("seq", new JsonInt(seq)),
            new("time", new JsonString(Rfc3339.Format(time))),
            new("held", StateParsing.HeldObject(held)),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Self, signer);
        return TryParse(stored, out ProgressDocument? progress, out string? error) ? progress : throw new ArgumentException($"Invalid progress document: {error}.");
    }

    /// <summary>The binding of SPEC §7.5: the endpoint and signer are one entry, and the path matches.</summary>
    public string? CheckBinding(DeviceList ownDevices, string path)
    {
        ArgumentNullException.ThrowIfNull(ownDevices);
        return StateRules.CheckDeviceBinding(ownDevices, ownDevices.Identity, Endpoint, State.Signer, path, $"progress/{Endpoint}.json");
    }
}

/// <summary>An event carried inside <c>state.json</c>, with where it first came from (SPEC §7.5).</summary>
/// <param name="OriginSigner">The own chain that added it.</param>
/// <param name="OriginSeq">The batch <c>seq</c> in that chain.</param>
/// <param name="Event">The complete signed event object.</param>
public sealed record CompactedEvent(SigningKey OriginSigner, long OriginSeq, JsonObject Event);

/// <summary><c>state.json</c>, the compacted self feed (SPEC §7.5).</summary>
/// <param name="State">The signed document.</param>
/// <param name="Held">Per own chain, the batch <c>seq</c> the fold covers.</param>
/// <param name="Events">The winning events, with their origins.</param>
public sealed record SelfStateDocument(SignedState State, IReadOnlyDictionary<SigningKey, long> Held, IReadOnlyList<CompactedEvent> Events)
{
    /// <summary>Signs <c>state.json</c> (SPEC §7.5): what folding the self feed up to <paramref name="held"/> keeps.</summary>
    /// <exception cref="ArgumentException">The content isn't a valid <c>state.json</c>.</exception>
    public static SelfStateDocument Create(long seq, IReadOnlyDictionary<SigningKey, long> held, IEnumerable<CompactedEvent> events, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(signer);
        JsonArray items = new(events.Select(e => (JsonValue)new JsonObject([
            new("origin", new JsonObject([new("signer", new JsonString(e.OriginSigner.ToString())), new("seq", new JsonInt(e.OriginSeq))])),
            new("event", e.Event),
        ])));
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("self-state")),
            new("seq", new JsonInt(seq)),
            new("held", StateParsing.HeldObject(held)),
            new("events", items),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Self, signer);
        return TryParse(stored, out SelfStateDocument? state, out string? error) ? state : throw new ArgumentException($"Invalid state.json: {error}.");
    }

    /// <summary>Parses and verifies <c>state.json</c> (the embedded events are checked by the self-feed fold).</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out SelfStateDocument? selfState, [NotNullWhen(false)] out string? error)
    {
        selfState = null;
        if (!SignedState.TryParse(stored, "self-state", DomainTags.Self, out SignedState? state, out error))
        {
            return false;
        }

        JsonObject d = state.Document;
        if (!StateParsing.TryReadHeld(d, out Dictionary<SigningKey, long>? held) || !d.TryGet("events", out JsonValue? eventsValue) || eventsValue is not JsonArray events)
        {
            error = "missing or malformed state.json fields";
            return false;
        }

        List<CompactedEvent> compacted = [];
        foreach (JsonValue item in events.Items)
        {
            if (item is not JsonObject e || !e.TryGet("origin", out JsonValue? o) || o is not JsonObject origin
                || !SigningKey.TryParse(origin.GetString("signer"), out SigningKey originSigner) || origin.GetInt("seq") is not long originSeq || originSeq < 1
                || !e.TryGet("event", out JsonValue? ev) || ev is not JsonObject eventObject)
            {
                error = "a compacted event needs origin {signer, seq} and event";
                return false;
            }

            compacted.Add(new CompactedEvent(originSigner, originSeq, eventObject));
        }

        selfState = new SelfStateDocument(state, held, compacted);
        return true;
    }
}

/// <summary>An epoch-key document <c>keys/&lt;epoch&gt;.json</c> (SPEC §12.2): the epoch key wrapped with HPKE for every reader device.</summary>
/// <param name="State">The signed document.</param>
/// <param name="Feed">The feed name.</param>
/// <param name="Owner">The feed owner.</param>
/// <param name="Epoch">The epoch.</param>
/// <param name="Recipients">The HPKE entries.</param>
public sealed record EpochKeysDocument(SignedState State, string Feed, IdentityKey Owner, long Epoch, IReadOnlyList<EpochKeyRecipient> Recipients)
{
    /// <summary>Parses and verifies an epoch-key document.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out EpochKeysDocument? keys, [NotNullWhen(false)] out string? error)
    {
        keys = null;
        if (!SignedState.TryParse(stored, "epoch-keys", DomainTags.EpochKeys, out SignedState? state, out error))
        {
            return false;
        }

        JsonObject d = state.Document;
        if (d.GetString("feed") is not string feed || !IdentityKey.TryParse(d.GetString("owner"), out IdentityKey owner)
            || d.GetInt("epoch") is not long epoch || epoch < 1 || !d.TryGet("recipients", out JsonValue? rv) || rv is not JsonArray recipients)
        {
            error = "missing or malformed epoch-keys fields";
            return false;
        }

        List<EpochKeyRecipient> list = [];
        foreach (JsonValue item in recipients.Items)
        {
            if (item is not JsonObject r || !KemKey.TryParse(r.GetString("kem"), out KemKey kem)
                || !Base64Url.TryDecode(r.GetString("enc"), out byte[]? enc) || enc.Length != 32
                || !Base64Url.TryDecode(r.GetString("ct"), out byte[]? ct) || ct.Length != 48)
            {
                error = "a recipient needs kem, enc (32 bytes) and ct (48 bytes)";
                return false;
            }

            list.Add(new EpochKeyRecipient(kem, enc, ct));
        }

        keys = new EpochKeysDocument(state, feed, owner, epoch, list);
        return true;
    }

    /// <summary>The HPKE <c>info</c> for a feed's epoch: <c>"bitbook/v1/epoch-key" || feed_id || uint64_be(epoch)</c> (SPEC §12.2).</summary>
    public static byte[] HpkeInfo(Key32 feedId, long epoch)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(epoch, 1);
        byte[] label = System.Text.Encoding.ASCII.GetBytes(DomainTags.EpochKeyInfo);
        byte[] info = new byte[label.Length + Key32.Length + 8];
        label.CopyTo(info, 0);
        feedId.Span.CopyTo(info.AsSpan(label.Length));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(label.Length + Key32.Length), (ulong)epoch);
        return info;
    }

    /// <summary>
    /// Signs a new version (the primary only, SPEC §3.2.1): <paramref name="epochKey"/> wrapped for each of
    /// <paramref name="recipients"/> (every member device and the owner's <c>full</c> and <c>node</c> devices), sorted by
    /// KEM key.
    /// </summary>
    /// <exception cref="ArgumentException">The feed isn't an audience feed, or the content isn't valid.</exception>
    public static EpochKeysDocument Create(string feed, IdentityKey owner, long epoch, long seq, Key32 epochKey, IEnumerable<KemKey> recipients, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        ArgumentNullException.ThrowIfNull(signer);
        if (!FeedName.TryParse(feed, out FeedName? name) || name.Kind is not (FeedKind.Main or FeedKind.Audience))
        {
            throw new ArgumentException("Only audience feeds (main, aud-*) have epoch keys.", nameof(feed));
        }

        byte[] info = HpkeInfo(name.FeedId(owner), epoch);
        List<JsonValue> entries = [];
        foreach (KemKey kem in recipients.Distinct().OrderBy(k => k.ToString(), StringComparer.Ordinal))
        {
            (byte[] enc, byte[] ct) = Hpke.Seal(kem.Key.Span, info, [], epochKey.Span);
            entries.Add(new JsonObject([
                new("kem", new JsonString(kem.ToString())),
                new("enc", new JsonString(Base64Url.Encode(enc))),
                new("ct", new JsonString(Base64Url.Encode(ct))),
            ]));
        }

        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("epoch-keys")),
            new("feed", new JsonString(feed)),
            new("owner", new JsonString(owner.ToString())),
            new("epoch", new JsonInt(epoch)),
            new("seq", new JsonInt(seq)),
            new("recipients", new JsonArray(entries)),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.EpochKeys, signer);
        return TryParse(stored, out EpochKeysDocument? keys, out string? error) ? keys : throw new ArgumentException($"Invalid epoch keys: {error}.");
    }

    /// <summary>The epoch key, opened with this device's KEM secret; false if the device isn't a recipient or the entry doesn't open.</summary>
    public bool TryOpen(ReadOnlySpan<byte> kemSecret, out Key32 epochKey)
    {
        epochKey = default;
        if (kemSecret.Length != Key32.Length || !FeedName.TryParse(Feed, out FeedName? name))
        {
            return false;
        }

        KemKey mine = KemKey.FromKey(X25519.PublicKeyFromSecret(kemSecret));
        if (Recipients.FirstOrDefault(r => r.Kem == mine) is not { } entry
            || !Hpke.TryOpen(kemSecret, entry.Enc, HpkeInfo(name.FeedId(Owner), Epoch), [], entry.Ciphertext, out byte[]? opened))
        {
            return false;
        }

        try
        {
            if (opened.Length != Key32.Length)
            {
                return false;
            }

            epochKey = new Key32(opened);
            return true;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(opened);
        }
    }
}

/// <summary>One HPKE-wrapped epoch key (SPEC §12.2).</summary>
/// <param name="Kem">The recipient device's KEM key.</param>
/// <param name="Enc">The encapsulated key (32 bytes).</param>
/// <param name="Ciphertext">The AEAD ciphertext of the epoch key (48 bytes).</param>
public sealed record EpochKeyRecipient(KemKey Kem, byte[] Enc, byte[] Ciphertext);

/// <summary>A mirror feed's <c>readers.json</c> (SPEC §12.4).</summary>
/// <param name="State">The signed document.</param>
/// <param name="Feed">The mirror feed name.</param>
/// <param name="Endpoints">The endpoints allowed to fetch the mirror feed, sorted.</param>
public sealed record ReadersDocument(SignedState State, string Feed, IReadOnlyList<EndpointKey> Endpoints)
{
    /// <summary>Parses and verifies a <c>readers.json</c>.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out ReadersDocument? readers, [NotNullWhen(false)] out string? error)
    {
        readers = null;
        if (!SignedState.TryParse(stored, "readers", DomainTags.Readers, out SignedState? state, out error))
        {
            return false;
        }

        if (state.Document.GetString("feed") is not string feed || !feed.StartsWith("mirror-", StringComparison.Ordinal)
            || !StateParsing.TryReadSortedStrings(state.Document, "endpoints", out List<string>? texts, out error))
        {
            error ??= "readers.json belongs to a mirror feed";
            return false;
        }

        List<EndpointKey> endpoints = [];
        foreach (string t in texts)
        {
            if (!EndpointKey.TryParse(t, out EndpointKey e))
            {
                error = "an endpoint isn't an endpoint key";
                return false;
            }

            endpoints.Add(e);
        }

        readers = new ReadersDocument(state, feed, endpoints);
        return true;
    }

    /// <summary>Signs a new version (the primary only, SPEC §12.4): the endpoints allowed to fetch <paramref name="feed"/>, sorted.</summary>
    /// <exception cref="ArgumentException">The content isn't a valid <c>readers.json</c>.</exception>
    public static ReadersDocument Create(string feed, long seq, IEnumerable<EndpointKey> endpoints, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(signer);
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("readers")),
            new("feed", new JsonString(feed)),
            new("seq", new JsonInt(seq)),
            new("endpoints", new JsonArray(endpoints.Select(e => e.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(e => new JsonString(e)))),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Readers, signer);
        return TryParse(stored, out ReadersDocument? readers, out string? error) ? readers : throw new ArgumentException($"Invalid readers.json: {error}.");
    }
}

/// <summary>Parsing helpers shared by the state documents.</summary>
internal static class StateParsing
{
    /// <summary>A list of strings sorted byte-wise (ordinal on ASCII bech32m) with no duplicates.</summary>
    public static bool TryReadSortedStrings(JsonObject d, string name, [NotNullWhen(true)] out List<string>? values, [NotNullWhen(false)] out string? error)
    {
        values = null;
        if (!d.TryGet(name, out JsonValue? v) || v is not JsonArray a || a.Items.Any(i => i is not JsonString))
        {
            error = $"{name} must be a list of strings";
            return false;
        }

        List<string> list = [.. a.Items.Cast<JsonString>().Select(s => s.Value)];
        for (int i = 1; i < list.Count; i++)
        {
            if (string.CompareOrdinal(list[i - 1], list[i]) >= 0)
            {
                error = $"{name} must be sorted byte-wise with no duplicates (SPEC §7.3)";
                return false;
            }
        }

        values = list;
        error = null;
        return true;
    }

    /// <summary>A <c>held</c> version vector as JSON: signing key → batch <c>seq</c>, keys in byte order.</summary>
    public static JsonObject HeldObject(IReadOnlyDictionary<SigningKey, long> held)
    {
        return new JsonObject([.. held.Select(h => new KeyValuePair<string, JsonValue>(h.Key.ToString(), new JsonInt(h.Value))).OrderBy(m => m.Key, StringComparer.Ordinal)]);
    }

    /// <summary>A <c>held</c> version vector: signing key → batch <c>seq</c> ≥ 0.</summary>
    public static bool TryReadHeld(JsonObject d, [NotNullWhen(true)] out Dictionary<SigningKey, long>? held)
    {
        held = null;
        if (!d.TryGet("held", out JsonValue? v) || v is not JsonObject o)
        {
            return false;
        }

        Dictionary<SigningKey, long> result = [];
        foreach (KeyValuePair<string, JsonValue> m in o.Members)
        {
            if (!SigningKey.TryParse(m.Key, out SigningKey signer) || m.Value is not JsonInt seq || seq.Value < 0)
            {
                return false;
            }

            result[signer] = seq.Value;
        }

        held = result;
        return true;
    }
}
