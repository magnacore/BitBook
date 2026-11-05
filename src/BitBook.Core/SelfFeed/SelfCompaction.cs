// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Manifests;
using BitBook.Core.State;

namespace BitBook.Core.SelfFeed;

/// <summary>
/// Self-feed compaction (SPEC §7.5, TODO 4.10a): what <c>state.json</c> holds, and which events may be pruned. Pure rules:
/// the daemon decides when, and writes.
/// </summary>
public static class SelfCompaction
{
    /// <summary>Events younger than this are never pruned: pruned events can't be restored (SPEC §7.5 SHOULD NOT).</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromDays(30);

    /// <summary>How far ahead of the clock an event is pending, never folded into <c>state.json</c> nor pruned (SPEC §7.5).</summary>
    public static readonly TimeSpan PendingAhead = TimeSpan.FromHours(24);

    /// <summary>
    /// The events <c>state.json</c> embeds for <paramref name="held"/> (SPEC §7.5): of the events each chain added up to
    /// <c>held[chain]</c> (pending ones left out), what <see cref="SelfFold.Compact"/> keeps, each with its origin.
    /// </summary>
    public static IReadOnlyList<CompactedEvent> ForState(IEnumerable<(SelfEvent Event, Origin Origin)> events, IReadOnlyDictionary<SigningKey, long> held, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(held);
        Dictionary<SelfEvent, Origin> covered = [];
        foreach ((SelfEvent e, Origin origin) in events)
        {
            if (held.TryGetValue(origin.Signer, out long upTo) && origin.Seq <= upTo && !IsPending(e, now))
            {
                covered.TryAdd(e, origin);
            }
        }

        return [.. SelfFold.Compact(covered.Keys, now).Select(e => new CompactedEvent(covered[e].Signer, covered[e].Seq, e.Document))];
    }

    /// <summary>
    /// Whether an event that chain <paramref name="origin"/> added may be pruned (SPEC §7.5): its <c>seq</c> is within
    /// <c>held</c> both in the current <c>state.json</c> and in the latest progress document of every non-revoked own
    /// <c>full</c> and <c>node</c> device (one unknown, or without the chain, blocks it), it isn't pending, and it's at
    /// least <see cref="MinimumAge"/> old.
    /// </summary>
    public static bool MayPrune(
        SelfEvent selfEvent, Origin origin, DateTimeOffset now, IReadOnlyDictionary<SigningKey, long>? stateHeld, DeviceList devices, IReadOnlyDictionary<EndpointKey, ProgressDocument> progress)
    {
        ArgumentNullException.ThrowIfNull(selfEvent);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(progress);
        if (stateHeld is null || !Covers(stateHeld, origin) || IsPending(selfEvent, now) || now - selfEvent.Id.Time < MinimumAge)
        {
            return false;
        }

        return devices.Devices
            .Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node)
            .All(d => progress.TryGetValue(d.Endpoint, out ProgressDocument? p) && Covers(p.Held, origin));
    }

    private static bool Covers(IReadOnlyDictionary<SigningKey, long> held, Origin origin)
    {
        return held.TryGetValue(origin.Signer, out long upTo) && origin.Seq <= upTo;
    }

    private static bool IsPending(SelfEvent selfEvent, DateTimeOffset now)
    {
        return selfEvent.Id.Time > now + PendingAhead;
    }
}
