// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Devices;

/// <summary>A device role (SPEC §3.2).</summary>
public enum DeviceRole
{
    /// <summary>The user's normal devices: they author content.</summary>
    Full,

    /// <summary>An always-on node that stores and serves, and never authors content.</summary>
    Node,

    /// <summary>A semi-trusted node that holds ciphertext only (SPEC §12).</summary>
    Storage,
}

/// <summary>A device's revocation (SPEC §3.2).</summary>
/// <param name="At">When the device was lost ("the last time you had this device").</param>
/// <param name="LastSeq">Per feed ID, the last valid batch <c>seq</c> of the device's chain. A missing feed means none.</param>
public sealed record DeviceRevocation(DateTimeOffset At, IReadOnlyDictionary<Key32, long> LastSeq);

/// <summary>A device's claim to belong to an identity: signatures by its signing and endpoint keys (SPEC §3.2).</summary>
/// <param name="BySigningKey">The signature by the entry's signing key.</param>
/// <param name="ByEndpointKey">The signature by the entry's endpoint key.</param>
public sealed record DeviceClaim(SignatureValue BySigningKey, SignatureValue ByEndpointKey)
{
    /// <summary>The claimed bytes: <c>identity || endpoint || signing || kem</c> (raw public keys).</summary>
    public static byte[] Payload(IdentityKey identity, EndpointKey endpoint, SigningKey signing, KemKey kem)
    {
        return [.. identity.Key.Span, .. endpoint.Key.Span, .. signing.Key.Span, .. kem.Key.Span];
    }

    /// <summary>Creates a claim. Only the device itself can do this: it needs both private keys.</summary>
    public static DeviceClaim Create(IdentityKey identity, Ed25519KeyPair endpointKey, Ed25519KeyPair signingKey, KemKey kem)
    {
        ArgumentNullException.ThrowIfNull(endpointKey);
        ArgumentNullException.ThrowIfNull(signingKey);
        byte[] payload = Payload(identity, new EndpointKey(endpointKey.PublicKey), new SigningKey(signingKey.PublicKey), kem);
        return new DeviceClaim(signingKey.Sign(DomainTags.DeviceClaim, payload), endpointKey.Sign(DomainTags.DeviceClaim, payload));
    }

    /// <summary>The claim as written in <c>devices.json</c> and <c>DEVICE_CLAIM</c>: <c>{ "signing": …, "endpoint": … }</c>.</summary>
    public JsonObject ToJson()
    {
        return new JsonObject([
            new("signing", new JsonString(BySigningKey.ToString())),
            new("endpoint", new JsonString(ByEndpointKey.ToString())),
        ]);
    }

    /// <summary>Reads a claim object (its signatures are checked by <see cref="Verify"/>).</summary>
    public static bool TryRead(JsonValue? value, [NotNullWhen(true)] out DeviceClaim? claim)
    {
        claim = null;
        if (value is not JsonObject c || !SignatureValue.TryParse(c.GetString("signing"), out SignatureValue bySigning)
            || !SignatureValue.TryParse(c.GetString("endpoint"), out SignatureValue byEndpoint))
        {
            return false;
        }

        claim = new DeviceClaim(bySigning, byEndpoint);
        return true;
    }

    /// <summary>Verifies both signatures for this identity and these keys.</summary>
    public bool Verify(IdentityKey identity, EndpointKey endpoint, SigningKey signing, KemKey kem)
    {
        byte[] payload = Payload(identity, endpoint, signing, kem);
        return Ed25519Verifier.Verify(signing.Key, DomainTags.DeviceClaim, payload, BySigningKey)
            && Ed25519Verifier.Verify(endpoint.Key, DomainTags.DeviceClaim, payload, ByEndpointKey);
    }
}

/// <summary>One entry of <c>devices.json</c> (SPEC §3.2).</summary>
/// <param name="Name">The display name.</param>
/// <param name="Endpoint">The Iroh endpoint key.</param>
/// <param name="Signing">The content signing key.</param>
/// <param name="Kem">The KEM key.</param>
/// <param name="Role">The role.</param>
/// <param name="Added">When it was added.</param>
/// <param name="Claim">The device's claim.</param>
/// <param name="Revoked">The revocation, if revoked.</param>
public sealed record DeviceEntry(
    string Name, EndpointKey Endpoint, SigningKey Signing, KemKey Kem, DeviceRole Role, DateTimeOffset Added, DeviceClaim Claim, DeviceRevocation? Revoked)
{
    /// <summary>Whether the device is revoked.</summary>
    public bool IsRevoked => Revoked is not null;
}

/// <summary>
/// A verified <c>devices.json</c> (SPEC §3.2): signed by the identity key, every entry claimed by its own device,
/// every key unique, and a valid primary.
/// </summary>
public sealed class DeviceList
{
    private DeviceList(IdentityKey identity, long seq, EndpointKey primary, IReadOnlyList<EndpointKey> formerPrimaries, IReadOnlyList<DeviceEntry> devices, byte[] stored, byte[] payload)
    {
        Identity = identity;
        Seq = seq;
        Primary = primary;
        FormerPrimaries = formerPrimaries;
        Devices = devices;
        StoredBytes = stored;
        Payload = payload;
    }

    /// <summary>The identity that signs this list.</summary>
    public IdentityKey Identity { get; }

    /// <summary>The version number.</summary>
    public long Seq { get; }

    /// <summary>The primary device's endpoint (SPEC §3.2.1).</summary>
    public EndpointKey Primary { get; }

    /// <summary>Earlier primaries, oldest first.</summary>
    public IReadOnlyList<EndpointKey> FormerPrimaries { get; }

    /// <summary>The entries.</summary>
    public IReadOnlyList<DeviceEntry> Devices { get; }

    /// <summary>The canonical stored bytes.</summary>
    public ReadOnlyMemory<byte> StoredBytes { get; }

    /// <summary>The signed payload (canonical JSON without <c>sig</c>).</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>The BLAKE3 hash of the payload, for the same-<c>seq</c> tie-break (SPEC §3.2).</summary>
    public HashValue PayloadHash => Hashing.Blake3(Payload.Span);

    /// <summary>The entry with this endpoint, or <see langword="null"/>.</summary>
    public DeviceEntry? FindByEndpoint(EndpointKey endpoint)
    {
        return Devices.FirstOrDefault(d => d.Endpoint == endpoint);
    }

    /// <summary>The entry with this signing key, or <see langword="null"/>.</summary>
    public DeviceEntry? FindBySigning(SigningKey signing)
    {
        return Devices.FirstOrDefault(d => d.Signing == signing);
    }

    /// <summary>
    /// Whether a batch of <paramref name="signer"/>'s chain in feed <paramref name="feedId"/> at <paramref name="seq"/>
    /// is allowed by revocation (SPEC §3.2, fail closed). It doesn't check role rights.
    /// </summary>
    public bool IsChainSeqValid(SigningKey signer, Key32 feedId, long seq)
    {
        DeviceEntry? entry = FindBySigning(signer);
        if (entry is null)
        {
            return false;
        }

        return entry.Revoked is null || (entry.Revoked.LastSeq.TryGetValue(feedId, out long last) && seq <= last);
    }

    /// <summary>Parses and fully verifies stored bytes.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out DeviceList? list, [NotNullWhen(false)] out string? error)
    {
        list = null;
        if (!StrictJson.TryParse(stored, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject doc || !IdentityKey.TryParse(doc.GetString("identity"), out IdentityKey identity))
        {
            error = "missing or malformed identity";
            return false;
        }

        if (!SignedJson.TryVerify(stored, DomainTags.Devices, identity.Key, out _, out error))
        {
            return false;
        }

        return TryBuild(doc, identity, stored.ToArray(), out list, out error);
    }

    /// <summary>Signs a new version with the identity key (for identity-key holders: pairing, revocation, promotion).</summary>
    /// <exception cref="ArgumentException">The content isn't a valid device list.</exception>
    public static DeviceList Create(Ed25519KeyPair identityKey, long seq, EndpointKey primary, IEnumerable<EndpointKey> formerPrimaries, IEnumerable<DeviceEntry> devices)
    {
        ArgumentNullException.ThrowIfNull(identityKey);
        IdentityKey identity = new(identityKey.PublicKey);
        JsonObject doc = ToJson(identity, seq, primary, formerPrimaries, devices);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Devices, identityKey);
        return TryParse(stored, out DeviceList? list, out string? error) ? list : throw new ArgumentException($"Invalid device list: {error}.");
    }

    private static JsonObject ToJson(IdentityKey identity, long seq, EndpointKey primary, IEnumerable<EndpointKey> formerPrimaries, IEnumerable<DeviceEntry> devices)
    {
        return new JsonObject([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("devices")),
            new("identity", new JsonString(identity.ToString())),
            new("seq", new JsonInt(seq)),
            new("primary", new JsonString(primary.ToString())),
            new("former_primaries", new JsonArray(formerPrimaries.Select(p => new JsonString(p.ToString())))),
            new("devices", new JsonArray(devices.Select(EntryToJson))),
        ]);
    }

    private static JsonObject EntryToJson(DeviceEntry d)
    {
        List<KeyValuePair<string, JsonValue>> members =
        [
            new("name", new JsonString(d.Name)),
            new("endpoint", new JsonString(d.Endpoint.ToString())),
            new("signing", new JsonString(d.Signing.ToString())),
            new("kem", new JsonString(d.Kem.ToString())),
            new("role", new JsonString(RoleName(d.Role))),
            new("added", new JsonString(Rfc3339.Format(d.Added))),
            new("claim", d.Claim.ToJson()),
        ];
        if (d.Revoked is DeviceRevocation r)
        {
            members.Add(new("revoked", new JsonObject([
                new("at", new JsonString(Rfc3339.Format(r.At))),
                new("last_seq", new JsonObject(r.LastSeq.OrderBy(kv => kv.Key.ToHex(), StringComparer.Ordinal)
                    .Select(kv => new KeyValuePair<string, JsonValue>(kv.Key.ToHex(), new JsonInt(kv.Value))))),
            ])));
        }

        return new JsonObject(members);
    }

    /// <summary>A role as written (<c>full</c>, <c>node</c> or <c>storage</c>), or <see langword="null"/>.</summary>
    internal static DeviceRole? ParseRole(string? name)
    {
        return name switch
        {
            "full" => DeviceRole.Full,
            "node" => DeviceRole.Node,
            "storage" => DeviceRole.Storage,
            _ => null,
        };
    }

    internal static string RoleName(DeviceRole role)
    {
        return role switch
        {
            DeviceRole.Full => "full",
            DeviceRole.Node => "node",
            DeviceRole.Storage => "storage",
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
    }

    private static bool TryBuild(JsonObject doc, IdentityKey identity, byte[] stored, [NotNullWhen(true)] out DeviceList? list, [NotNullWhen(false)] out string? error)
    {
        list = null;
        if (doc.GetInt("format") != ProtocolConstants.FormatVersion || doc.GetString("type") != "devices")
        {
            error = "not a format-1 devices document";
            return false;
        }

        if (doc.GetInt("seq") is not long seq || seq < 1)
        {
            error = "seq must be a positive integer";
            return false;
        }

        if (!EndpointKey.TryParse(doc.GetString("primary"), out EndpointKey primary))
        {
            error = "missing or malformed primary";
            return false;
        }

        if (!doc.TryGet("former_primaries", out JsonValue? formerValue) || formerValue is not JsonArray formerArray)
        {
            error = "missing former_primaries";
            return false;
        }

        List<EndpointKey> former = [];
        foreach (JsonValue f in formerArray.Items)
        {
            if (f is not JsonString fs || !EndpointKey.TryParse(fs.Value, out EndpointKey fe))
            {
                error = "malformed former_primaries";
                return false;
            }

            former.Add(fe);
        }

        if (!doc.TryGet("devices", out JsonValue? devicesValue) || devicesValue is not JsonArray devicesArray || devicesArray.Items.Count == 0)
        {
            error = "devices must be a non-empty array";
            return false;
        }

        if (devicesArray.Items.Count > Limits.DevicesPerList)
        {
            error = $"more than {Limits.DevicesPerList} devices (SPEC §16)";
            return false;
        }

        List<DeviceEntry> entries = [];
        HashSet<Key32> seenKeys = [];
        foreach (JsonValue item in devicesArray.Items)
        {
            if (!TryParseEntry(item, identity, out DeviceEntry? entry, out error))
            {
                return false;
            }

            if (!seenKeys.Add(entry.Endpoint.Key) || !seenKeys.Add(entry.Signing.Key) || !seenKeys.Add(entry.Kem.Key))
            {
                error = $"a key of '{entry.Name}' appears twice (SPEC §3.2 key uniqueness)";
                return false;
            }

            entries.Add(entry);
        }

        DeviceEntry? primaryEntry = entries.FirstOrDefault(e => e.Endpoint == primary);
        if (primaryEntry is null || primaryEntry.IsRevoked || primaryEntry.Role == DeviceRole.Storage)
        {
            error = "the primary must be a listed, non-revoked full or node device (SPEC §3.2)";
            return false;
        }

        if (former.Any(f => entries.All(e => e.Endpoint != f)))
        {
            error = "every former primary must be a listed device";
            return false;
        }

        list = new DeviceList(identity, seq, primary, former, entries, stored, SignedJson.Payload(doc));
        error = null;
        return true;
    }

    private static bool TryParseEntry(JsonValue item, IdentityKey identity, [NotNullWhen(true)] out DeviceEntry? entry, [NotNullWhen(false)] out string? error)
    {
        entry = null;
        if (item is not JsonObject e)
        {
            error = "a device entry isn't an object";
            return false;
        }

        string? name = e.GetString("name");
        if (string.IsNullOrEmpty(name)
            || !EndpointKey.TryParse(e.GetString("endpoint"), out EndpointKey endpoint)
            || !SigningKey.TryParse(e.GetString("signing"), out SigningKey signing)
            || !KemKey.TryParse(e.GetString("kem"), out KemKey kem)
            || !Rfc3339.TryParse(e.GetString("added"), out DateTimeOffset added))
        {
            error = "a device entry has a missing or malformed name, key or added time";
            return false;
        }

        DeviceRole? role = ParseRole(e.GetString("role"));
        if (role is null)
        {
            error = $"device '{name}' has an unknown role";
            return false;
        }

        if (!e.TryGet("claim", out JsonValue? claimValue) || !DeviceClaim.TryRead(claimValue, out DeviceClaim? claim))
        {
            error = $"device '{name}' has no claim";
            return false;
        }

        if (!claim.Verify(identity, endpoint, signing, kem))
        {
            error = $"device '{name}' has an invalid claim for this identity (SPEC §3.2)";
            return false;
        }

        DeviceRevocation? revoked = null;
        if (e.TryGet("revoked", out JsonValue? revokedValue))
        {
            if (!TryParseRevocation(revokedValue, out revoked))
            {
                error = $"device '{name}' has a malformed revocation";
                return false;
            }
        }

        entry = new DeviceEntry(name, endpoint, signing, kem, role.Value, added, claim, revoked);
        error = null;
        return true;
    }

    private static bool TryParseRevocation(JsonValue value, [NotNullWhen(true)] out DeviceRevocation? revocation)
    {
        revocation = null;
        if (value is not JsonObject r || !Rfc3339.TryParse(r.GetString("at"), out DateTimeOffset at)
            || !r.TryGet("last_seq", out JsonValue? lastValue) || lastValue is not JsonObject last)
        {
            return false;
        }

        Dictionary<Key32, long> lastSeq = [];
        foreach (KeyValuePair<string, JsonValue> m in last.Members)
        {
            if (m.Key.Length != 64 || !m.Key.All(ch => char.IsAsciiDigit(ch) || ch is >= 'a' and <= 'f') || m.Value is not JsonInt n || n.Value < 0)
            {
                return false;
            }

            lastSeq[new Key32(Convert.FromHexString(m.Key))] = n.Value;
        }

        revocation = new DeviceRevocation(at, lastSeq);
        return true;
    }
}
