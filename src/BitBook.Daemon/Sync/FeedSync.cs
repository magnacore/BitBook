// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using BitBook.Contracts;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Mirrors;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;
using BitBook.Core.State;
using BitBook.Daemon.Media;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Watching;
using BitBook.Net;
using CoreRecord = BitBook.Core.Records.Record;

namespace BitBook.Daemon.Sync;

/// <summary>Which media downloads on its own (SPEC §14); the rest waits for the user to ask.</summary>
/// <param name="AutoBytes">Media up to this size from friends.</param>
/// <param name="CloseFriendsBytes">Media up to this size from friends in <c>aud-close</c>.</param>
/// <param name="IsCloseFriend">Whether an identity is in this user's <c>aud-close</c>.</param>
public sealed record MediaPolicy(long AutoBytes, long CloseFriendsBytes, Func<IdentityKey, bool> IsCloseFriend)
{
    /// <summary>What a download never takes: the folder's disk keeps at least this much free (TODO 3.5, 1 GiB).</summary>
    public const long ReserveBytes = 1L * 1024 * 1024 * 1024;

    /// <summary>The free bytes on the folder's disk, if known (the daemon's <see cref="Media.IDiskSpace"/>).</summary>
    public Func<long>? FreeBytes { get; init; }

    /// <summary>Takes the space for an encrypted copy of this size, if there's room (a <c>storage</c> device, TODO 5.10a); <see langword="null"/> for no limit.</summary>
    public Func<long, bool>? TakesCopy { get; init; }

    /// <summary>Whether a media file of <paramref name="size"/> from <paramref name="owner"/> downloads on its own.</summary>
    public bool Downloads(IdentityKey owner, long size)
    {
        return size <= (IsCloseFriend(owner) ? Math.Max(AutoBytes, CloseFriendsBytes) : AutoBytes) && Fits(size);
    }

    /// <summary>
    /// What friends' posts and the other small files never take. Far less than <see cref="ReserveBytes"/>: text still
    /// arrives when there's no room for media, but friends can't fill the disk with it (THREAT_MODEL A7).
    /// </summary>
    public const long LastBytes = 128L * 1024 * 1024;

    /// <summary>How many more bytes of a friend's small files the disk takes.</summary>
    public long DiskRoom()
    {
        return FreeBytes is { } free ? Math.Max(free() - LastBytes, 0) : long.MaxValue;
    }

    /// <summary>Whether <paramref name="size"/> more bytes leave the reserve free.</summary>
    public bool Fits(long size)
    {
        return FreeBytes is not { } free || free() - size >= ReserveBytes;
    }
}

/// <summary>What a sync of one feed did.</summary>
/// <param name="NewBatches">Batches added to the folder.</param>
/// <param name="Files">Files written.</param>
/// <param name="Waiting">Media left for the user to ask for (media policy).</param>
/// <param name="Problems">What was refused, and why.</param>
/// <param name="Stored">The files and batches now in the folder (absolute paths, and whether each is a hash sequence), to seed for mesh serving.</param>
public sealed record SyncResult(int NewBatches, int Files, int Waiting, IReadOnlyList<string> Problems, IReadOnlyList<(string Path, bool Sequence)> Stored)
{
    /// <summary>The hash sequences among <see cref="Stored"/> (absolute path and sequence hash), for the seeding window (SPEC §14).</summary>
    public IReadOnlyList<(string Path, HashValue Hash)> Sequences { get; init; } = [];

    /// <summary>Whether the folder changed.</summary>
    public bool Changed => NewBatches > 0 || Files > 0;

    /// <summary>Whether a portion ended before everything was here: ask again with the same heads.</summary>
    public bool More { get; init; }

    /// <summary>Whether the feed has large files to fetch, now that its batches and small files are here (<see cref="FeedSync.LargeAsync"/>).</summary>
    public bool LargeWait { get; init; }

    /// <summary>Whether something was left out because the friend's share of the disk is used up (SPEC §16).</summary>
    public bool Full { get; init; }

    /// <summary>The bytes this portion fetched.</summary>
    public long Bytes { get; init; }

    /// <summary>Set when a batch in this device's own chain came from elsewhere: its keys run on another machine (SPEC §3.7).</summary>
    public string? Duplicate { get; init; }
}

/// <summary>
/// The fetch pipeline for one friend's feed (SPEC §8.4, TODO 2.9): from announced heads, fetch the missing batches
/// backwards along <c>prev</c> to what's held, verify every signature, link and right (the same Core checks the loader
/// uses), merge, then fetch what the media policy wants — records and state documents always — verifying each file
/// against its batch before it's stored through the folder's writer. Local purges are never fetched again.
/// </summary>
/// <param name="options">The daemon's options.</param>
/// <param name="writer">The folder's writer.</param>
/// <param name="purged">Local purges, never fetched.</param>
/// <param name="logger">Logging.</param>
/// <param name="indexer">
/// The index, if running: a file it saw here that's now gone was removed by hand, and waits for the file watcher's
/// verdict (a purge) instead of being fetched again (SPEC §13).
/// </param>
/// <param name="quarantine">Where forks and conflicts are set aside, and the user warned (SPEC §7.1, §8.3, §8.4).</param>
/// <param name="transfers">Where each file download reports its progress (TODO 3.7).</param>
public sealed partial class FeedSync(
    DaemonOptions options, FeedWriter writer, PurgeList purged, ILogger<FeedSync> logger, FeedIndexer? indexer = null, SyncQuarantine? quarantine = null, Transfers? transfers = null) : IDisposable
{
    /// <summary>
    /// How long a file download may go without moving <see cref="StallBytes"/> before it's stopped: a provider that stopped
    /// sending, or trickles (THREAT_MODEL A7). A slow but moving download of a large file is never cut off; one that's
    /// stopped resumes from what it holds in the next round.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>What a download must move within <see cref="StallTimeout"/> to count as moving (1 MiB, about 8.5 KiB/s).</summary>
    public long StallBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// How much of a feed's small files one portion holds in memory before they're stored. A friend's feed may bring any
    /// number of them (THREAT_MODEL A7).
    /// </summary>
    public long PortionBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>The most batches of a friend's feed held in memory to follow a chain back to what's here, in bytes.</summary>
    public long ChainBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Files from this size on that were checked once aren't read again until they change.</summary>
    private const long RememberedFrom = 16 * 1024;

    /// <summary>How many feeds may hold a portion in memory at once; the others wait their turn.</summary>
    private const int PortionsAtOnce = 16;

    /// <summary>How many of one device's versions of a state document are looked at, newest first. All but the newest are superseded.</summary>
    private const int VersionsPerDevice = 8;

    /// <summary>The larger files found right, by path: their hash, size and time of change then.</summary>
    private readonly ConcurrentDictionary<string, (HashValue Hash, long Size, DateTime Changed)> _checked = new(StringComparer.Ordinal);

    /// <summary>Taken while a device list is compared with everyone else's and stored: two arriving at once could both name one device.</summary>
    private readonly SemaphoreSlim _lists = new(1, 1);

    private readonly SemaphoreSlim _portions = new(PortionsAtOnce, PortionsAtOnce);

    /// <summary>A copied record whose author has no device list here yet (SPEC §6.4).</summary>
    private const string AuthorUnknown = "no device list for the author (SPEC §6.4)";

    /// <summary>How far back a chain is walked for its newest <c>devices.json</c> (a bound against endless chains).</summary>
    private const int MaxBootstrapBatches = 100_000;

    /// <inheritdoc />
    public void Dispose()
    {
        _lists.Dispose();
        _portions.Dispose();
    }

    /// <summary>
    /// Syncs all of <paramref name="owner"/>'s <paramref name="feed"/> up to <paramref name="heads"/>: the small portions
    /// (<see cref="SmallAsync"/>), then the large files (<see cref="LargeAsync"/>).
    /// </summary>
    public async Task<SyncResult> SyncAsync(
        INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, DeviceList? knownDevices, IReadOnlyList<Head> heads, MediaPolicy policy, CancellationToken cancellationToken,
        IReadOnlyList<EndpointKey>? meshProviders = null, IReadOnlyList<EndpointKey>? bootstrapFrom = null)
    {
        SyncResult all = new(0, 0, 0, [], []);
        await foreach (SyncResult portion in SmallAsync(network, self, owner, feed, knownDevices, heads, policy, long.MaxValue, meshProviders, bootstrapFrom, cancellationToken).ConfigureAwait(false))
        {
            Add(portion);
        }

        if (all.LargeWait)
        {
            await foreach (SyncResult portion in LargeAsync(network, self, owner, feed, knownDevices, policy, long.MaxValue, meshProviders, cancellationToken).ConfigureAwait(false))
            {
                Add(portion);
            }
        }

        return all;

        void Add(SyncResult portion) => all = portion with
        {
            NewBatches = all.NewBatches + portion.NewBatches,
            Files = all.Files + portion.Files,
            Problems = [.. all.Problems.Union(portion.Problems)],
            Stored = [.. all.Stored, .. portion.Stored],
            Sequences = [.. all.Sequences, .. portion.Sequences],
            Bytes = all.Bytes + portion.Bytes,
        };
    }

    /// <summary>
    /// Brings <paramref name="owner"/>'s <paramref name="feed"/> up to <paramref name="heads"/>, without its large files: the
    /// missing batches, then the records, state documents and thumbnails, as many at a time as fit in memory
    /// (<see cref="PortionBytes"/>). Each result is stored already. The last one's <see cref="SyncResult.LargeWait"/> says
    /// whether <see cref="LargeAsync"/> has something to do.
    /// </summary>
    /// <param name="network">The network.</param>
    /// <param name="self">This identity (the folder's owner).</param>
    /// <param name="owner">The friend.</param>
    /// <param name="feed">Their feed.</param>
    /// <param name="knownDevices">
    /// Their device list as known from the friend flow, until their <c>devices.json</c> is held. Without either, <c>main</c>
    /// bootstraps it from the feed itself (a device paired after the friendship began, SPEC §3.5).
    /// </param>
    /// <param name="heads">The heads to reach.</param>
    /// <param name="policy">The media policy.</param>
    /// <param name="room">How many more bytes the feed may take here (SPEC §16 quota).</param>
    /// <param name="meshProviders">Mutual friends' or own devices that may serve this feed too (SPEC §11.3), tried after the owner's.</param>
    /// <param name="bootstrapFrom">
    /// Own devices, or the owner's own, to find an unknown owner's device list in <c>main</c> with. Nobody else: a
    /// third party could serve an older, validly signed list from before a revocation.
    /// </param>
    /// <param name="cancellationToken">Cancels the sync.</param>
    public async IAsyncEnumerable<SyncResult> SmallAsync(
        INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, DeviceList? knownDevices, IReadOnlyList<Head> heads, MediaPolicy policy, long room,
        IReadOnlyList<EndpointKey>? meshProviders, IReadOnlyList<EndpointKey>? bootstrapFrom, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        bool more = true;
        while (more)
        {
            SyncResult portion;
            await _portions.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                portion = await PortionAsync(network, self, owner, feed, knownDevices, heads, policy, false, room, meshProviders, bootstrapFrom, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _portions.Release();
            }

            // A portion that brought nothing new means the rest can't be had now: the next sync tries again.
            room -= portion.Bytes;
            int known = seen.Count;
            seen.UnionWith(portion.Stored.Select(f => f.Path));
            more = portion.More && seen.Count > known;
            yield return portion;
        }
    }

    /// <summary>
    /// Fetches the large files of <paramref name="owner"/>'s <paramref name="feed"/> as held here, those the media policy
    /// wants. Each result is stored already. It may take hours, and holds next to nothing in memory.
    /// </summary>
    public async IAsyncEnumerable<SyncResult> LargeAsync(
        INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, DeviceList? knownDevices, MediaPolicy policy, long room, IReadOnlyList<EndpointKey>? meshProviders,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        bool more = true;
        while (more)
        {
            SyncResult portion = await PortionAsync(network, self, owner, feed, knownDevices, [], policy, true, room, meshProviders, null, cancellationToken).ConfigureAwait(false);
            room -= portion.Bytes;
            more = portion.More;
            yield return portion;
        }
    }

    private async Task<SyncResult> PortionAsync(
        INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, DeviceList? knownDevices, IReadOnlyList<Head> heads, MediaPolicy policy, bool large, long room,
        IReadOnlyList<EndpointKey>? meshProviders, IReadOnlyList<EndpointKey>? bootstrapFrom, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(policy);
        FolderLayout layout = new(options.Folder, self);
        List<string> problems = [];
        DeviceList? devices = Newest(FeedLoader.TryLoadDevices(layout, owner, out DeviceList? held, out _) ? held : null, knownDevices);
        EndpointKey here = network.LocalEndpoint;
        if (devices is null && feed.Kind == FeedKind.Main && bootstrapFrom is { Count: > 0 })
        {
            devices = await BootstrapDevicesAsync(network, [.. bootstrapFrom.Where(e => e != here)], owner, feed.FeedId(owner), heads, cancellationToken).ConfigureAwait(false);
        }

        if (devices is null || devices.Identity != owner)
        {
            return new SyncResult(0, 0, 0, ["no device list for the owner"], []);
        }

        // An own feed comes from the other own devices; this device's own chain is never taken from anyone (SPEC §3.7).
        SigningKey? thisDevice = owner == self ? devices.FindByEndpoint(here)?.Signing : null;
        if (owner == self && thisDevice is null)
        {
            return new SyncResult(0, 0, 0, ["this device isn't in its own device list"], []);
        }

        // For an own feed, whoever just answered comes first (an own storage device, a friend after a recovery): the other
        // own devices may well be off, and waiting for each of them would hold up every file.
        IEnumerable<EndpointKey> owners = devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint);
        IReadOnlyList<EndpointKey> providers = [.. (owner == self ? (meshProviders ?? []).Concat(owners) : owners.Concat(meshProviders ?? [])).Where(e => e != here).Distinct()];
        Key32 feedId = feed.FeedId(owner);
        string directory = layout.FeedDirectory(owner, feed);

        // 1. Chains: what's held, then the missing batches of every head, fetched backwards and verified forwards.
        Dictionary<SigningKey, ChainState> chains = [];
        FeedMerge merge = new(owner, feed);
        HashSet<string> addedHere = new(StringComparer.Ordinal);
        foreach ((SigningKey signer, List<HeldBatch> batches) in FeedChains.ReadHeld(directory))
        {
            if (signer == thisDevice)
            {
                // What this device added, its snapshots included (a pruned chain keeps it only there).
                addedHere.UnionWith(batches.SelectMany(b => b.Batch.Ops.OfType<AddOp>()).Select(op => op.Path));
                addedHere.UnionWith(batches.SelectMany(b => b.Manifest?.Files ?? []).Where(f => f.Origin is { Feed: null } o && o.Signer == signer).Select(f => f.Path));
            }

            ChainState chain = new(feedId, owner, signer);
            foreach (HeldBatch batch in batches)
            {
                if (chain.Offer(batch.Batch).Outcome == ChainOutcome.Appended)
                {
                    merge.Add(batch.Batch, batch.Manifest);
                }
            }

            chains[signer] = chain;
        }

        // Duplicate-device detection (SPEC §3.7): a head of this device's own chain that it didn't write, ahead of what it
        // holds or different at the same batch, means its keys run on another machine. Nothing is stored then.
        if (thisDevice is SigningKey mine && OwnChainConflict(heads, chains.GetValueOrDefault(mine), mine, owner, feedId) is string duplicate)
        {
            return new SyncResult(0, 0, 0, [duplicate], []) { Duplicate = duplicate };
        }

        List<ReceivedChain> received = [];
        long roomBefore = room;
        bool full = false;
        long disk = owner == self ? long.MaxValue : policy.DiskRoom();
        long chainRoom = Math.Min(ChainBytes, Math.Min(room, disk));
        foreach (Head head in heads.Where(h => h.Signer != thisDevice))
        {
            string? refused = CheckHead(head, feedId, owner, devices);
            if (refused is not null)
            {
                problems.Add(refused);
                continue;
            }

            ChainState chain = chains.TryGetValue(head.Signer, out ChainState? known) ? known : chains[head.Signer] = new ChainState(feedId, owner, head.Signer);
            if (head.Seq <= chain.Tip)
            {
                // A signed head of another batch at a seq held: the device wrote two histories (SPEC §8.4 step 2).
                if (chain.At(head.Seq) is Batch ours && ours.Hash != head.BatchHash)
                {
                    problems.Add($"a head of {head.Signer} at {head.Seq} forks the held chain");
                    Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.Fork, owner, feed, head.Signer, $"batch {head.Seq} of this device exists twice: this device wrote two histories (its keys may run on two machines)"),
                        [($"held-batch-{head.Seq}.json", ours.StoredBytes, null), ($"other-head-{head.Seq}.json", head.StoredBytes, null)]);
                }

                continue;
            }

            (List<Batch>? fresh, Batch? fork, List<SnapshotManifest> manifests, long taken) =
                await FetchChainAsync(network, providers, head, chain, feed, devices, problems, chainRoom, cancellationToken).ConfigureAwait(false);
            chainRoom -= taken;
            room -= taken;
            disk -= taken;
            full |= taken > 0 && room <= 0;
            if (fork is not null && fork.Feed == feedId && fork.Owner == owner && chain.At(chain.Tip) is Batch tip)
            {
                Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.Fork, owner, feed, head.Signer, $"batch {fork.Seq} of this device follows another history than the one held: this device wrote two histories (its keys may run on two machines)"),
                    [($"held-batch-{tip.Seq}.json", tip.StoredBytes, null), ($"other-batch-{fork.Seq}.json", fork.StoredBytes, null), ($"other-head-{head.Seq}.json", head.StoredBytes, null)]);
            }

            if (fresh is null)
            {
                continue;
            }

            foreach (Batch batch in fresh)
            {
                merge.Add(batch, manifests.FirstOrDefault(m => m.Reference == batch.Snapshot));
            }

            received.Add(new ReceivedChain(fresh, head, manifests));
        }

        // 2. Files: everything the merged feed carries that isn't here yet, by policy, minus local purges.
        // Records copied from a commenter's outbox carry that outbox as origin (SPEC §6.4): they're fetched here and verified
        // against the commenter's authors/ device list when the feed is loaded.
        FeedMergeResult merged = merge.Build(o => o.Feed is not null || devices.IsChainSeqValid(o.Signer, feedId, o.Seq));
        List<FileWrite> small = [];
        Dictionary<IdentityKey, DeviceList> authors = FeedLoader.KnownAuthors(layout, owner);
        List<StagedFile> staged = [];
        List<AddOp> placedOps = [];
        int waiting = 0;
        long smallBytes = 0;
        bool more = false;
        bool largeWait = false;
        bool diskFull = false;
        HashSet<string> wasHere = indexer is null ? [] : [.. (await indexer.FilesAsync(owner, feed, cancellationToken).ConfigureAwait(false) ?? []).Select(f => f.Path)];

        IReadOnlyList<DeviceList> heldLists = merged.StateCandidates.Keys.Any(k => k == "devices.json" || k.StartsWith("authors/", StringComparison.Ordinal))
            ? FeedLoader.HeldLists(layout)
            : [];

        // State documents: the current version, if it isn't the one held. Before everything else: who may read the feed, and
        // which devices are revoked, mustn't wait behind any number of files. devices.json goes first of all, so a primary
        // change in this round already decides whose shared state counts, and then the authors' lists that copied records
        // are verified with (SPEC §6.4).
        foreach ((string path, IReadOnlyList<MergedFile> versions) in merged.StateCandidates.Where(_ => !large).OrderBy(c => c.Key == "devices.json" ? 0 : 1).ThenBy(c => c.Key, StringComparer.Ordinal))
        {
            if (smallBytes >= PortionBytes)
            {
                more = true;
                break;
            }

            if (room <= 0 || disk <= 0)
            {
                full |= room <= 0;
                diskFull |= disk <= 0;
                break;
            }

            long? removedUpTo = merged.StateRemovedUpTo.TryGetValue(path, out long r) ? r : null;
            (FileWrite? newer, string? invalid, IReadOnlyList<StateVersion<byte[]>> forked, IReadOnlyList<(byte[] Bytes, string Reason)> clashes, IReadOnlyList<byte[]> diverged) =
                await FetchNewestStateAsync(network, providers, layout, owner, feed, path, versions, removedUpTo, devices, heldLists, cancellationToken).ConfigureAwait(false);
            if (diverged.Count > 0)
            {
                Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.DevicesDiverged, owner, feed, null,
                    "Two versions of your device list disagree. On a device that can add devices, confirm with your passphrase to merge them (MergeDevices)."),
                    [.. diverged.Select(d => ($"devices-{Hashing.Blake3(d).ToHex()[..16]}.json", (ReadOnlyMemory<byte>?)d, (string?)null))]);
            }

            foreach ((byte[] bytes, string reason) in clashes)
            {
                problems.Add($"{path}: {reason}");
                Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.KeyClash, owner, feed, null, $"{path}: {reason}"), [($"{path}-{Hashing.Blake3(bytes).ToHex()[..16]}", bytes, null)]);
            }

            foreach (IGrouping<(long Seq, SigningKey? Signer), StateVersion<byte[]>> fork in forked.GroupBy(f => (f.Seq, f.Signer)))
            {
                Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.StateFork, owner, feed, fork.Key.Signer, $"{path}: two versions with seq {fork.Key.Seq}, both signed by this device (its keys may run on two machines)"),
                    [.. fork.Select(f => ($"{path}-{f.File.Version.Hash.ToHex()[..16]}", (ReadOnlyMemory<byte>?)f.Document, (string?)null))]);
            }

            if (newer is not null)
            {
                small.Add(newer);
                smallBytes += newer.Content.Length;
                room -= newer.Content.Length;
                disk -= newer.Content.Length;
                if (path == "devices.json" && DeviceList.TryParse(newer.Content.Span, out DeviceList? updated, out _))
                {
                    devices = updated;
                }
                else if (path.StartsWith("authors/", StringComparison.Ordinal) && DeviceList.TryParse(newer.Content.Span, out DeviceList? author, out _)
                    && (!authors.TryGetValue(author.Identity, out DeviceList? known) || DeviceListRules.Replaces(known, author)))
                {
                    authors[author.Identity] = author;
                }
            }

            if (invalid is not null)
            {
                problems.Add($"{path}: {invalid}");
            }
        }

        foreach (MergedFile file in merged.Files.Values.Where(f => !large || IsLarge(f.Version)).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            string path = layout.FileInFeed(owner, feed, file.Path);
            if (purged.IsPurged(owner, feed, file.Path) || (wasHere.Contains(file.Path) && !File.Exists(path))
                || await HasAsync(path, file.Version, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // A file this device's own chain added (its own records, and comments it copied in) that's no longer here was
            // removed here, by hand: the watcher turns that into a removal. Another device's or a friend's copy never
            // brings it back.
            if (addedHere.Contains(file.Path))
            {
                continue;
            }

            if (File.Exists(path))
            {
                // Something else sits there (a hand change the watcher hasn't handled yet): never overwritten here.
                continue;
            }

            AddOp op = file.Version;
            if (TooLarge(op) is string tooLarge)
            {
                // Said before anything is fetched: what isn't media has its own limits (SPEC §6.8, §16).
                problems.Add($"{op.Path}: {tooLarge}");
                continue;
            }

            // Whether there's room for an encrypted copy is asked last: asking takes it.
            bool asks = op.Kind == "cipher";
            if (!asks && !Wanted(policy, owner, op))
            {
                waiting++;
                continue;
            }

            if (op.Size > room)
            {
                waiting++;
                full = true;
                continue;
            }

            if (!large && IsLarge(op))
            {
                largeWait = true;
                continue;
            }

            if (large ? staged.Count > 0 : smallBytes >= PortionBytes)
            {
                more = true;
                break;
            }

            if (asks && !Wanted(policy, owner, op))
            {
                waiting++;
                continue;
            }

            if (!large && op.Size > disk)
            {
                waiting++;
                diskFull = true;
                continue;
            }

            try
            {
                if (op.PartSize is not null)
                {
                    if (Refused(op, layout, owner, feed) is string refused)
                    {
                        problems.Add($"{op.Path}: {refused}");
                        continue;
                    }

                    // A reassembled hash sequence must be the file its record describes (SPEC §6.8, §8.4 step 5: `file_hash` before writing).
                    StagedFile fetched = await FetchSequenceAsync(network, providers, owner, feed, op, cancellationToken).ConfigureAwait(false);
                    if (CheckAttachment(fetched, layout, owner, feed) is string wrong)
                    {
                        PatientFile.Delete(fetched.Source);
                        problems.Add($"{op.Path}: {wrong}");
                        continue;
                    }

                    staged.Add(fetched);
                }
                else if (large)
                {
                    // Raw media goes straight to its new file: the sidecar verifies it as it streams (V7). It makes no
                    // directories in the folder, so the file's is made here.
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using Transfer? transfer = transfers?.Start(owner, feed, op.Path, op.Size);
                    await TrackedFetchAsync(network, new FetchRequest(op.Hash, BlobKind.Raw, providers, path, op.Size), transfer, cancellationToken).ConfigureAwait(false);
                    transfer?.Complete();
                    if (owner != self)
                    {
                        DownloadMark.Set(path);
                    }

                    placedOps.Add(op);
                }
                else
                {
                    byte[] bytes = await network.FetchBytesAsync(op.Hash, providers, (int)Math.Max(op.Size, 1), cancellationToken).ConfigureAwait(false);
                    string? invalid = bytes.Length != op.Size || Hashing.Blake3(bytes) != op.Hash
                        ? "the bytes don't match the batch"
                        : CheckContent(op, file.Origins, bytes, owner, feed, devices, authors, merged);
                    if (invalid is not null)
                    {
                        problems.Add($"{op.Path}: {invalid}");
                        continue;
                    }

                    small.Add(new FileWrite(op.Path, op.Kind, bytes));
                    smallBytes += bytes.Length;
                }

                room -= op.Size;
                disk -= op.Size;
            }
            catch (NetworkException e)
            {
                problems.Add($"{op.Path}: {e.Message}");
            }
        }

        if (diskFull)
        {
            problems.Add("the disk is almost full: what friends write waits until there's room");
        }

        // 3. The owner's removals leave the folder too (SPEC §13 author deletion).
        List<string> removals = [.. merged.Tombstones.Where(p => !large && File.Exists(layout.FileInFeed(owner, feed, p)))];

        // Content that can't be kept (SPEC §8.3, §4.1): neither version stays; a copy held here goes to the quarantine.
        foreach (MergeConflict conflict in merged.Conflicts.Where(_ => !large))
        {
            List<string> heldHere = [.. conflict.Paths.Where(p => File.Exists(layout.FileInFeed(owner, feed, p)))];
            string versions = string.Join(", ", conflict.Versions.Select(v => $"{v.Path} {v.Version.Hash}"));
            SigningKey? device = conflict.Versions.SelectMany(v => v.Origins).Select(o => o.Signer).Distinct().Count() == 1 ? conflict.Versions[0].Origin.Signer : null;
            Quarantine(owner != self, new SyncAlarm(SyncAlarmKind.Conflict, owner, feed, device, $"{conflict.Reason}: {versions}"),
                [.. heldHere.Select(p => (p, (ReadOnlyMemory<byte>?)null, (string?)layout.FileInFeed(owner, feed, p)))]);
            removals.AddRange(heldHere.Where(p => !removals.Contains(p)));
            problems.Add($"{string.Join(", ", conflict.Paths)}: {conflict.Reason}");
        }

        if (received.Count > 0 || small.Count > 0 || staged.Count > 0 || removals.Count > 0)
        {
            // Feeds of several friends sync at once: that no device is in two people's lists (SPEC §3.2) is decided once
            // more where the lists are stored, one sync at a time.
            List<DeviceList> lists = [.. small.Where(f => f.Path == "devices.json" || f.Path.StartsWith("authors/", StringComparison.Ordinal))
                .Select(f => DeviceList.TryParse(f.Content.Span, out DeviceList? list, out _) ? list : null).OfType<DeviceList>()];
            if (lists.Count > 0)
            {
                await _lists.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (lists.Count > 0 && FeedLoader.HeldLists(layout) is { } others && lists.Select(l => DeviceListRules.KeyClash(l, others)).FirstOrDefault(c => c is not null) is string clash)
                {
                    staged.ForEach(f => PatientFile.Delete(f.Source));
                    LogProblem(logger, owner, feed.Name, clash);
                    return new SyncResult(0, 0, waiting, [.. problems, clash], []);
                }

                await writer.StoreReceivedAsync(self, owner, feed, small, staged, received, removals, cancellationToken, thisDevice).ConfigureAwait(false);
            }
            finally
            {
                if (lists.Count > 0)
                {
                    _lists.Release();
                }
            }
        }

        if (owner == self)
        {
            // Whoever follows own feeds hears of files with the batch that names them; of the others, here.
            HashSet<string> told = [.. received.SelectMany(c => c.Batches).SelectMany(b => b.Ops.OfType<AddOp>()).Select(op => op.Path)];
            await writer.ArrivedAsync(owner, feed, thisDevice, [
                .. small.Where(f => !told.Contains(f.Path)).Select(f => new PublishedFile(f.Path, layout.FileInFeed(owner, feed, f.Path), Hashing.Blake3(f.Content.Span), false)),
                .. staged.Select(f => new PublishedFile(f.Path, layout.FileInFeed(owner, feed, f.Path), f.Hashes.Hash, true)),
                .. placedOps.Select(op => new PublishedFile(op.Path, layout.FileInFeed(owner, feed, op.Path), op.Hash, false)),
            ], cancellationToken).ConfigureAwait(false);
        }

        foreach (string problem in problems)
        {
            LogProblem(logger, owner, feed.Name, problem);
        }

        List<(string, bool)> stored = [
            .. small.Select(f => (layout.FileInFeed(owner, feed, f.Path), false)),
            .. staged.Select(f => (layout.FileInFeed(owner, feed, f.Path), true)),
            .. placedOps.Select(op => (layout.FileInFeed(owner, feed, op.Path), false)),
            .. received.SelectMany(c => c.Batches.Select(b => (Path.Combine(layout.ManifestDirectory(owner, feed, c.Head.Signer), "batches", $"{b.Seq.ToString(CultureInfo.InvariantCulture)}.json"), false))),
            .. received.SelectMany(c => c.Batches.Where(b => b.Snapshot is not null)
                .Select(b => (Path.Combine(layout.ManifestDirectory(owner, feed, c.Head.Signer), "snapshots", $"{b.Seq.ToString(CultureInfo.InvariantCulture)}.json"), false))),
        ];
        return new SyncResult(received.Sum(c => c.Batches.Count), small.Count + staged.Count + placedOps.Count + removals.Count, waiting, problems, stored)
        {
            Sequences = [.. staged.Select(f => (layout.FileInFeed(owner, feed, f.Path), f.Hashes.Hash))],
            More = more,
            LargeWait = largeWait,
            Full = full,
            Bytes = roomBefore - room,
        };
    }

    /// <summary>Whether a file is fetched to disk rather than to memory.</summary>
    private static bool IsLarge(AddOp op) => op.PartSize is not null || op.Kind is "media" || op.Size > Limits.MessageBytes;

    /// <summary>Why a file is larger than its kind may be, or <see langword="null"/>.</summary>
    private static string? TooLarge(AddOp op) => op.Kind switch
    {
        "post" or "comment" or "reaction" or "edit" or "delete" or "chat" or "profile" when op.Size > Limits.RecordFileBytes => "a record is at most 256 KiB (SPEC §16)",
        "event" when op.Size > Limits.MessageBytes => "an event is at most 1 MiB",
        "thumb" when op.Size > Limits.ThumbBytes => "a thumbnail is at most 256 KiB (SPEC §6.8)",
        _ when op.PartSize is null && op.Size > Limits.RawBlobMaxBytes => "a file over 256 MiB travels in parts (SPEC §6.8)",
        _ => null,
    };

    /// <summary>
    /// Whether a file is fetched on its own. What BitBook is made of always is; media by the media policy, and so is whatever
    /// else is no record: kinds this version doesn't know are kept (SPEC §17.1), but nobody's disk is filled with them. A
    /// mirror's index is what makes its encrypted copies readable, so it comes even when there's no room for more of those.
    /// </summary>
    private static bool Wanted(MediaPolicy policy, IdentityKey owner, AddOp op) => op.Kind switch
    {
        "post" or "comment" or "reaction" or "edit" or "delete" or "chat" or "profile" or "event" or "thumb" or "state" => true,
        "cipher" => op.Path.StartsWith("index/", StringComparison.Ordinal) || policy.TakesCopy is not { } takes || takes(op.Size),
        "media" => policy.Downloads(owner, op.Size),
        _ => op.Size <= Limits.RecordFileBytes || policy.Downloads(owner, op.Size),
    };

    /// <summary>
    /// The owner's device list, found in their <c>main</c> feed when nothing is known yet: each head's chain is walked
    /// back to its newest <c>devices.json</c> (in a batch or a snapshot), which is trusted only for its identity signature
    /// (SPEC §3.2), whoever served it. The chains are then fetched and verified as usual against the newest list found.
    /// </summary>
    internal static async Task<DeviceList?> BootstrapDevicesAsync(
        INetworkTransport network, IReadOnlyList<EndpointKey> providers, IdentityKey owner, Key32 feedId, IReadOnlyList<Head> heads, CancellationToken cancellationToken)
    {
        DeviceList? best = null;
        foreach (Head head in heads.Where(h => h.Owner == owner && h.Feed == feedId))
        {
            HashValue? next = head.BatchHash;
            for (int walked = 0; next is HashValue hash && walked < MaxBootstrapBatches; walked++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    byte[] bytes = await network.FetchBytesAsync(hash, providers, Limits.BatchBytes, cancellationToken).ConfigureAwait(false);
                    if (Hashing.Blake3(bytes) != hash || !Batch.TryParse(bytes, out Batch? batch, out _) || batch.Signer != head.Signer)
                    {
                        break;
                    }

                    AddOp? found = batch.Ops.OfType<AddOp>().LastOrDefault(op => op.Path == "devices.json");
                    if (found is null && batch.Snapshot is SnapshotRef snapshot && snapshot.Size <= TransportLimits.FetchBytesMax)
                    {
                        // A snapshot lists the list current when it was made; what's before it may be pruned (SPEC §8.1).
                        byte[] manifestBytes = await network.FetchBytesAsync(snapshot.Manifest, providers, (int)Math.Max(snapshot.Size, 1), cancellationToken).ConfigureAwait(false);
                        found = Hashing.Blake3(manifestBytes) == snapshot.Manifest && SnapshotManifest.TryParse(manifestBytes, out SnapshotManifest? manifest, out _)
                            ? manifest.Files.FirstOrDefault(f => f.Path == "devices.json")
                            : null;
                    }

                    if (found is not null)
                    {
                        byte[] list = await network.FetchBytesAsync(found.Hash, providers, Limits.MessageBytes, cancellationToken).ConfigureAwait(false);
                        if (Hashing.Blake3(list) == found.Hash && DeviceList.TryParse(list, out DeviceList? parsed, out _) && parsed.Identity == owner)
                        {
                            best = Newest(best, parsed);
                        }

                        break;
                    }

                    next = batch.Prev;
                }
                catch (NetworkException)
                {
                    break;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// A head of this device's own chain (its signature was verified when it was read, so it was made with this device's
    /// key) that's ahead of the held tip, or names another batch at a held <c>seq</c>: why, or <see langword="null"/>.
    /// </summary>
    private static string? OwnChainConflict(IReadOnlyList<Head> heads, ChainState? held, SigningKey mine, IdentityKey owner, Key32 feedId)
    {
        long tip = held?.Tip ?? 0;
        foreach (Head head in heads.Where(h => h.Signer == mine && h.Owner == owner && h.Feed == feedId))
        {
            if (head.Seq > tip)
            {
                return $"batch {head.Seq} of this device's own chain was written elsewhere (this device's last is {tip})";
            }

            if (held?.At(head.Seq) is Batch ours && ours.Hash != head.BatchHash)
            {
                return $"batch {head.Seq} of this device's own chain differs from the one it wrote";
            }
        }

        return null;
    }

    /// <summary>The head's binding (SPEC §8.4 step 1): this feed, this owner, a device of the owner.</summary>
    private static string? CheckHead(Head head, Key32 feedId, IdentityKey owner, DeviceList devices)
    {
        if (head.Feed != feedId || head.Owner != owner)
        {
            return "a head of another feed";
        }

        if (devices.FindBySigning(head.Signer) is null)
        {
            return "a head signed by a device the owner doesn't list";
        }

        // A revoked device's heads are valid only up to its last_seq for this feed (SPEC §3.2).
        return devices.IsChainSeqValid(head.Signer, feedId, head.Seq) ? null : "a head of a revoked device beyond what stays valid";
    }

    /// <summary>
    /// Fetches the batches between the held tip and <paramref name="head"/>, newest first along <c>prev</c>, and checks
    /// them oldest first: chained, signed by the head's device, for this feed, and allowed by the owner's devices. The
    /// chain may start at a snapshot batch instead (SPEC §8.4 step 2): when none of it is held (the snapshot carries the
    /// whole feed), or when the batch before the snapshot can't be fetched (the author pruned it). Every snapshot batch
    /// fetched comes with its manifest, checked with it. All of it is held in memory until the chain is known to fit, so it
    /// takes at most <paramref name="room"/> bytes; <c>Taken</c> says how many it took.
    /// </summary>
    private async Task<(List<Batch>? Fresh, Batch? Fork, List<SnapshotManifest> Manifests, long Taken)> FetchChainAsync(
        INetworkTransport network, IReadOnlyList<EndpointKey> providers, Head head, ChainState chain, FeedName feed, DeviceList devices, List<string> problems, long room,
        CancellationToken cancellationToken)
    {
        long taken = 0;
        List<Batch> fetched = [];
        HashValue next = head.BatchHash;
        long expected = head.Seq;
        HashValue? tipHash = chain.Tip == 0 ? null : chain.At(chain.Tip)?.Hash;
        while (expected > chain.Tip)
        {
            if (taken >= room)
            {
                problems.Add($"{head.Signer} is {head.Seq - chain.Tip} batches ahead: more than can be taken at once");
                return (null, null, [], taken);
            }

            Batch? batch;
            try
            {
                byte[] bytes = await network.FetchBytesAsync(next, providers, Limits.BatchBytes, cancellationToken).ConfigureAwait(false);
                taken += bytes.Length;
                batch = Hashing.Blake3(bytes) == next && Batch.TryParse(bytes, out Batch? parsed, out _) ? parsed : null;
            }
            catch (NetworkException e)
            {
                if (fetched.Count > 0 && fetched[^1].Snapshot is not null)
                {
                    // The author pruned what's before their snapshot: it starts the chain here.
                    break;
                }

                problems.Add($"batch {expected} of {head.Signer}: {e.Message}");
                return (null, null, [], taken);
            }

            if (batch is null || batch.Seq != expected || batch.Signer != head.Signer)
            {
                problems.Add($"batch {expected} of {head.Signer} doesn't fit its chain");
                return (null, null, [], taken);
            }

            fetched.Add(batch);
            if (batch.Seq == chain.Tip + 1)
            {
                if (batch.Prev != tipHash)
                {
                    // A different history at a seq already held: a fork (SPEC §8.4 step 2).
                    problems.Add($"batch {batch.Seq} of {head.Signer} forks the held chain");
                    return (null, batch, [], taken);
                }

                break;
            }

            if (batch.Snapshot is not null && chain.Tip == 0)
            {
                break;
            }

            if (batch.Prev is not HashValue prev)
            {
                problems.Add($"batch {batch.Seq} of {head.Signer} has no predecessor");
                return (null, null, [], taken);
            }

            next = prev;
            expected--;
        }

        fetched.Reverse();
        List<SnapshotManifest> manifests = [];
        foreach (Batch batch in fetched)
        {
            SnapshotManifest? manifest = null;
            if (batch.Snapshot is SnapshotRef snapshot)
            {
                manifest = snapshot.Size > room - taken ? null : await FetchManifestAsync(network, providers, snapshot, cancellationToken).ConfigureAwait(false);
                taken += manifest is null ? 0 : snapshot.Size;
                if (manifest is null)
                {
                    problems.Add($"batch {batch.Seq} of {head.Signer}: its snapshot manifest can't be fetched, or doesn't match");
                    return (null, null, [], taken);
                }

                manifests.Add(manifest);
            }

            string? denied = BatchRules.Check(batch, feed, devices, manifest);
            ChainResult result = denied is null ? chain.Offer(batch) : new ChainResult(ChainOutcome.WrongChain, denied);
            if (result.Outcome != ChainOutcome.Appended)
            {
                problems.Add($"batch {batch.Seq} of {head.Signer}: {result.Reason ?? result.Outcome.ToString()}");
                return (null, null, [], taken);
            }
        }

        return (fetched, null, manifests, taken);
    }

    /// <summary>
    /// A snapshot's manifest (SPEC §8.1), matched to its batch's reference: in memory when it's small, through a temporary
    /// file in <c>.local/tmp/</c> otherwise (up to 256 MiB). <see langword="null"/> if it can't be fetched or doesn't match.
    /// </summary>
    private async Task<SnapshotManifest?> FetchManifestAsync(INetworkTransport network, IReadOnlyList<EndpointKey> providers, SnapshotRef snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Size is < 1 or > Limits.SnapshotManifestBytes)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            if (snapshot.Size <= TransportLimits.FetchBytesMax)
            {
                bytes = await network.FetchBytesAsync(snapshot.Manifest, providers, (int)snapshot.Size, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                string temporary = writer.NewTemporaryPath();
                try
                {
                    await TrackedFetchAsync(network, new FetchRequest(snapshot.Manifest, BlobKind.Raw, providers, temporary, snapshot.Size), null, cancellationToken).ConfigureAwait(false);
                    bytes = await File.ReadAllBytesAsync(temporary, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    PatientFile.Delete(temporary);
                }
            }
        }
        catch (NetworkException)
        {
            return null;
        }

        return Hashing.Blake3(bytes) == snapshot.Manifest && SnapshotManifest.TryParse(bytes, out SnapshotManifest? manifest, out _) && manifest.Reference == snapshot ? manifest : null;
    }

    private async Task<StagedFile> FetchSequenceAsync(INetworkTransport network, IReadOnlyList<EndpointKey> providers, IdentityKey owner, FeedName feed, AddOp op, CancellationToken cancellationToken)
    {
        using Transfer? transfer = transfers?.Start(owner, feed, op.Path, op.Size);
        FetchResult fetched = await TrackedFetchAsync(network, new FetchRequest(op.Hash, BlobKind.HashSeq, providers, Guid.NewGuid().ToString("N"), op.Size, Split: true), transfer, cancellationToken)
            .ConfigureAwait(false);

        // Reassembled in staging: checked again in full before it's moved into the folder (SPEC §6.8).
        BlobHashes hashes = await BlobHasher.HashFileAsync(fetched.Path, cancellationToken).ConfigureAwait(false);
        if (hashes.Hash != op.Hash || hashes.Size != op.Size)
        {
            PatientFile.Delete(fetched.Path);
            const string Mismatch = "the reassembled file doesn't match its hash sequence";
            transfer?.Fail(Mismatch);
            throw new NetworkException(NetworkErrorKind.Internal, Mismatch);
        }

        transfer?.Complete();
        return new StagedFile(op.Path, op.Kind, fetched.Path, hashes);
    }

    /// <summary>
    /// A blob fetch that reports to <paramref name="transfer"/>, stopped after <see cref="StallTimeout"/> without progress.
    /// The transfer fails with the reason if the fetch does.
    /// </summary>
    private async Task<FetchResult> TrackedFetchAsync(INetworkTransport network, FetchRequest request, Transfer? transfer, CancellationToken cancellationToken)
    {
        using CancellationTokenSource stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stalled.CancelAfter(StallTimeout);
        try
        {
            return await network.FetchAsync(request, new StallWatch(stalled, StallTimeout, StallBytes, transfer), stalled.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            string reason = $"no progress for {StallTimeout.TotalSeconds:0} s (less than {StallBytes / 1024} KiB)";
            transfer?.Fail(reason);
            throw new NetworkException(NetworkErrorKind.Timeout, reason);
        }
        catch (NetworkException e)
        {
            transfer?.Fail(e.Message);
            throw;
        }
    }

    /// <summary>
    /// The current version of a state document, as every node resolves it from the versions the merge knows (SPEC §7.1,
    /// §3.2, §3.2.1, §8.3): verified, removals applied, shared state only from the primary (or the latest former one),
    /// and a <c>devices.json</c> or <c>authors/</c> list only if it validly succeeds the one held. Returned if it isn't the
    /// one held.
    /// </summary>
    private static async Task<StateOutcome> FetchNewestStateAsync(
        INetworkTransport network, IReadOnlyList<EndpointKey> providers, FolderLayout layout, IdentityKey owner, FeedName feed, string path, IReadOnlyList<MergedFile> versions,
        long? removedUpTo, DeviceList devices, IReadOnlyList<DeviceList> heldLists, CancellationToken cancellationToken)
    {
        string full = layout.FileInFeed(owner, feed, path);
        byte[]? current = File.Exists(full) ? await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false) : null;
        HashValue? currentHash = current is null ? null : Hashing.Blake3(current);
        List<StateVersion<byte[]>> candidates = [];
        string? invalid = null;
        foreach (MergedFile version in Recent(versions))
        {
            byte[] bytes;
            if (currentHash == version.Version.Hash)
            {
                bytes = current!;
            }
            else
            {
                try
                {
                    bytes = await network.FetchBytesAsync(version.Version.Hash, providers, Limits.MessageBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (NetworkException e)
                {
                    invalid = e.Message;
                    continue;
                }
            }

            string? refused = bytes.Length != version.Version.Size || Hashing.Blake3(bytes) != version.Version.Hash ? "the bytes don't match the batch" : CheckContent(version.Version, version.Origins, bytes, owner, feed, devices, null);
            StateVersion<byte[]>? parsed = refused is null ? ReadStateVersion(path, bytes, version) : null;
            if (parsed is null)
            {
                invalid ??= refused ?? "not a readable state document";
                continue;
            }

            candidates.Add(parsed);
        }

        // The held version always takes part, even when no merged batch carries it yet (its own device writes the file just
        // before the batch): otherwise a sync in between would put an older version back.
        if (current is not null && candidates.All(c => c.File.Version.Hash != currentHash)
            && ReadStateVersion(path, current, new MergedFile(new AddOp(path, currentHash!.Value, current.Length, versions[0].Version.Kind), [])) is { } held)
        {
            candidates.Add(held);
        }

        ResolutionRule rule = StateResolver.RuleFor(feed, path);
        List<(byte[] Bytes, string Reason)> clashes = [];
        if (rule == ResolutionRule.IdentitySigned)
        {
            // A device may be in one identity's list only (SPEC §3.2 key uniqueness): a list that names another's is refused.
            foreach (StateVersion<byte[]> candidate in candidates.ToList())
            {
                if (!ReferenceEquals(candidate.Document, current) && DeviceList.TryParse(candidate.Document, out DeviceList? list, out _)
                    && DeviceListRules.KeyClash(list, heldLists) is string clash)
                {
                    candidates.Remove(candidate);
                    clashes.Add((candidate.Document, clash));
                }
            }
        }

        if (rule == ResolutionRule.IdentitySigned && current is not null && DeviceList.TryParse(current, out DeviceList? heldList, out _))
        {
            // Entries are never dropped or un-revoked (SPEC §3.2): each newer version must succeed the one before it,
            // walking up from the held list (so a version that skips one is checked against the last one taken).
            // Versions at the held seq stay: the tie-break picks among them, and a losing one may hold what must be merged.
            List<StateVersion<byte[]>> kept = [.. candidates.Where(c => ReferenceEquals(c.Document, current) || c.Seq == heldList.Seq)];
            DeviceList tip = heldList;
            foreach (IGrouping<long, StateVersion<byte[]>> level in candidates.Where(c => c.Seq > heldList.Seq).GroupBy(c => c.Seq).OrderBy(g => g.Key))
            {
                List<(StateVersion<byte[]> Version, DeviceList List)> valid = [.. level
                    .Select(c => (Version: c, List: DeviceList.TryParse(c.Document, out DeviceList? next, out _) ? next : null))
                    .Where(v => v.List is not null && DeviceListRules.IsValidSuccessor(tip, v.List, out _))
                    .Select(v => (v.Version, v.List!))];
                if (valid.Count > 0)
                {
                    kept.AddRange(valid.Select(v => v.Version));
                    tip = valid.Select(v => v.List).Aggregate(DeviceListRules.Winner);
                }
            }

            candidates = kept;
        }

        StateResolution<byte[]> resolved = StateResolver.Resolve(candidates, removedUpTo, rule, devices);
        if (resolved.Forked.Count > 0)
        {
            invalid = $"a fork: {resolved.Forked.Count} versions with the same seq and signer (SPEC §7.1)";
        }

        // With a version held, an unreachable other one is most likely an older version nobody keeps any more (replaced
        // state documents leave the blob stores): not a problem, and a newer one is tried again at the next sync.
        // Own device list versions at the winner's seq that hold something it lacks: they must be merged (SPEC §3.2 convergence).
        List<byte[]> diverged = [];
        if (path == "devices.json" && owner == layout.Owner && resolved.Current is { } winner && DeviceList.TryParse(winner.Document, out DeviceList? winning, out _))
        {
            foreach (StateVersion<byte[]> rival in candidates.Where(c => c.Seq == winner.Seq && c.PayloadHash != winner.PayloadHash))
            {
                if (DeviceList.TryParse(rival.Document, out DeviceList? other, out _) && DeviceListRules.Diverges(winning, other))
                {
                    diverged.Add(rival.Document);
                }
            }
        }

        if (resolved.Current is not { } best || best.File.Version.Hash == currentHash)
        {
            return new StateOutcome(null, current is null || resolved.Forked.Count > 0 ? invalid : null, resolved.Forked, clashes, diverged);
        }

        return new StateOutcome(new FileWrite(path, best.File.Version.Kind, best.Document), resolved.Forked.Count > 0 ? invalid : null, resolved.Forked, clashes, diverged);
    }

    /// <summary>
    /// Each device's newest versions of a state document. Its chain may carry any number of older ones, which its own newer
    /// ones replaced and nobody keeps (THREAT_MODEL A7).
    /// </summary>
    private static IEnumerable<MergedFile> Recent(IReadOnlyList<MergedFile> versions)
    {
        return versions.Count <= VersionsPerDevice
            ? versions
            : versions.SelectMany(v => v.Origins.Select(o => (Version: v, o.Signer, o.Seq))).GroupBy(v => v.Signer)
                .SelectMany(device => device.OrderByDescending(v => v.Seq).Take(VersionsPerDevice)).Select(v => v.Version).Distinct();
    }

    /// <summary>
    /// Fetches one file the merged feed carries (a media file left to the user's request by the media policy, TODO 3.5),
    /// verified as a sync would: a raw blob placed by the sidecar as it streams, a hash sequence staged, checked against
    /// its record's <c>file_hash</c>, then moved in. A local purge of it is lifted: the user asked for it. Returns its path.
    /// </summary>
    /// <exception cref="NetworkException">No provider had it, or it isn't what its record says.</exception>
    public async Task<string> FetchOneAsync(
        INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, MergedFile file, IReadOnlyList<EndpointKey> providers, SigningKey? thisDevice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(file);
        FolderLayout layout = new(options.Folder, self);
        string path = layout.FileInFeed(owner, feed, file.Path);
        purged.Remove(owner, feed, file.Path);
        if (await HasAsync(path, file.Version, cancellationToken).ConfigureAwait(false))
        {
            return path;
        }

        AddOp op = file.Version;
        if (op.PartSize is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using Transfer? transfer = transfers?.Start(owner, feed, op.Path, op.Size);
            await TrackedFetchAsync(network, new FetchRequest(op.Hash, BlobKind.Raw, providers, path, op.Size), transfer, cancellationToken).ConfigureAwait(false);
            transfer?.Complete();
            if (owner != self)
            {
                DownloadMark.Set(path);
            }

            await TellAsync(false).ConfigureAwait(false);
            return path;
        }

        StagedFile staged = await FetchSequenceAsync(network, providers, owner, feed, op, cancellationToken).ConfigureAwait(false);
        if (CheckAttachment(staged, layout, owner, feed) is string refused)
        {
            PatientFile.Delete(staged.Source);
            throw new NetworkException(NetworkErrorKind.Internal, refused);
        }

        await writer.StoreReceivedAsync(self, owner, feed, [], [staged], [], [], cancellationToken, thisDevice).ConfigureAwait(false);
        await TellAsync(true).ConfigureAwait(false);
        return path;

        // An own file, held by this device from now on: friends may fetch it here, and its mirror may need it.
        Task TellAsync(bool sequence) => owner == self
            ? writer.ArrivedAsync(owner, feed, thisDevice, [new PublishedFile(op.Path, path, op.Hash, sequence)], cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Whether a reassembled file is the attachment its record lists: as a hash sequence, with that sequence hash, whole-file
    /// hash and size. In a mirror feed it's a ciphertext, which only its readers can check further (SPEC §12.4): it has to be
    /// the file its own path names. A file no record lists isn't written (it's fetched once its record is here).
    /// </summary>
    private static string? CheckAttachment(StagedFile file, FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        if (feed.Kind == FeedKind.Mirror)
        {
            return file.Path == MirrorIndex.CipherPath(file.Hashes.Hash) ? null : "not the ciphertext its path names";
        }

        return Listed(file.Path, layout, owner, feed) is not { } attachment ? NotListed
            : attachment.Blob == BlobKind.HashSeq && attachment.Hash == file.Hashes.Hash && attachment.FileHash == file.Hashes.FileHash && attachment.Size == file.Hashes.Size ? null
            : "the file isn't the one its record describes (file_hash, SPEC §6.8)";
    }

    private const string NotListed = "no record lists this file yet";

    /// <summary>What <see cref="CheckAttachment"/> would refuse whatever arrives, said before gigabytes are fetched for nothing.</summary>
    private static string? Refused(AddOp op, FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        if (feed.Kind == FeedKind.Mirror)
        {
            return op.Path == MirrorIndex.CipherPath(op.Hash) ? null : "not the ciphertext its path names";
        }

        return Listed(op.Path, layout, owner, feed) is not { } attachment ? NotListed
            : attachment.Blob == BlobKind.HashSeq && attachment.Hash == op.Hash && attachment.Size == op.Size ? null
            : "the file isn't the one its record describes (SPEC §6.8)";
    }

    /// <summary>
    /// The attachment a held record lists at <paramref name="path"/>. The record is the one named by the media folder's ULID
    /// (a post, a chat or an edit).
    /// </summary>
    private static Attachment? Listed(string path, FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        string[] parts = path.Split('/');
        if (parts.Length < 5 || parts[0] != "media" || !Ulid.TryParse(parts[3], out Ulid id))
        {
            return null;
        }

        foreach (RecordKind kind in new[] { RecordKind.Post, RecordKind.Chat, RecordKind.Edit })
        {
            string held = layout.FileInFeed(owner, feed, RecordValidator.ExpectedPath(kind, id)!);
            if (!File.Exists(held) || !RecordReader.TryRead(File.ReadAllBytes(held), out CoreRecord? record, out _))
            {
                continue;
            }

            IReadOnlyList<Attachment> attachments = record switch
            {
                PostRecord post => post.Attachments,
                ChatRecord chat => chat.Attachments,
                EditRecord edit => edit.Attachments,
                _ => [],
            };
            if (attachments.FirstOrDefault(a => a.Path == path) is { } attachment)
            {
                return attachment;
            }
        }

        return null;
    }

    /// <summary>
    /// The own device lists set aside when two disagreed (SPEC §3.2 convergence), each verified: after the devices agreed on
    /// the winner, the quarantine may be the only place left that has the other one (TODO 5.39).
    /// </summary>
    public IReadOnlyList<DeviceList> SetAsideDeviceLists(IdentityKey self) =>
        [.. (quarantine?.Evidence(SyncAlarmKind.DevicesDiverged, self, FeedName.Main) ?? [])
            .Select(b => DeviceList.TryParse(b, out DeviceList? list, out _) && list.Identity == self ? list : null).OfType<DeviceList>()];

    /// <summary>Sets evidence aside and warns once (nothing happens without a quarantine, as in tests of other parts).</summary>
    private void Quarantine(bool friends, SyncAlarm alarm, IReadOnlyList<(string Name, ReadOnlyMemory<byte>? Bytes, string? CopyFrom)> evidence)
    {
        try
        {
            if (quarantine?.Keep(alarm, evidence, friends) == true)
            {
                LogQuarantined(logger, alarm.Kind, alarm.Owner, alarm.Feed.Name, alarm.Detail);
            }
        }
        catch (IOException e)
        {
            // The refusal stands either way: only the evidence copy failed.
            LogQuarantineFailed(logger, alarm.Owner, alarm.Feed.Name, e);
        }
    }

    /// <summary>A verified state document as <see cref="StateResolver"/> compares it: its <c>seq</c>, signer and payload hash.</summary>
    private static StateVersion<byte[]>? ReadStateVersion(string path, byte[] bytes, MergedFile file)
    {
        if (path == "devices.json" || path.StartsWith("authors/", StringComparison.Ordinal))
        {
            return DeviceList.TryParse(bytes, out DeviceList? list, out _) ? new StateVersion<byte[]>(bytes, file, list.Seq, null, list.PayloadHash) : null;
        }

        if (path == "profile.md")
        {
            return RecordReader.TryRead(bytes, out CoreRecord? record, out _) && record is ProfileRecord profile
                ? new StateVersion<byte[]>(bytes, file, profile.Seq, profile.Signer, Hashing.Blake3(profile.Source.Payload.Span))
                : null;
        }

        return ReadSignedState(path, bytes) is { } state ? new StateVersion<byte[]>(bytes, file, state.Seq, state.Signer, Hashing.Blake3(state.Payload)) : null;
    }

    /// <summary>A device-signed state document at <paramref name="path"/>, parsed and its signature verified by its own parser.</summary>
    private static SignedState? ReadSignedState(string path, byte[] bytes)
    {
        return path switch
        {
            "audience.json" => AudienceDocument.TryParse(bytes, out AudienceDocument? a, out _) ? a.State : null,
            "state.json" => SelfStateDocument.TryParse(bytes, out SelfStateDocument? s, out _) ? s.State : null,
            _ when path.StartsWith("presence/", StringComparison.Ordinal) => PresenceDocument.TryParse(bytes, out PresenceDocument? p, out _) ? p.State : null,
            _ when path.StartsWith("progress/", StringComparison.Ordinal) => ProgressDocument.TryParse(bytes, out ProgressDocument? g, out _) ? g.State : null,
            _ when path.StartsWith("keys/", StringComparison.Ordinal) => EpochKeysDocument.TryParse(bytes, out EpochKeysDocument? k, out _) ? k.State : null,
            "readers.json" => ReadersDocument.TryParse(bytes, out ReadersDocument? r, out _) ? r.State : null,
            _ => null,
        };
    }

    /// <summary>
    /// What makes a small file acceptable beyond its hash, before it's written (SPEC §8.4, invariant 5): records parse, sit
    /// where they belong and are signed by a full device of their author (a copied comment's author by
    /// <paramref name="authors"/>); state documents and self events parse, are signed by a device whose role may sign them,
    /// and a revoked device's only from its own chain (SPEC §3.2).
    /// </summary>
    private static string? CheckContent(
        AddOp op, IReadOnlyList<Origin> origins, byte[] bytes, IdentityKey owner, FeedName feed, DeviceList devices, IReadOnlyDictionary<IdentityKey, DeviceList>? authors, FeedMergeResult? merged = null)
    {
        switch (op.Kind)
        {
            case "post" or "comment" or "reaction" or "edit" or "delete" or "chat" or "profile":
                if (!RecordReader.TryRead(bytes, out CoreRecord? record, out string? error))
                {
                    return error;
                }

                error = RecordValidator.Validate(record, new RecordContext(owner, feed.Name, op.Path));
                if (error is not null)
                {
                    return error;
                }

                DeviceList? signers = record.Author == owner ? devices : authors?.GetValueOrDefault(record.Author);
                return (merged is null ? null : FeedLoader.CheckCopiedTarget(record, owner, merged))
                    ?? (signers is null ? AuthorUnknown : FeedLoader.CheckSigner(record.Signer, () => record.Source.Verify(record.Signer.Key), signers, origins));
            case "state" when op.Path == "devices.json":
                return DeviceList.TryParse(bytes, out DeviceList? list, out string? listError) ? list.Identity == owner ? null : "another identity's devices.json" : listError;
            case "state" when op.Path.StartsWith("authors/", StringComparison.Ordinal):
                return DeviceList.TryParse(bytes, out DeviceList? author, out string? authorError)
                    ? op.Path == $"authors/{author.Identity}.json" ? null : "an authors/ list stored under another identity" : authorError;
            case "state" when op.Path == "audience.json":
                return AudienceDocument.TryParse(bytes, out AudienceDocument? audience, out string? audienceError)
                    ? audience.Owner == owner && audience.Feed == feed.Name ? CheckStateSigner(audience.State, devices, origins) : "an audience.json of another feed"
                    : audienceError;
            case "state" when op.Path.StartsWith("presence/", StringComparison.Ordinal):
                return PresenceDocument.TryParse(bytes, out PresenceDocument? presence, out string? presenceError) ? presence.CheckBinding(devices, op.Path) : presenceError;
            case "state" when op.Path.StartsWith("progress/", StringComparison.Ordinal):
                return feed.Kind != FeedKind.Self ? "a progress document outside the self feed"
                    : !ProgressDocument.TryParse(bytes, out ProgressDocument? progress, out string? progressError) ? progressError
                    : StateRules.CheckDeviceBinding(devices, owner, progress.Endpoint, progress.State.Signer, op.Path, $"progress/{progress.Endpoint}.json");
            case "state" when op.Path == "readers.json":
                return !ReadersDocument.TryParse(bytes, out ReadersDocument? readers, out string? readersError) ? readersError
                    : readers.Feed != feed.Name ? "a readers.json of another mirror feed"
                    : CheckStateSigner(readers.State, devices, origins);
            case "state" when ReadSignedState(op.Path, bytes) is { } state:
                return CheckStateSigner(state, devices, origins);
            case "state":
                return "a state document this version can't verify";
            case "cipher":
                // Ciphertext (SPEC §12.4): only in a mirror feed; its bytes match the batch's hash, and only readers can open it.
                return feed.Kind == FeedKind.Mirror ? null : "ciphertext outside a mirror feed";
            case "thumb":
                // Its size (at most 256 KiB) was checked against the batch before it was fetched; the bytes match the batch.
                return Media.FfmpegThumbnails.IsWebP(bytes) ? null : "a thumbnail is WebP (SPEC §6.8)";
            case "event":
                // Self events (SPEC §7.5): signed by a full own device of the owner.
                return feed.Kind != FeedKind.Self ? "an event outside the self feed"
                    : !SelfEvent.TryParse(bytes, out SelfEvent? selfEvent, out string? eventError) ? eventError
                    : FeedLoader.CheckSigner(selfEvent.Signer, () => true, devices, origins);
            default:
                return null;
        }
    }

    /// <summary>A device-signed shared state document: an own device's, and a revoked one's only from its own chain (SPEC §3.2).</summary>
    private static string? CheckStateSigner(SignedState state, DeviceList devices, IReadOnlyList<Origin> origins)
    {
        DeviceEntry? device = devices.FindBySigning(state.Signer);
        return device is null ? "not signed by a device of the owner"
            : device.IsRevoked && !origins.Any(o => o.Signer == state.Signer) ? "signed by a revoked device, and not carried in its own chain (SPEC §3.2)"
            : null;
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> is the one <paramref name="op"/> names. Every sync asks this of every file
    /// of the feed, so a larger one that was read once is read again only when its size or time of change is another.
    /// </summary>
    private async Task<bool> HasAsync(string path, AddOp op, CancellationToken cancellationToken)
    {
        FileInfo info = new(path);
        if (!info.Exists || info.Length != op.Size)
        {
            _checked.TryRemove(path, out _);
            return false;
        }

        (HashValue, long, DateTime) now = (op.Hash, info.Length, info.LastWriteTimeUtc);
        if (_checked.TryGetValue(path, out (HashValue, long, DateTime) known) && known == now)
        {
            return true;
        }

        bool has = op.PartSize is null
            ? await Hashing.Blake3FileAsync(path, cancellationToken).ConfigureAwait(false) == op.Hash
            : (await BlobHasher.HashFileAsync(path, cancellationToken).ConfigureAwait(false)).Hash == op.Hash;
        if (has && op.Size >= RememberedFrom)
        {
            _checked[path] = now;
        }

        return has;
    }

    private static DeviceList? Newest(DeviceList? a, DeviceList? b)
    {
        return a is null ? b : b is null ? a : DeviceListRules.Winner(a, b);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sync of {Owner}'s {Feed}: {Problem}")]
    private static partial void LogProblem(ILogger logger, IdentityKey owner, string feed, string problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Quarantined a {Kind} in {Owner}'s {Feed}: {Detail}")]
    private static partial void LogQuarantined(ILogger logger, SyncAlarmKind kind, IdentityKey owner, string feed, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Setting aside the evidence of a refusal in {Owner}'s {Feed} failed.")]
    private static partial void LogQuarantineFailed(ILogger logger, IdentityKey owner, string feed, Exception exception);

    /// <summary>What resolving one state path found.</summary>
    /// <param name="Newer">The version to write, if it isn't the one held.</param>
    /// <param name="Invalid">Why nothing could be taken, when it matters.</param>
    /// <param name="Forked">Versions forked by one device (SPEC §7.1).</param>
    /// <param name="Clashes">Device lists refused for naming another person's device (SPEC §3.2).</param>
    /// <param name="Diverged">Own device lists at the winner's seq that hold something it lacks (SPEC §3.2 convergence).</param>
    private sealed record StateOutcome(
        FileWrite? Newer, string? Invalid, IReadOnlyList<StateVersion<byte[]>> Forked, IReadOnlyList<(byte[] Bytes, string Reason)> Clashes, IReadOnlyList<byte[]> Diverged);

    /// <summary>Re-arms the stall timer each time the download has moved <c>bytes</c> more, and passes every report on.</summary>
    private sealed class StallWatch(CancellationTokenSource stalled, TimeSpan timeout, long bytes, IProgress<FetchProgress>? inner) : IProgress<FetchProgress>
    {
        private long _armedAt;

        public void Report(FetchProgress value)
        {
            if (value.BytesDone - Interlocked.Read(ref _armedAt) >= bytes || (value.BytesTotal > 0 && value.BytesDone >= value.BytesTotal))
            {
                Interlocked.Exchange(ref _armedAt, value.BytesDone);
                try
                {
                    stalled.CancelAfter(timeout);
                }
                catch (ObjectDisposedException)
                {
                    // A report after the fetch ended: nothing to watch any more.
                }
            }

            inner?.Report(value);
        }
    }
}
