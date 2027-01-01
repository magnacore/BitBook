// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon;

/// <summary>The daemon's background timings, in one place so tests can run them faster.</summary>
/// <param name="FriendRetry">How often an undelivered <c>FRIEND_ACCEPT</c> or <c>FRIEND_REJECT</c> is retried.</param>
/// <param name="WatchQuiet">How long a feed must be quiet before hand changes are handled (an editor's save is several writes).</param>
/// <param name="FullCheck">How often every feed is checked in full for hand changes anyway.</param>
/// <param name="AntiEntropy">How often friends are asked for heads (SPEC §9.4: 5 minutes).</param>
/// <param name="AntiEntropyJitter">Random spread around <paramref name="AntiEntropy"/> (SPEC §9.4: ± 60 s).</param>
/// <param name="PresenceInterval">The least time between two presence documents (SPEC §10.3: 5 minutes).</param>
public sealed record DaemonTimings(TimeSpan FriendRetry, TimeSpan WatchQuiet, TimeSpan FullCheck, TimeSpan AntiEntropy, TimeSpan AntiEntropyJitter, TimeSpan PresenceInterval)
{
    /// <summary>
    /// The largest <c>HEADS</c> answer this daemon sends (SPEC §16: one message, 1 MiB). Only tests make it smaller, to
    /// reach a full answer without a thousand feeds.
    /// </summary>
    public int HeadsReplyBytes { get; init; } = Core.Limits.MessageBytes;

    /// <summary>
    /// How long the daemon's rounds and publications wait after one failed before they try again (<c>LongRunning</c>),
    /// where the next one isn't due sooner.
    /// </summary>
    public TimeSpan AfterFailure { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after an unlock the rounds come every few seconds while something is missing: another own device's part of
    /// the feeds, or the devices of a friend this device recovers through.
    /// </summary>
    public TimeSpan CatchUpWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How often a device that recovers through a friend asks again after <see cref="CatchUpWindow"/>, for up to an hour: the
    /// friend approves it by hand, and nothing tells it when they did (TODO 5.31).
    /// </summary>
    public TimeSpan ApprovalInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a sync round waits for one of its steps (one of them: all friends, side by side) before it goes on without
    /// it. The step itself goes on too.
    /// </summary>
    public TimeSpan RoundPatience { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long own devices get to hand over a newer device list before this device signs the next one.</summary>
    public TimeSpan OwnListRefresh { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The same before a revocation: whoever has the lost device mustn't be able to put it off.</summary>
    public TimeSpan OwnListRefreshRevoking { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often retention and the disk cap run (SPEC §13; they also run at every unlock).</summary>
    public TimeSpan RetentionInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>
    /// How often a storage device asks the owner's devices for new mirror batches (TODO 5.1d). Often, because a post it
    /// hasn't fetched when its author closes the laptop reaches nobody until they're back; asking is one small message.
    /// </summary>
    public TimeSpan StorageFetchInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often own feeds are checked for a snapshot that's due (SPEC §8.1; also at every unlock).</summary>
    public TimeSpan SnapshotCheckInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>How often the self feed's progress document and compaction are looked at (SPEC §7.5; also at unlock and after other own devices' events).</summary>
    public TimeSpan SelfMaintenanceInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>How many self events beyond the current <c>state.json</c> make the primary write a new one (SPEC §7.5).</summary>
    public int SelfCompactionThreshold { get; init; } = 500;

    /// <summary>The per-friend-feed storage quota (SPEC §16: 10 GiB). Only tests make it smaller.</summary>
    public long QuotaFeedBytes { get; init; } = Sync.FriendQuotas.FeedBytes;

    /// <summary>The per-friend hourly batch quota (SPEC §16: 600). Only tests make it smaller.</summary>
    public int QuotaBatchesPerHour { get; init; } = Sync.FriendQuotas.BatchesPerHour;

    /// <summary>The production timings.</summary>
    public static DaemonTimings Default { get; } =
        new(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5));
}
