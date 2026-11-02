// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Encodings;

namespace BitBook.Core.Devices;

/// <summary>The rules between <c>devices.json</c> versions (SPEC §3.2).</summary>
public static class DeviceListRules
{
    /// <summary>
    /// The same-<c>seq</c> tie-break: the version whose payload has the higher BLAKE3 hash (byte-wise) wins.
    /// </summary>
    public static DeviceList Winner(DeviceList a, DeviceList b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Seq != b.Seq)
        {
            return a.Seq > b.Seq ? a : b;
        }

        return a.PayloadHash.Bytes.Span.SequenceCompareTo(b.PayloadHash.Bytes.Span) >= 0 ? a : b;
    }

    /// <summary>
    /// Checks that <paramref name="next"/> may follow <paramref name="previous"/>: same identity, higher <c>seq</c>,
    /// no entry dropped or changed, revocations only tightened, and <c>former_primaries</c> append-only.
    /// </summary>
    public static bool IsValidSuccessor(DeviceList previous, DeviceList next, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        error = null;
        if (previous.Identity != next.Identity)
        {
            error = "a different identity";
        }
        else if (next.Seq <= previous.Seq)
        {
            error = "seq must increase";
        }
        else
        {
            error = CheckEntries(previous, next) ?? CheckPrimaries(previous, next);
        }

        return error is null;
    }

    /// <summary>
    /// Whether <paramref name="list"/> already holds everything of <paramref name="merged"/> (SPEC §3.2 convergence): every
    /// entry, each revocation at least as tight, every former primary. If not, an identity-key holder signs the merge.
    /// </summary>
    public static bool Covers(DeviceList list, MergedDeviceList merged)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(merged);
        return merged.FormerPrimaries.All(list.FormerPrimaries.Contains)
            && merged.Devices.All(d => list.FindByEndpoint(d.Endpoint) is { } mine
                && (d.Revoked is null || (mine.Revoked is not null && Tightest(mine.Revoked, d.Revoked) is { } t && t.At == mine.Revoked.At && SameLastSeq(t, mine.Revoked))));
    }

    /// <summary>Whether <paramref name="other"/> holds something <paramref name="list"/> lacks, so the two must be merged (SPEC §3.2).</summary>
    public static bool Diverges(DeviceList list, DeviceList other)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(other);
        return list.Identity == other.Identity && !Covers(list, Merge([list, other]));
    }

    private static bool SameLastSeq(DeviceRevocation a, DeviceRevocation b)
    {
        return a.LastSeq.Count == b.LastSeq.Count && a.LastSeq.All(kv => b.LastSeq.TryGetValue(kv.Key, out long v) && v == kv.Value);
    }

    /// <summary>
    /// Key uniqueness across identities (SPEC §3.2): the first device of <paramref name="candidate"/> whose endpoint, signing
    /// or KEM key appears in another identity's list among <paramref name="others"/>, as an error to quarantine and warn
    /// with; <see langword="null"/> if none does.
    /// </summary>
    public static string? KeyClash(DeviceList candidate, IEnumerable<DeviceList> others)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(others);
        Dictionary<Key32, IdentityKey> owners = [];
        foreach (DeviceList other in others.Where(o => o.Identity != candidate.Identity))
        {
            foreach (DeviceEntry entry in other.Devices)
            {
                owners.TryAdd(entry.Endpoint.Key, other.Identity);
                owners.TryAdd(entry.Signing.Key, other.Identity);
                owners.TryAdd(entry.Kem.Key, other.Identity);
            }
        }

        foreach (DeviceEntry entry in candidate.Devices)
        {
            foreach (Key32 key in new[] { entry.Endpoint.Key, entry.Signing.Key, entry.Kem.Key })
            {
                if (owners.TryGetValue(key, out IdentityKey owner))
                {
                    return $"the device '{entry.Name}' is also in {owner}'s device list (SPEC §3.2 key uniqueness)";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a receiver holding <paramref name="held"/> takes <paramref name="next"/> instead (SPEC §3.2): a valid
    /// successor at a higher <c>seq</c>, or the tie-break winner at the same <c>seq</c>. Anything else keeps the held version.
    /// </summary>
    public static bool Replaces(DeviceList held, DeviceList next)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(next);
        return held.Identity == next.Identity && (next.Seq > held.Seq ? IsValidSuccessor(held, next, out _) : next.Seq == held.Seq && next.PayloadHash != held.PayloadHash && Winner(held, next) == next);
    }

    /// <summary>
    /// What a signer must merge before signing (SPEC §3.2 "Merging before signing"): the union of all entries (keys
    /// and role from their first version), the tightest revocation of each device, <c>primary</c> from the
    /// highest-<c>seq</c> version (tie-break winner on a tie), and the union of <c>former_primaries</c>: that version's
    /// list, then each other version's additions, by descending <c>seq</c> and payload hash.
    /// </summary>
    public static MergedDeviceList Merge(IReadOnlyCollection<DeviceList> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        if (versions.Count == 0)
        {
            throw new ArgumentException("Nothing to merge.", nameof(versions));
        }

        List<DeviceList> ordered = [.. versions.OrderBy(v => v.Seq)];
        DeviceList newest = ordered.Aggregate(Winner);
        Dictionary<Key32, DeviceEntry> byEndpoint = [];
        List<Key32> order = [];
        List<EndpointKey> former = [];
        foreach (DeviceList version in ordered)
        {
            foreach (DeviceEntry entry in version.Devices)
            {
                if (!byEndpoint.TryGetValue(entry.Endpoint.Key, out DeviceEntry? existing))
                {
                    byEndpoint[entry.Endpoint.Key] = entry;
                    order.Add(entry.Endpoint.Key);
                }
                else
                {
                    byEndpoint[entry.Endpoint.Key] = existing with { Revoked = Tightest(existing.Revoked, entry.Revoked) };
                }
            }

        }

        // The kept version's list first, so the merge is a valid successor of it (append-only), then what the others add,
        // newest version first (SPEC §3.2, E13): every signer merging the same versions gets the same list.
        foreach (DeviceList version in versions.OrderByDescending(v => v.Seq).ThenByDescending(v => v.PayloadHash.ToHex(), StringComparer.Ordinal).Prepend(newest))
        {
            foreach (EndpointKey f in version.FormerPrimaries.Where(f => !former.Contains(f)))
            {
                former.Add(f);
            }
        }

        return new MergedDeviceList(newest.Seq, newest.Primary, former, [.. order.Select(k => byEndpoint[k])]);
    }

    /// <summary>
    /// The tightest of two revocations: revoked if either revokes, the earlier <c>at</c>, and only the feeds both
    /// list, at their minimum <c>last_seq</c> (a missing feed means no valid batch, which is tighter).
    /// </summary>
    public static DeviceRevocation? Tightest(DeviceRevocation? a, DeviceRevocation? b)
    {
        if (a is null || b is null)
        {
            return a ?? b;
        }

        Dictionary<Key32, long> last = [];
        foreach (KeyValuePair<Key32, long> kv in a.LastSeq)
        {
            if (b.LastSeq.TryGetValue(kv.Key, out long other))
            {
                last[kv.Key] = Math.Min(kv.Value, other);
            }
        }

        return new DeviceRevocation(a.At <= b.At ? a.At : b.At, last);
    }

    private static string? CheckEntries(DeviceList previous, DeviceList next)
    {
        foreach (DeviceEntry old in previous.Devices)
        {
            DeviceEntry? now = next.FindByEndpoint(old.Endpoint);
            if (now is null)
            {
                return $"entry '{old.Name}' was dropped";
            }

            if (now.Signing != old.Signing || now.Kem != old.Kem || now.Role != old.Role)
            {
                return $"entry '{old.Name}' changed its keys or role";
            }

            if (old.Revoked is DeviceRevocation r && CheckTightened(r, now.Revoked) is string error)
            {
                return $"entry '{old.Name}': {error}";
            }
        }

        return null;
    }

    private static string? CheckTightened(DeviceRevocation previous, DeviceRevocation? next)
    {
        if (next is null)
        {
            return "un-revoked";
        }

        if (next.At > previous.At)
        {
            return "revocation time moved later";
        }

        foreach (KeyValuePair<Key32, long> kv in next.LastSeq)
        {
            if (!previous.LastSeq.TryGetValue(kv.Key, out long old))
            {
                return "a feed was added to an existing revocation";
            }

            if (kv.Value > old)
            {
                return "last_seq increased";
            }
        }

        return null;
    }

    private static string? CheckPrimaries(DeviceList previous, DeviceList next)
    {
        if (next.FormerPrimaries.Count < previous.FormerPrimaries.Count
            || !previous.FormerPrimaries.SequenceEqual(next.FormerPrimaries.Take(previous.FormerPrimaries.Count)))
        {
            return "former_primaries must be append-only";
        }

        if (next.Primary != previous.Primary && !next.FormerPrimaries.Contains(previous.Primary))
        {
            return "a primary change must append the previous primary to former_primaries";
        }

        return null;
    }
}

/// <summary>The content a signer must sign after merging (SPEC §3.2), at a <c>seq</c> above <see cref="HighestSeq"/>.</summary>
/// <param name="HighestSeq">The highest <c>seq</c> among the merged versions.</param>
/// <param name="Primary">The primary to keep.</param>
/// <param name="FormerPrimaries">The union of former primaries.</param>
/// <param name="Devices">The merged entries.</param>
public sealed record MergedDeviceList(long HighestSeq, EndpointKey Primary, IReadOnlyList<EndpointKey> FormerPrimaries, IReadOnlyList<DeviceEntry> Devices);
