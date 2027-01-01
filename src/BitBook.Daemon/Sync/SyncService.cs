// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.Settings;
using BitBook.Core.State;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Messaging;
using BitBook.Net;
using DeviceRole = BitBook.Core.Devices.DeviceRole;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Keeps friends' feeds, and own feeds across own devices, in sync (SPEC §3.5, §7.5, §9.3, §9.4, TODO 2.9, 2.16b–c):
/// <list type="bullet">
/// <item>answers <c>HEADS_QUERY</c> with the heads of own feeds the asker may read (the audience; the self feed only
/// for own devices), and of held friends' feeds as the mesh allows (own devices get all of them);</item>
/// <item>asks own <c>full</c>/<c>node</c> devices for every own feed each round, when one connects, and on their
/// announcements, and takes every chain but this device's own;</item>
/// <item>asks each friend for their heads (<c>feeds: null</c>, so new feeds are learned) right after they become a
/// friend, when one of their devices connects, and every 5 minutes ± 60 s (anti-entropy: gossip is best effort);</item>
/// <item>follows friends' gossip topics and syncs on every verified <c>HEAD_ANNOUNCE</c>;</item>
/// <item>hands each feed to <see cref="FeedSync"/>, then to the indexer.</item>
/// </list>
/// Friends don't wait for each other (THREAT_MODEL A7): each feed owner has a gate of their own, so two sources of the same
/// head never write at once, and another one for large files, so a friend's messages don't wait for their videos.
/// </summary>
public sealed partial class SyncService : IAsyncDisposable
{
    /// <summary>How long one heads query may take: a round trip, through a relay at worst.</summary>
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The devices that didn't answer during the current round: not waited on again in the same round.</summary>
    private static readonly AsyncLocal<ConcurrentDictionary<EndpointKey, byte>?> RoundUnreachable = new();

    /// <summary>How long after start a device waiting for a friend's approval asks more often than usual.</summary>
    private static readonly TimeSpan ApprovalWindow = TimeSpan.FromHours(1);

    private readonly int _headsReplyBytes;
    private readonly SeedingWindow _seeding;
    private readonly Media.IDiskSpace? _disk;
    private readonly FriendQuotas _quotas;
    private readonly long _quotaBytes;
    private readonly int _quotaBatches;
    private readonly TimeSpan _afterFailure;
    private readonly TimeSpan _catchUpWindow;
    private readonly TimeSpan _approvalInterval;

    /// <summary>The round interval while catching up.</summary>
    private static readonly TimeSpan CatchUpInterval = TimeSpan.FromSeconds(3);

    private readonly DaemonOptions _options;
    private readonly FeedSync _sync;
    private readonly Encryption.EpochKeys? _epochKeys;
    private readonly SeenAddresses? _seen;
    private readonly Introductions? _introductions;
    private readonly OwnSightings? _sightings;
    private readonly Encryption.MirrorTakeover? _takeover;
    private readonly ConcurrentDictionary<IdentityKey, DateTimeOffset> _introduced = new();

    /// <summary>The least time between two introductions asked for the same friend.</summary>
    internal static TimeSpan IntroductionPause { get; } = TimeSpan.FromMinutes(2);
    private readonly FeedIndexer _indexer;
    private readonly ContactStore _contacts;
    private readonly FriendService _friends;
    private readonly RequestRouter _router;
    private readonly AccessControl _access;
    private readonly Publishing.CommentCopier _copier;
    private readonly Devices.OwnDevices _own;
    private readonly Devices.RecoverySources _sources;
    private readonly ILogger<SyncService> _logger;
    private readonly TimeProvider _clock;

    /// <summary>
    /// How long a round waits for one of its steps. What takes longer goes on, and the round with it: a friend whose device
    /// sends nothing, or a year of posts, mustn't hold up everyone else.
    /// </summary>
    private readonly TimeSpan _roundPatience;

    /// <summary>How many devices are asked for their heads at once. Each answers within <see cref="QueryTimeout"/>, or not.</summary>
    private const int QuestionsAtOnce = 32;

    /// <summary>
    /// With this many devices' heads collected for a feed (<see cref="OnAnnounced"/>), only listed devices' are still added.
    /// One not listed may be new: its owner's device list tells, once synced.
    /// </summary>
    private const int UnlistedSigners = 8;

    private readonly TimeSpan _refreshTime;
    private readonly TimeSpan _refreshTimeRevoking;
    private readonly Gates<IdentityKey> _small = new();
    private readonly Gates<IdentityKey> _large = new();
    private readonly SemaphoreSlim _questions = new(QuestionsAtOnce, QuestionsAtOnce);
    private Running? _running;

    /// <summary>Creates the service.</summary>
    public SyncService(
        DaemonOptions options, FeedSync sync, FeedIndexer indexer, ContactStore contacts, FriendService friends, RequestRouter router, AccessControl access, Publishing.CommentCopier copier,
        Devices.OwnDevices own, Devices.RecoverySources sources, DaemonTimings timings, ILogger<SyncService> logger, SeedingWindow? seeding = null, Media.IDiskSpace? disk = null,
        FriendQuotas? quotas = null, TimeProvider? clock = null, Encryption.EpochKeys? epochKeys = null, SeenAddresses? seen = null, Introductions? introductions = null, OwnSightings? sightings = null,
        Encryption.MirrorTakeover? takeover = null)
    {
        _takeover = takeover;
        _sightings = sightings;
        _epochKeys = epochKeys;
        _seen = seen;
        _introductions = introductions;
        if (_introductions is not null)
        {
            // Accepted an introduction to a friend's device: dial it now, while it dials this one (SPEC 1.3 §9.5).
            _introductions.Accepted += (_, accepted) =>
            {
                if (_running is { } running)
                {
                    _ = Task.Run(() => DialAsync(running, accepted.Friend, [accepted.Address], running.Token), CancellationToken.None);
                }
            };
        }
        _clock = clock ?? TimeProvider.System;
        _disk = disk;
        _quotas = quotas ?? new FriendQuotas(options ?? throw new ArgumentNullException(nameof(options)), TimeProvider.System);
        _quotaBytes = (timings ?? throw new ArgumentNullException(nameof(timings))).QuotaFeedBytes;
        _quotaBatches = timings.QuotaBatchesPerHour;
        _seeding = seeding ?? new SeedingWindow(options ?? throw new ArgumentNullException(nameof(options)), TimeProvider.System);
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _own.Changed += (_, _) =>
        {
            if (_running is { } running)
            {
                // A paired device may read friends' feeds through this one, and may hold own chains this one lacks.
                _ = Task.Run(() => GrantHeldAsync(running, running.Token), CancellationToken.None);
                _ = AskOwnAsync(running);
                _ = RunAsync(running, "storage", "calling own storage devices", ct => CallStorageAsync(running, null, ct));
            }
        };
        _copier = copier ?? throw new ArgumentNullException(nameof(copier));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        ArgumentNullException.ThrowIfNull(timings);
        AntiEntropyInterval = timings.AntiEntropy;
        _afterFailure = timings.AfterFailure;
        _catchUpWindow = timings.CatchUpWindow;
        _approvalInterval = timings.ApprovalInterval;
        _roundPatience = timings.RoundPatience;
        _refreshTime = timings.OwnListRefresh;
        _refreshTimeRevoking = timings.OwnListRefreshRevoking;
        _headsReplyBytes = timings.HeadsReplyBytes;
        AntiEntropyJitter = timings.AntiEntropyJitter;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
        _indexer = indexer ?? throw new ArgumentNullException(nameof(indexer));
        _contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        _friends = friends ?? throw new ArgumentNullException(nameof(friends));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _friends.Changed += (_, change) =>
        {
            if (_running is not { } running)
            {
                return;
            }

            // Who may be served friends' feeds through this device follows the friend list (SPEC §11.3).
            _ = Task.Run(() => GrantHeldAsync(running, running.Token), CancellationToken.None);
            if (change.State == FriendState.Accepted && IdentityKey.TryParse(change.Identity, out IdentityKey friend))
            {
                _ = AskFriendAsync(running, friend);

                // And they ask this device: what they asked before it let them in was refused.
                _ = TellFriendAsync(running, friend);
            }
        };
    }

    /// <summary>
    /// A head of this device's own chain was written elsewhere: its keys run on another machine (SPEC §3.7). The core
    /// stops the network.
    /// </summary>
    public event EventHandler<string>? DuplicateDetected;

    /// <summary>How often friends are asked for heads anyway (SPEC §9.4: 5 minutes).</summary>
    public TimeSpan AntiEntropyInterval { get; }

    /// <summary>Random spread around the interval (SPEC §9.4: ± 60 s).</summary>
    public TimeSpan AntiEntropyJitter { get; }

    /// <summary>Applies changed media settings while running (TODO 4.1): the download limits and the seeding window.</summary>
    public void ConfigureMedia(MediaSettings media)
    {
        ArgumentNullException.ThrowIfNull(media);
        if (_running is { } running)
        {
            running.Policy = Policy(media);
            running.SeedingFor = TimeSpan.FromDays(media.SeedingWindowDays);
        }
    }

    private MediaPolicy Policy(MediaSettings media)
    {
        return new MediaPolicy((long)media.AutoDownloadMb * 1024 * 1024, (long)media.CloseFriendsAutoDownloadMb * 1024 * 1024, id => _friends.IsInAudience("aud-close", id))
        {
            FreeBytes = _disk is { } disk ? () => disk.FreeBytes(_options.Folder) : null,
        };
    }

    /// <summary>
    /// Starts syncing. <paramref name="ready"/> completes once local purges are known (the file watcher's first check),
    /// so nothing purged by hand is fetched again.
    /// </summary>
    public Task StartAsync(INetworkTransport network, IdentityKey identity, MediaSettings media, Task ready, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(ready);
        Running running = new(network, identity, new FolderLayout(_options.Folder, identity), Policy(media), new CancellationTokenSource()) { SeedingFor = TimeSpan.FromDays(media.SeedingWindowDays) };
        foreach (FeedName feed in FolderFeeds.Own(running.Layout))
        {
            if (MeshRules.HeldAudience(running.Layout, identity, feed) is { } audience)
            {
                running.Audiences[feed.Name] = audience;
            }
        }

        _running = running;
        _router.Register(HeadsQuery.Type, (from, _, seenAt, message, ct) => AnswerAsync(running, from, seenAt, message, ct));
        _introductions?.Start(network);
        IAsyncEnumerable<NetworkEvent> events = network.SubscribeAsync(running.Token);
        running.Events = Task.Run(() => WatchNetworkAsync(running, events), CancellationToken.None);
        running.Rounds = Task.Run(() => AntiEntropyAsync(running, ready, running.Token), CancellationToken.None);
        running.Seeding = Task.Run(() => LongRunning.TryAsync("seeding friends' feeds", () => SeedHeldAsync(running, running.Token), _logger, running.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Stops syncing.</summary>
    public async Task StopAsync()
    {
        Running? running = Interlocked.Exchange(ref _running, null);
        if (running is null)
        {
            return;
        }

        _router.Unregister(HeadsQuery.Type);
        _introductions?.Stop();
        _seen?.Clear();
        await running.Stop.CancelAsync().ConfigureAwait(false);
        foreach (Task? task in new[] { running.Events, running.Rounds, running.Seeding })
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }

        // Let the syncs in progress finish before the network goes away.
        await running.Runs.IdleAsync().ConfigureAwait(false);
        await _small.EmptyAsync().ConfigureAwait(false);
        await _large.EmptyAsync().ConfigureAwait(false);
        running.Stop.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _small.Dispose();
        _large.Dispose();
        _questions.Dispose();
    }

    /// <summary>
    /// Before an identity-key holder signs <c>devices.json</c> (SPEC §3.2 "Writers"): syncs the own <c>main</c> from every
    /// reachable own device, then returns every other verified version at the held <c>seq</c> (those that lost the
    /// tie-break), fetched from own devices, for <see cref="Devices.OwnDevices.ToSign"/> to merge. And every list set aside
    /// here that holds something the current one lacks, whatever its age: once all devices took the winner, nobody serves
    /// the loser any more, and what only it named would be lost (TODO 5.39).
    /// </summary>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <param name="revoking">
    /// The device about to be revoked. It isn't asked, and the others get less time: whoever has it may send nothing, ever
    /// so slowly, to stay an own device. What an own device couldn't say in time is merged later (SPEC §3.2 convergence).
    /// </param>
    public async Task<IReadOnlyList<DeviceList>> RefreshOwnDevicesAsync(CancellationToken cancellationToken, EndpointKey? revoking = null)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        using CancellationTokenSource limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, running.Token);
        limited.CancelAfter(revoking is null ? _refreshTime : _refreshTimeRevoking);
        EndpointKey[] asked = [.. OwnEndpoints(running).Where(e => e != revoking)];
        RoundUnreachable.Value = new ConcurrentDictionary<EndpointKey, byte>();
        byte[] query = new HeadsQuery(running.Identity, [FeedName.Main.FeedId(running.Identity)]).ToBytes();
        foreach (EndpointKey endpoint in asked)
        {
            if (await RequestHeadsAsync(running, endpoint, query, running.Identity, running.Identity, null, limited.Token).ConfigureAwait(false) is { } reply)
            {
                foreach (FeedHeads feed in reply.Feeds.Where(f => f.Name.Kind == FeedKind.Main))
                {
                    await SyncFeedAsync(running, running.Identity, feed.Name, feed.Heads, limited.Token).ConfigureAwait(false);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        _own.Reload();
        DeviceList current = _own.Current;
        HashValue held = Hashing.Blake3(current.StoredBytes.Span);
        List<DeviceList> rivals = [.. _sync.SetAsideDeviceLists(running.Identity).Where(l => DeviceListRules.Diverges(current, l)).DistinctBy(l => l.PayloadHash)];
        if (!FeedChains.MergeOwn(running.Layout, FeedName.Main).StateCandidates.TryGetValue("devices.json", out IReadOnlyList<MergedFile>? versions))
        {
            return rivals;
        }

        foreach (MergedFile version in versions.Where(v => v.Version.Hash != held))
        {
            try
            {
                byte[] bytes = await running.Network.FetchBytesAsync(version.Version.Hash, asked, Limits.MessageBytes, limited.Token).ConfigureAwait(false);
                if (Hashing.Blake3(bytes) == version.Version.Hash && DeviceList.TryParse(bytes, out DeviceList? list, out _) && list.Identity == running.Identity && list.Seq == current.Seq
                    && rivals.All(r => r.PayloadHash != list.PayloadHash))
                {
                    rivals.Add(list);
                }
            }
            catch (Exception e) when (e is NetworkException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // An older version nobody keeps any more, or an own device that's away or slow: nothing to merge from it now.
            }
        }

        return rivals;
    }

    /// <summary>
    /// Downloads a media file the media policy left for the user to ask for (SPEC §14, TODO 3.5): from the owner's devices,
    /// then mutual friends in the audience and own devices, last the owner's storage devices, verified as a sync would, and only if it leaves the reserve
    /// free (<see cref="MediaPolicy.ReserveBytes"/>). The index shows it downloading, then here (or failed). Returns its path.
    /// </summary>
    /// <exception cref="DaemonRefusedException">Not running, no such media file, not enough space, or nobody had it.</exception>
    public async Task<string> FetchMediaAsync(IdentityKey owner, FeedName feed, string path, CancellationToken cancellationToken)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        ArgumentNullException.ThrowIfNull(feed);
        if (!FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That feed isn't held here.");
        }

        LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, owner, feed, devices, null, cancellationToken).ConfigureAwait(false);
        if (!loaded.Merge.Files.TryGetValue(path, out MergedFile? file) || file.Version.Kind != "media")
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That feed has no such media file.");
        }

        if (!running.Policy.Fits(file.Version.Size))
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState,
                $"Not enough free space: it needs {file.Version.Size / 1024 / 1024} MiB, and BitBook always leaves {MediaPolicy.ReserveBytes / 1024 / 1024} MiB free.");
        }

        EndpointKey here = running.Network.LocalEndpoint;
        IEnumerable<EndpointKey> mesh = owner == running.Identity ? [] : MeshPeers(running, owner, feed).SelectMany(p => _contacts.Get(p)?.Endpoints ?? []);
        IReadOnlyList<EndpointKey> providers = [.. devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)
            .Concat(mesh).Concat(OwnEndpoints(running)).Where(e => e != here).Distinct()];
        SigningKey? thisDevice = owner == running.Identity ? devices.FindByEndpoint(here)?.Signing : null;
        _quotas.Requested(owner, feed, path);
        _indexer.SetMediaState(owner, feed, path, Index.MediaState.Downloading);
        try
        {
            string fetched;
            try
            {
                fetched = await _sync.FetchOneAsync(running.Network, running.Identity, owner, feed, file, providers, thisDevice, cancellationToken).ConfigureAwait(false);
            }
            catch (NetworkException) when (owner != running.Identity)
            {
                // Nobody who can read it has it at hand: the friend's storage devices, last as in every sync (SPEC §12.4).
                if (await FindInStorageAsync(running, owner, feed, file.Version.Hash, cancellationToken).ConfigureAwait(false) is not { } source)
                {
                    throw;
                }

                await using INetworkTransport mirror = running.Mirrors.Through(source, running.Network);
                fetched = await _sync.FetchOneAsync(mirror, running.Identity, owner, feed, file, source.Storage, thisDevice, cancellationToken).ConfigureAwait(false);
            }

            _indexer.Queue(owner, feed);
            if (owner != running.Identity)
            {
                bool open = file.Version.PartSize is null || _seeding.Hold(Path.GetRelativePath(running.Layout.Root, fetched), file.Version.Hash, running.SeedingFor);
                await SeedAsync(running, owner, feed, open ? [(fetched, file.Version.PartSize is not null)] : [], cancellationToken).ConfigureAwait(false);
            }

            return fetched;
        }
        catch (NetworkException e)
        {
            _indexer.SetMediaState(owner, feed, path, Index.MediaState.Failed);
            throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"It couldn't be downloaded: {e.Message}");
        }
    }

    /// <summary>The quota pauses in effect now (SPEC §16): whose feed, why, and since when.</summary>
    public IReadOnlyList<(IdentityKey Owner, FeedName Feed, string Reason, DateTimeOffset Since)> QuotaPauses => _quotas.CurrentPauses();

    /// <summary>Raised when fetching from a friend's feed pauses at a quota (SPEC §16): the reason, in plain words.</summary>
    public event EventHandler<(IdentityKey Owner, FeedName Feed, string Reason)>? QuotaReached
    {
        add => _quotas.Paused += value;
        remove => _quotas.Paused -= value;
    }

    /// <summary>Asks every friend for heads now. Returns how many answered.</summary>
    public async Task<int> SyncNowAsync(CancellationToken cancellationToken)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        return await SyncAllAsync(running, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One round: own devices, then friends, all of them side by side. Each step gets <see cref="_roundPatience"/>; what
    /// takes longer goes on by itself. Returns how many friends' feeds someone answered for.
    /// </summary>
    private async Task<int> SyncAllAsync(Running running, CancellationToken cancellationToken)
    {
        // A device that doesn't answer (offline: a QUIC connection waits out its timeout) is asked once in a round, not by
        // every step that would ask it (own feeds from friends, the friend's own feeds, mesh).
        RoundUnreachable.Value = new ConcurrentDictionary<EndpointKey, byte>();
        long began = Stopwatch.GetTimestamp();
        await WaitAsync(AskOwnAsync(running)).ConfigureAwait(false);
        await WaitAsync(RunAsync(running, "storage", "calling own storage devices", ct => CallStorageAsync(running, null, ct))).ConfigureAwait(false);
        IReadOnlyList<IdentityKey> friends = _friends.AcceptedFriends();
        await WaitAsync(Task.WhenAll(friends.Select(friend => AskFriendAsync(running, friend)))).ConfigureAwait(false);
        await WaitAsync(RunAsync(running, "unreached", "finding friends after a recovery", ct => FindUnreachedFriendsAsync(running, ct))).ConfigureAwait(false);
        await WaitAsync(RunAsync(running, "addresses", "the addresses friends see", ct => _seen?.Expire() is { } advertise ? AdvertiseAsync(running, advertise, ct) : Task.CompletedTask)).ConfigureAwait(false);
        await WaitAsync(RunAsync(running, "parts", "dropping old parts", ct => DropExpiredPartsAsync(running, ct))).ConfigureAwait(false);
        await WaitAsync(running.Runs.WhenDoneAsync("large/")).ConfigureAwait(false);
        return friends.Count(f => running.Answered.TryGetValue(f, out long at) && at >= began);

        async Task WaitAsync(Task step)
        {
            await Task.WhenAny(step, Task.Delay(_roundPatience, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Asks the other own devices for news, then friends for what they hold of this user's own feeds.</summary>
    private async Task AskOwnAsync(Running running)
    {
        await AskOwnDevicesAsync(running).ConfigureAwait(false);
        await RunAsync(running, "restore", "asking friends for own feeds", ct => RestoreFromFriendsAsync(running, MissesOwnChains(running), ct)).ConfigureAwait(false);
    }

    /// <summary>Asks the other own devices for news.</summary>
    private Task<bool> AskOwnDevicesAsync(Running running)
    {
        return RunAsync(running, "own", "syncing with own devices", ct => QueryOwnAsync(running, ct));
    }

    /// <summary>Asks for one friend's news.</summary>
    private Task<bool> AskFriendAsync(Running running, IdentityKey friend)
    {
        return RunAsync(running, $"friend/{friend}", "syncing with a friend", async ct =>
        {
            // A device list held in their main but not yet taken (stopped in between): their devices are known before
            // asking, their storage devices too, however unreachable they themselves are.
            await TakeDevicesAsync(running, friend, ct).ConfigureAwait(false);
            await QueryFriendAsync(running, friend, ct).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Asks one device of a friend, which has news: another of theirs may answer first and not have it yet.
    /// </summary>
    private Task<bool> AskFriendsDeviceAsync(Running running, IdentityKey friend, EndpointKey device)
    {
        return RunAsync(running, $"device/{device}", "asking a friend's device with news", ct => AskAsync(running, friend, friend, ct, only: device));
    }

    /// <summary>
    /// Runs a step for as long as the sync runs, whoever waits for it, once at a time (<see cref="SharedRuns"/>). Its
    /// failure is logged and nobody else's problem: what fails for one friend mustn't cost the others.
    /// </summary>
    private Task<bool> RunAsync(Running running, string key, string what, Func<CancellationToken, Task> step)
    {
        return running.Stop.IsCancellationRequested
            ? Task.FromResult(false)
            : running.Runs.RunAsync(key, () => LongRunning.TryAsync(what, () => step(running.Token), _logger, running.Token));
    }

    /// <summary>
    /// Drops the parts of received large files whose seeding window has passed (SPEC §14): only the reassembled file in the
    /// folder stays, and mutual friends fetch them from someone else.
    /// </summary>
    private async Task DropExpiredPartsAsync(Running running, CancellationToken cancellationToken)
    {
        IReadOnlyList<HashValue> expired = _seeding.Expire(running.SeedingFor);
        if (expired.Count > 0)
        {
            await running.Network.DropAsync(expired, cancellationToken).ConfigureAwait(false);
            LogPartsDropped(_logger, expired.Count);
        }
    }

    /// <summary>
    /// After a recovery without a backup, friends nobody scanned again are known from the self feed but not reachable
    /// (SPEC §3.6 step 4): a mutual friend's copy of their <c>main</c> tells their devices, which are only a hint (the
    /// copy isn't stored or trusted), and this device announces itself to them. Once their user approves it, they're
    /// reached like a scanned friend, and their own devices tell their device list.
    /// </summary>
    private async Task FindUnreachedFriendsAsync(Running running, CancellationToken cancellationToken)
    {
        IReadOnlyList<IdentityKey> friends = _friends.AcceptedFriends();
        List<IdentityKey> unreached = [.. friends.Where(f => _contacts.Get(f) is null && _sources.Get(f) is null)];
        if (unreached.Count == 0)
        {
            return;
        }

        DeviceList own;
        try
        {
            own = _own.Current;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (IdentityKey friend in unreached)
        {
            byte[] query = new HeadsQuery(friend, [FeedName.Main.FeedId(friend)]).ToBytes();
            foreach (Contact mutual in friends.Select(_contacts.Get).OfType<Contact>())
            {
                IReadOnlyList<EndpointKey> endpoints = mutual.Endpoints;
                HeadsReply? reply = null;
                foreach (EndpointKey endpoint in endpoints)
                {
                    reply = await RequestHeadsAsync(running, endpoint, query, friend, mutual.Identity, new AddressHints(mutual.Addresses, mutual.Relay), cancellationToken).ConfigureAwait(false);
                    if (reply is not null)
                    {
                        break;
                    }
                }

                if (reply?.Feeds.FirstOrDefault(f => f.Name.Kind == FeedKind.Main) is not { } main)
                {
                    continue;
                }

                DeviceList? hint = await FeedSync.BootstrapDevicesAsync(running.Network, endpoints, friend, main.FeedId, main.Heads, cancellationToken).ConfigureAwait(false);
                List<EndpointKey> theirs = [.. hint?.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint) ?? []];
                if (theirs.Count == 0)
                {
                    continue;
                }

                (Devices.AnnounceOutcome outcome, _, string detail) = await Devices.Recovery.AnnounceAsync(running.Network, own, friend, theirs, null, cancellationToken).ConfigureAwait(false);
                LogAnnounced(_logger, friend, mutual.Identity, outcome, detail);
                if (outcome == Devices.AnnounceOutcome.Accepted)
                {
                    _sources.Add(new Devices.RecoverySource(friend, theirs, AddressHints.None));
                    await _friends.RefreshPeersAsync().ConfigureAwait(false);
                }

                break;
            }
        }
    }

    /// <summary>
    /// Answers a <c>HEADS_QUERY</c> about this identity's feeds: only feeds the asker may read (SPEC §9.3, §11). Other
    /// owners' feeds are served only by mesh (TODO 2.12), so they're answered empty.
    /// </summary>
    private async Task<byte[]?> AnswerAsync(Running running, EndpointKey from, string? seenAt, JsonObject message, CancellationToken cancellationToken)
    {
        if (!HeadsQuery.TryRead(message, out HeadsQuery? query, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        bool ownDevice = FeedLoader.TryLoadDevices(running.Layout, running.Identity, out DeviceList? own, out _)
            && own.FindByEndpoint(from) is { IsRevoked: false, Role: DeviceRole.Full or DeviceRole.Node };
        if (own?.FindByEndpoint(from) is { IsRevoked: false, Role: DeviceRole.Storage })
        {
            if (_sightings?.Note(from, seenAt) == true)
            {
                // It moved, or it's new: its own chain says where it is now, and friends learn it from this device's main.
                await running.Network.AddAddressHintsAsync(from, new AddressHints(_sightings.Of(from), null), cancellationToken).ConfigureAwait(false);
                _ = Task.Run(() => CallStorageAsync(running, from, running.Token), CancellationToken.None);
            }

            if (_takeover?.IsAwaited == true)
            {
                // It can be reached now, and the mirrors wait for what it has (TODO 5.41).
                _ = RunAsync(running, "storage", "calling own storage devices", ct => CallStorageAsync(running, null, ct));
            }

            // An own storage device gets this identity's mirror feeds and nothing else: never plaintext (SPEC §11.4, §12.4).
            return query.Owner == running.Identity ? FittingReply(MirrorHeads(running.Layout, running.Identity, query.Feeds), _headsReplyBytes, seenAt) : FittingReply([], _headsReplyBytes, seenAt);
        }

        IdentityKey? friend = ownDevice ? running.Identity : _friends.FriendOf(from);
        if (friend is not IdentityKey asker)
        {
            return Message.Error(ErrorCodes.NotAllowed, "not a friend");
        }

        if (query.News)
        {
            // Something this device can't have heard of by gossip (SPEC 1.6 §9.4). However often they say so, they're asked
            // one question at a time (SharedRuns).
            _ = ownDevice ? AskOwnDevicesAsync(running) : AskFriendsDeviceAsync(running, asker, from);
        }

        List<FeedHeads> feeds = [];
        if (query.Owner != running.Identity && query.Owner != asker)
        {
            // Someone else's feed, held here: served only as the mesh allows (SPEC §11.3); own devices get everything,
            // the friend's chat outbox to this user included (SPEC §7.4: conversations continue on every own device).
            bool askerIsFriend = _friends.AcceptedFriends().Contains(asker);
            IEnumerable<FeedName> held = ownDevice
                ? FolderFeeds.Received(running.Layout).Where(r => r.Owner == query.Owner).Select(r => r.Feed)
                : HeldFeeds(running, query.Owner);
            foreach (FeedName feed in held)
            {
                Key32 feedId = feed.FeedId(query.Owner);
                if ((query.Feeds is null || query.Feeds.Contains(feedId))
                    && (ownDevice || MeshRules.MayServe(MeshRules.HeldAudience(running.Layout, query.Owner, feed), feed, asker, askerIsFriend)))
                {
                    feeds.Add(new FeedHeads(feed, feedId, ReadHeads(running.Layout.FeedDirectory(query.Owner, feed))));
                }
            }
        }
        else if (query.Owner == asker && !ownDevice)
        {
            // A friend's own feeds, held here, back to that friend's devices: a recovered device restores from them
            // (SPEC §3.6 step 4). Only what this device was served in the first place is held.
            foreach (FeedName feed in FolderFeeds.Received(running.Layout).Where(r => r.Owner == asker).Select(r => r.Feed))
            {
                Key32 feedId = feed.FeedId(asker);
                if (query.Feeds is null || query.Feeds.Contains(feedId))
                {
                    feeds.Add(new FeedHeads(feed, feedId, ReadHeads(running.Layout.FeedDirectory(asker, feed))));
                }
            }
        }
        else if (query.Owner == running.Identity)
        {
            foreach (FeedName feed in FolderFeeds.Own(running.Layout))
            {
                Key32 feedId = feed.FeedId(running.Identity);
                if ((query.Feeds is null || query.Feeds.Contains(feedId)) && await MayReadAsync(running, feed, asker, ownDevice, cancellationToken).ConfigureAwait(false))
                {
                    feeds.Add(new FeedHeads(feed, feedId, ReadHeads(running.Layout.FeedDirectory(running.Identity, feed))));
                }
            }
        }

        // Where the asker was seen, so a device behind a router learns its public address (SPEC 1.3 §9.5).
        return FittingReply(feeds, _headsReplyBytes, seenAt);
    }

    /// <summary>The heads of <paramref name="owner"/>'s mirror feeds held in <paramref name="layout"/>, those asked for (all if null).</summary>
    internal static List<FeedHeads> MirrorHeads(FolderLayout layout, IdentityKey owner, IReadOnlyCollection<Key32>? asked)
    {
        List<FeedHeads> feeds = [];
        foreach (FeedName mirror in FolderFeeds.Mirrors(layout))
        {
            Key32 feedId = mirror.FeedId(owner);
            if (asked is null || asked.Contains(feedId))
            {
                feeds.Add(new FeedHeads(mirror, feedId, ReadHeads(layout.FeedDirectory(owner, mirror))));
            }
        }

        return feeds;
    }

    /// <summary>
    /// The <c>HEADS</c> answer, within the message limit (SPEC §9.3, E15): as many feeds as fit, <c>main</c> first, then
    /// <c>self</c>, the audiences and the chats. A requester that knows the rest by name asks for them by feed ID.
    /// </summary>
    internal static byte[] FittingReply(IReadOnlyList<FeedHeads> feeds, int limit = Limits.MessageBytes, string? seen = null)
    {
        List<FeedHeads> ordered = [.. feeds.OrderBy(f => f.Name.Kind switch { FeedKind.Main => 0, FeedKind.Self => 1, FeedKind.Audience => 2, _ => 3 })
            .ThenBy(f => f.Name.Name, StringComparer.Ordinal).Take(Limits.FeedsPerOwner)];
        byte[] reply = new HeadsReply(ordered) { Seen = seen }.ToBytes();
        while (reply.Length > limit && ordered.Count > 0)
        {
            // Each head is about the same size, so drop the share that's over, then check again.
            int over = (int)Math.Ceiling(ordered.Count * (1 - ((double)limit / reply.Length)));
            ordered.RemoveRange(ordered.Count - Math.Max(over, 1), Math.Max(over, 1));
            reply = new HeadsReply(ordered) { Seen = seen }.ToBytes();
        }

        return reply;
    }

    private static async Task<bool> MayReadAsync(Running running, FeedName feed, IdentityKey asker, bool ownDevice, CancellationToken cancellationToken)
    {
        if (ownDevice)
        {
            return true;
        }

        if (feed.Kind == FeedKind.Self)
        {
            return false;
        }

        string path = running.Layout.FileInFeed(running.Identity, feed, "audience.json");
        return File.Exists(path) && AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _)
            && audience.Members.Contains(asker);
    }

    /// <summary>
    /// Asks for one friend's heads and syncs every feed in the answers: from at least two people who may read the feeds
    /// where there are two (SPEC §9.4 anti-entropy), the friend first, then mutual friends in the friend's audience, who
    /// hold the heads they were served (SPEC §11.3). Returns whether anyone answered.
    /// </summary>
    private async Task<bool> QueryFriendAsync(Running running, IdentityKey friend, CancellationToken cancellationToken)
    {
        const int Wanted = 2;
        int answered = await AskAsync(running, friend, friend, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        if (answered == 0 && await IntroducedAsync(running, friend, cancellationToken).ConfigureAwait(false))
        {
            answered = 1;
        }
        foreach (IdentityKey peer in HeldFeeds(running, friend).SelectMany(f => MeshPeers(running, friend, f)).Distinct())
        {
            if (answered >= Wanted)
            {
                break;
            }

            answered += await AskAsync(running, friend, peer, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        }

        if (answered > 0)
        {
            return true;
        }

        // Then own devices: they hold the friend's feeds too, and a newly paired device learns the friend's devices there.
        if (await AskAsync(running, friend, running.Identity, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Last, the friend's storage devices: their mirrors, decrypted with the epoch keys this device holds (SPEC §12.4).
        return await ReadThroughStorageAsync(running, friend, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <paramref name="friend"/>'s held audience feeds through their <c>storage</c> devices (SPEC §12.4, TODO 5.1d):
    /// each feed's mirror at the epoch held here, opened with the epoch key this device holds, then synced by the ordinary
    /// engine through a decrypting view of the network, so every batch, record and file is verified as from the friend.
    /// </summary>
    private async Task<bool> ReadThroughStorageAsync(Running running, IdentityKey friend, CancellationToken cancellationToken)
    {
        if (_epochKeys is null || _contacts.Get(friend) is not { } contact)
        {
            return false;
        }

        List<EndpointKey> storage = StorageEndpoints(contact);
        if (storage.Count == 0)
        {
            return false;
        }

        bool read = false;
        foreach (FeedName feed in HeldFeeds(running, friend).OrderBy(f => f.Kind == FeedKind.Main ? 0 : 1))
        {
            AudienceDocument? audience = MeshRules.HeldAudience(running.Layout, friend, feed);
            if (audience is not { Epoch: >= 1 } || !_epochKeys.TryGet(running.Layout, friend, feed, audience.Epoch, out Key32 epochKey))
            {
                LogThroughStorage(_logger, friend, feed.Name, "no epoch key held for it");
                continue;
            }

            List<string> refusals = [];
            Encryption.MirrorSource? source = await running.Mirrors.OpenAsync(
                running.Network, friend, feed, audience.Epoch, epochKey, contact.Devices, storage,
                () => FeedChains.NamedHashes(running.Layout.FeedDirectory(friend, feed)), cancellationToken, refusals).ConfigureAwait(false);
            if (source is null)
            {
                LogNoMirror(_logger, friend, feed.Name, refusals);
                continue;
            }

            LogReadingThroughStorage(_logger, friend, feed.Name, source.Index.Entries.Count, source.Heads.Count);
            running.Answered[friend] = Stopwatch.GetTimestamp();
            await SyncFeedAsync(running, friend, feed, source.Heads, cancellationToken, source: source).ConfigureAwait(false);
            read = true;
        }

        return read;
    }

    /// <summary>
    /// The mirror on one of <paramref name="friend"/>'s storage devices that holds a file of <paramref name="feed"/>, or null. A
    /// file is mirrored once, in the epoch it was posted in, so every epoch whose key is held here is asked, newest first.
    /// </summary>
    private async Task<Encryption.MirrorSource?> FindInStorageAsync(Running running, IdentityKey friend, FeedName feed, HashValue wanted, CancellationToken cancellationToken)
    {
        if (_epochKeys is null || _contacts.Get(friend) is not { } contact || MeshRules.HeldAudience(running.Layout, friend, feed) is not { } audience)
        {
            return null;
        }

        List<EndpointKey> storage = StorageEndpoints(contact);
        for (long epoch = storage.Count == 0 ? 0 : audience.Epoch; epoch >= 1; epoch--)
        {
            if (_epochKeys.TryGet(running.Layout, friend, feed, epoch, out Key32 epochKey)
                && await running.Mirrors.FindAsync(running.Network, friend, feed, epoch, epochKey, contact.Devices, storage, wanted, cancellationToken).ConfigureAwait(false) is { } source)
            {
                return source;
            }
        }

        return null;
    }

    /// <summary>A friend's storage devices in use.</summary>
    private static List<EndpointKey> StorageEndpoints(Contact contact) =>
        [.. contact.Devices.Devices.Where(d => !d.IsRevoked && d.Role == DeviceRole.Storage).Select(d => d.Endpoint)];

    /// <summary>
    /// Asks every other own <c>full</c>/<c>node</c> device for the heads of every own feed, and syncs each feed it
    /// answers (SPEC §3.5 step 7, §7.5). Every device is asked: each may hold chains the others lack.
    /// </summary>
    private async Task<bool> QueryOwnAsync(Running running, CancellationToken cancellationToken)
    {
        bool reached = false;
        byte[] query = new HeadsQuery(running.Identity, null).ToBytes();
        foreach (EndpointKey endpoint in OwnEndpoints(running))
        {
            HeadsReply? reply = await RequestHeadsAsync(running, endpoint, query, running.Identity, running.Identity, null, cancellationToken).ConfigureAwait(false);
            if (reply is null)
            {
                continue;
            }

            reached = true;
            await SyncOwnAsync(running, reply.Feeds, cancellationToken).ConfigureAwait(false);

            // An answer that didn't fit leaves feeds out (SPEC §16), and the asker can't tell for sure: own feeds this device
            // knows by name (the self feed just synced names the audiences) and didn't get are asked for by feed ID.
            HashSet<string> got = [.. reply.Feeds.Select(f => f.Name.Name)];
            List<FeedName> missing = [.. KnownOwnFeeds(running).Where(f => !got.Contains(f.Name))];
            while (missing.Count > 0)
            {
                List<FeedName> asked = [.. missing.Take(Limits.FeedsPerOwner)];
                HeadsQuery ask = new(running.Identity, [.. asked.Select(f => f.FeedId(running.Identity))]);
                HeadsReply? more = await RequestHeadsAsync(running, endpoint, ask.ToBytes(), running.Identity, running.Identity, null, cancellationToken).ConfigureAwait(false);
                if (more is null || more.Feeds.Count == 0)
                {
                    break;
                }

                await SyncOwnAsync(running, more.Feeds, cancellationToken).ConfigureAwait(false);
                got.UnionWith(more.Feeds.Select(f => f.Name.Name));

                // Asked for and not in an answer that had room: the other device doesn't have them.
                missing = IsFull(more) ? [.. missing.Where(f => !got.Contains(f.Name))] : [.. missing.Skip(asked.Count).Where(f => !got.Contains(f.Name))];
            }
        }

        return reached;
    }

    /// <summary>
    /// Asks the own <c>storage</c> devices (or only <paramref name="only"/>) for their chain in <c>main</c>, which holds
    /// nothing but their presence (SPEC §3.2, §10.3): that's how this device and, through its <c>main</c>, friends learn
    /// where they are. Being asked also makes them fetch the mirrors at once (<see cref="Encryption.StorageNode"/>). A new
    /// primary also asks for its predecessor's mirrors (<see cref="Encryption.MirrorTakeover"/>).
    /// </summary>
    private async Task CallStorageAsync(Running running, EndpointKey? only, CancellationToken cancellationToken)
    {
        IReadOnlyList<FeedName> mirrors = _takeover?.Wanted(running.Layout, running.Network.LocalEndpoint) ?? [];
        byte[] query = new HeadsQuery(running.Identity, [FeedName.Main.FeedId(running.Identity), .. mirrors.Select(m => m.FeedId(running.Identity))]).ToBytes();
        List<EndpointKey> answered = [];
        HashSet<string> named = new(StringComparer.Ordinal);
        foreach (DeviceEntry storage in OwnDevicesWith(running, DeviceRole.Storage).Where(d => only is null || d.Endpoint == only))
        {
            HeadsReply? reply = await RequestHeadsAsync(running, storage.Endpoint, query, running.Identity, running.Identity, null, cancellationToken).ConfigureAwait(false);

            // Its own chain and no other: it's only semi-trusted, and the rest of main comes from the devices that write it.
            List<Head> heads = [.. reply?.Feeds.Where(f => f.Name.Kind == FeedKind.Main).SelectMany(f => f.Heads).Where(h => h.Signer == storage.Signing) ?? []];
            if (heads.Count > 0)
            {
                await SyncFeedAsync(running, running.Identity, FeedName.Main, heads, cancellationToken, [storage.Endpoint]).ConfigureAwait(false);
            }

            if (reply is not null && mirrors.Count > 0)
            {
                answered.Add(storage.Endpoint);
                named.UnionWith(reply.Feeds.Select(f => f.Name.Name));
                await _takeover!.TakeListsAsync(running.Network, running.Layout, mirrors, reply.Feeds, storage.Endpoint, cancellationToken).ConfigureAwait(false);
            }
        }

        if (answered.Count > 0 && only is null)
        {
            _takeover!.Answered(running.Layout, mirrors, named);
            if (named.Overlaps(mirrors.Select(m => m.Name)))
            {
                _ = RunAsync(running, "copies", "fetching the encrypted copies an earlier primary made", ct => _takeover.TakeCopiesAsync(running.Network, running.Layout, answered, ct));
            }
        }
    }

    /// <summary>
    /// Tells the own storage devices that there's something new for them (after mirrors were written), if this device runs.
    /// </summary>
    public Task CallStorageAsync()
    {
        return _running is { } running ? CallStorageAsync(running, null, running.Token) : Task.CompletedTask;
    }

    /// <summary>
    /// A batch of this user's is in the folder, seeded and granted. If it changed who reads a feed, or the feed's topic, those
    /// who can't know where to listen are told (SPEC 1.6 §9.4): the reader of a first chat message, a new audience's members.
    /// Without it they'd find out in their next round, minutes later.
    /// </summary>
    internal void OnSettled(Publishing.PublishedBatch published)
    {
        // Another own device's batch: that device tells the readers.
        if (_running is { } running && published.Owner == running.Identity && !published.FromOtherDevice && published.Files.Any(f => f.Path == "audience.json"))
        {
            _ = RunAsync(running, $"readers/{published.Feed.Name}", "telling a feed's readers about it", ct => TellReadersAsync(running, published.Feed));
        }
    }

    /// <summary>Tells the readers of an own feed who can't have heard of it: all of them if its topic is new, else who's new.</summary>
    private Task TellReadersAsync(Running running, FeedName feed)
    {
        if (MeshRules.HeldAudience(running.Layout, running.Identity, feed) is not { } audience)
        {
            return Task.CompletedTask;
        }

        running.Audiences.TryGetValue(feed.Name, out AudienceDocument? before);
        running.Audiences[feed.Name] = audience;
        bool moved = before?.TopicKey != audience.TopicKey;
        IEnumerable<Task> told = (moved ? audience.Members : audience.Members.Except(before!.Members))
            .Select(member => TellFriendAsync(running, member));
        return Task.WhenAll(moved ? told.Append(RunAsync(running, "news", "telling own devices there's something new", ct => TellAsync(running, running.Identity, ct))) : told);
    }

    private Task<bool> TellFriendAsync(Running running, IdentityKey friend)
    {
        return RunAsync(running, $"news/{friend}", "telling a friend there's something new", ct => TellAsync(running, friend, ct));
    }

    /// <summary>Tells each reading device of <paramref name="who"/> to ask this one. One that's off asks when it connects.</summary>
    private async Task TellAsync(Running running, IdentityKey who, CancellationToken cancellationToken)
    {
        Contact? contact = who == running.Identity ? null : _contacts.Get(who);
        IReadOnlyList<EndpointKey> endpoints = contact is null
            ? who == running.Identity ? OwnEndpoints(running) : []
            : [.. contact.Endpoints.Where(e => contact.Devices.FindByEndpoint(e)?.Role != DeviceRole.Storage)];
        AddressHints? hints = contact is null ? null : new AddressHints(contact.Addresses, contact.Relay);
        byte[] news = new HeadsQuery(who, []) { News = true }.ToBytes();
        await Task.WhenAll(endpoints.Select(e => RequestHeadsAsync(running, e, news, who, who, hints, cancellationToken))).ConfigureAwait(false);
    }

    /// <summary>
    /// A neighbour in a topic: from now on its announcements arrive. What it published between the last question and now (a
    /// post right after it started, a second chat message) was announced to others only, so it's asked once more if the feed
    /// is its own. In a friend's topic just joined, the first neighbour may be someone else: then the friend is asked.
    /// </summary>
    private void OnNeighbour(Running running, Key32 topic, EndpointKey neighbour)
    {
        IdentityKey? owner = null;
        lock (running.Topics)
        {
            foreach ((Key32 followed, IdentityKey theirs, _) in running.Topics.Values)
            {
                owner = followed == topic ? theirs : owner;
            }
        }

        bool first = running.Joining.TryRemove(topic, out _);
        if (owner is not IdentityKey friend)
        {
            // An own feed's topic, which the publisher joined.
            if (OwnEndpoints(running).Contains(neighbour))
            {
                _ = AskOwnDevicesAsync(running);
            }
        }
        else if (_friends.FriendOf(neighbour) == friend)
        {
            _ = AskFriendsDeviceAsync(running, friend, neighbour);
        }
        else if (first)
        {
            _ = AskFriendAsync(running, friend);
        }
    }

    /// <summary>Syncs own feeds from an own device's answer, <c>main</c> first (it carries <c>devices.json</c>).</summary>
    private async Task SyncOwnAsync(Running running, IReadOnlyList<FeedHeads> feeds, CancellationToken cancellationToken)
    {
        foreach (FeedHeads feed in feeds.OrderBy(f => f.Name.Kind == FeedKind.Main ? 0 : 1))
        {
            await SyncFeedAsync(running, running.Identity, feed.Name, feed.Heads, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a <c>HEADS</c> answer filled its message, so it may have left feeds out (SPEC §16).</summary>
    private bool IsFull(HeadsReply reply)
    {
        int largest = reply.Feeds.Count == 0 ? 0 : reply.Feeds.Max(f => new HeadsReply([f]).ToBytes().Length);
        return reply.ToBytes().Length + largest > _headsReplyBytes;
    }

    /// <summary>
    /// The own feeds this device knows by name: those it holds, every audience in the self feed (deleted ones too), and the
    /// outbox of every chat it has a folder for (the friend's side may have arrived first).
    /// </summary>
    private IReadOnlyList<FeedName> KnownOwnFeeds(Running running)
    {
        IEnumerable<FeedName> audiences = _friends.ListAudiences().Select(a => a.Name).Concat(_friends.DeletedAudiences())
            .Select(n => FeedName.TryParse(n, out FeedName? f) ? f : null).OfType<FeedName>();
        string chatsDirectory = Path.Combine(running.Layout.Root, "chats");
        IEnumerable<FeedName> chats = Directory.Exists(chatsDirectory)
            ? Directory.EnumerateDirectories(chatsDirectory).Select(d => IdentityKey.TryParse(Path.GetFileName(d), out IdentityKey f) ? FeedName.ChatTo(f) : null).OfType<FeedName>()
            : [];
        return [.. FolderFeeds.Own(running.Layout).Concat(audiences).Concat(chats).DistinctBy(f => f.Name)];
    }

    /// <summary>
    /// Whether this device recovers through a friend (SPEC §3.6) whose devices it doesn't know yet: they haven't approved
    /// it, or it hasn't asked since they did.
    /// </summary>
    private bool AwaitsAFriend() => _sources.List().Any(s => _contacts.Get(s.Identity) is null);

    /// <summary>
    /// Whether the own <c>main</c> lacks the chain of a listed own device: a recovery (SPEC §3.6), or a device that
    /// hasn't heard from another one yet. Friends hold copies, so they're asked too.
    /// </summary>
    private bool MissesOwnChains(Running running)
    {
        DeviceList devices;
        try
        {
            devices = _own.Current;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        string manifests = Path.Combine(running.Layout.FeedDirectory(running.Identity, FeedName.Main), ".manifest");
        return devices.Devices.Any(d => !d.IsRevoked && d.Endpoint != running.Network.LocalEndpoint && d.Role != DeviceRole.Storage
            && !File.Exists(Path.Combine(manifests, d.Signing.ToString(), "head.json")));
    }

    /// <summary>
    /// Asks friends for this identity's feeds they hold (SPEC §3.6 step 4: a recovered device restores its history from
    /// friends' copies): every accepted friend with a contact, and every recovery source.
    /// </summary>
    private async Task RestoreFromFriendsAsync(Running running, bool everything, CancellationToken cancellationToken)
    {
        List<(IdentityKey Friend, IReadOnlyList<EndpointKey> Endpoints, AddressHints Hints)> friends = [];
        foreach (IdentityKey friend in _friends.AcceptedFriends())
        {
            if (_contacts.Get(friend) is { } contact)
            {
                friends.Add((friend, contact.Endpoints, new AddressHints(contact.Addresses, contact.Relay)));
            }
        }

        friends.AddRange(_sources.List().Where(s => friends.All(f => f.Friend != s.Identity)).Select(s => (s.Identity, s.Endpoints, s.Hints)));
        byte[] query = new HeadsQuery(running.Identity, everything ? null : [FeedName.Main.FeedId(running.Identity)]).ToBytes();
        await Task.WhenAll(friends.Select(f => LongRunning.TryAsync("asking a friend for own feeds", () => RestoreFromAsync(f.Friend, f.Endpoints, f.Hints), _logger, cancellationToken))).ConfigureAwait(false);

        async Task RestoreFromAsync(IdentityKey friend, IReadOnlyList<EndpointKey> endpoints, AddressHints hints)
        {
            foreach (EndpointKey endpoint in endpoints)
            {
                HeadsReply? reply = await RequestHeadsAsync(running, endpoint, query, running.Identity, friend, hints, cancellationToken).ConfigureAwait(false);
                if (reply is null)
                {
                    continue;
                }

                foreach (FeedHeads feed in reply.Feeds.Where(f => f.Name.Kind is FeedKind.Main or FeedKind.Audience or FeedKind.ChatOutbox).OrderBy(f => f.Name.Kind == FeedKind.Main ? 0 : 1))
                {
                    await SyncFeedAsync(running, running.Identity, feed.Name, feed.Heads, cancellationToken, endpoints).ConfigureAwait(false);
                }

                break;
            }
        }
    }

    /// <summary>The other own devices that hold and serve feeds (<c>full</c> and <c>node</c>), never this one.</summary>
    private IReadOnlyList<EndpointKey> OwnEndpoints(Running running) => [.. OwnDevicesWith(running, DeviceRole.Full, DeviceRole.Node).Select(d => d.Endpoint)];

    /// <summary>The other own devices with one of <paramref name="roles"/>, never this one, none revoked.</summary>
    private List<DeviceEntry> OwnDevicesWith(Running running, params ReadOnlySpan<DeviceRole> roles)
    {
        DeviceList devices;
        try
        {
            devices = _own.Current;
        }
        catch (InvalidOperationException)
        {
            return []; // locked meanwhile
        }

        List<DeviceEntry> with = [];
        foreach (DeviceEntry device in devices.Devices)
        {
            if (!device.IsRevoked && device.Endpoint != running.Network.LocalEndpoint && roles.Contains(device.Role))
            {
                with.Add(device);
            }
        }

        return with;
    }

    /// <summary>One <c>HEADS_QUERY</c>: the parsed reply, or <see langword="null"/> if the device couldn't answer.</summary>
    private async Task<HeadsReply?> RequestHeadsAsync(
        Running running, EndpointKey endpoint, byte[] query, IdentityKey owner, IdentityKey via, AddressHints? hints, CancellationToken cancellationToken)
    {
        ConcurrentDictionary<EndpointKey, byte>? unreachable = RoundUnreachable.Value;
        try
        {
            byte[] bytes;
            await _questions.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (unreachable?.ContainsKey(endpoint) == true)
                {
                    return null;
                }

                bytes = await running.Network.RequestAsync(endpoint, query, hints, QueryTimeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _questions.Release();
            }

            HeadsReply? reply = Message.TryParse(bytes, out JsonObject? message, out string? type, out _) && type == HeadsReply.Type
                && HeadsReply.TryRead(message, owner, out HeadsReply? parsed, out _) ? parsed : null;
            if (reply?.Seen is { } seen && _seen?.Report(endpoint, seen) is { } advertise)
            {
                await AdvertiseAsync(running, advertise, cancellationToken).ConfigureAwait(false);
            }

            return reply;
        }
        catch (NetworkException e)
        {
            unreachable?.TryAdd(endpoint, 0);
            LogUnreachable(_logger, via, e.Message);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Asks <paramref name="via"/>'s devices for <paramref name="owner"/>'s heads, and syncs what it answers.</summary>
    private async Task<bool> AskAsync(Running running, IdentityKey owner, IdentityKey via, CancellationToken cancellationToken, IReadOnlyList<string>? extraAddresses = null, EndpointKey? only = null)
    {
        IReadOnlyList<EndpointKey> endpoints;
        AddressHints? hints = null;
        if (via == running.Identity)
        {
            endpoints = OwnEndpoints(running);
        }
        else if (_contacts.Get(via) is { } contact)
        {
            // Their reading devices: a storage device holds only mirrors, read separately (ReadThroughStorageAsync).
            endpoints = [.. contact.Endpoints.Where(e => contact.Devices.FindByEndpoint(e)?.Role != DeviceRole.Storage)];
            hints = new AddressHints([.. contact.Addresses, .. extraAddresses ?? []], contact.Relay);
        }
        else if (via == owner && _sources.Get(owner) is { } source)
        {
            // A friend met again after a recovery: reached through their invite until their device list is known.
            endpoints = source.Endpoints;
            hints = source.Hints;
        }
        else
        {
            return false;
        }

        byte[] query = new HeadsQuery(owner, null).ToBytes();
        foreach (EndpointKey endpoint in endpoints.Where(e => only is null || e == only))
        {
            HeadsReply? reply = await RequestHeadsAsync(running, endpoint, query, owner, via, hints, cancellationToken).ConfigureAwait(false);
            if (reply is null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                continue;
            }

            running.Answered[owner] = Stopwatch.GetTimestamp();

            // Their main and audience feeds, and their chat outbox to this user (SPEC §7.4); never someone else's chat.
            // Main first: it carries their devices.json, which the other feeds are verified with.
            foreach (FeedHeads feed in reply.Feeds.Where(f => f.Name.Kind is FeedKind.Main or FeedKind.Audience || (f.Name.Kind == FeedKind.ChatOutbox && f.Name.Recipient == running.Identity))
                .OrderBy(f => f.Name.Kind == FeedKind.Main ? 0 : 1))
            {
                // The owner's own devices may tell their device list; nobody else may (see FeedSync's bootstrap).
                await SyncFeedAsync(running, owner, feed.Name, feed.Heads, cancellationToken, endpoints, ownerServed: via == owner).ConfigureAwait(false);
            }

            return true;
        }

        return false;
    }

    /// <summary>Mutual friends who may hold and share <paramref name="owner"/>'s feed.</summary>
    private IReadOnlyList<IdentityKey> MeshPeers(Running running, IdentityKey owner, FeedName feed)
    {
        return MeshRules.Peers(MeshRules.HeldAudience(running.Layout, owner, feed), owner, running.Identity, _friends.AcceptedFriends());
    }

    /// <summary>A friend's feeds held here (<c>main</c> and <c>aud-*</c>).</summary>
    private static List<FeedName> HeldFeeds(Running running, IdentityKey owner)
    {
        string directory = Path.Combine(running.Layout.Root, "feeds", "peers", owner.ToString());
        return Directory.Exists(directory)
            ? [.. Directory.EnumerateDirectories(directory).Select(d => FeedName.TryParse(Path.GetFileName(d), out FeedName? f) ? f : null).OfType<FeedName>()
                .Where(f => f.Kind is FeedKind.Main or FeedKind.Audience)]
            : [];
    }

    /// <summary>Every friend feed held here, their chat outboxes to this user included.</summary>
    private static IEnumerable<(IdentityKey Owner, FeedName Feed)> AllHeld(Running running)
    {
        return FolderFeeds.Received(running.Layout);
    }

    /// <summary>Grants every held friend feed for mesh serving.</summary>
    private async Task GrantHeldAsync(Running running, CancellationToken cancellationToken)
    {
        try
        {
            foreach ((IdentityKey owner, FeedName feed) in AllHeld(running).ToList())
            {
                await _access.GrantReceivedAsync(running.Network, running.Identity, owner, feed, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or NetworkException or OperationCanceledException)
        {
            // Locked meanwhile, or the folder moved under us: the next change grants again.
        }
    }

    /// <summary>
    /// Puts every held friend feed's files and batches in the blob store under that feed and grants it, so mutual friends
    /// can fetch through this device (the store is a cache, SPEC §4.2: it may have been cleared).
    /// </summary>
    private async Task SeedHeldAsync(Running running, CancellationToken cancellationToken)
    {
        try
        {
            foreach ((IdentityKey owner, FeedName feed) in AllHeld(running).ToList())
            {
                if (!FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _))
                {
                    continue;
                }

                LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, owner, feed, devices, null, cancellationToken).ConfigureAwait(false);
                List<(string, bool)> stored = [];
                foreach (FeedFile file in loaded.Files)
                {
                    string path = running.Layout.FileInFeed(owner, feed, file.Path);
                    if (loaded.Merge.Files.TryGetValue(file.Path, out MergedFile? m) && m.Version.PartSize is not null)
                    {
                        // A large file's parts are served only within the seeding window (SPEC §14); after it, never again.
                        if (_seeding.Hold(Path.GetRelativePath(running.Layout.Root, path), m.Version.Hash, running.SeedingFor))
                        {
                            stored.Add((path, true));
                        }
                    }
                    else
                    {
                        stored.Add((path, false));
                    }
                }

                string manifests = Path.Combine(running.Layout.FeedDirectory(owner, feed), ".manifest");
                stored.AddRange((Directory.Exists(manifests) ? Directory.EnumerateFiles(manifests, "*.json", SearchOption.AllDirectories) : [])
                    .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) is "batches" or "snapshots").Select(f => (f, false)));
                await SeedAsync(running, owner, feed, stored, cancellationToken).ConfigureAwait(false);
                if (feed.Kind == FeedKind.ChatOutbox)
                {
                    await _copier.CopyFromAsync(owner, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is IOException or NetworkException or InvalidOperationException)
        {
            LogSeedFailed(_logger, e);
        }
        catch (OperationCanceledException)
        {
            // Locked meanwhile.
        }
    }

    /// <summary>
    /// Takes the device list in <paramref name="owner"/>'s held <c>main</c> when it's newer than their contact's: the
    /// contact and the network's peers follow it (see <see cref="FriendService.UpdateDevicesAsync"/>), and so do the index
    /// and the grants.
    /// </summary>
    private async Task TakeDevicesAsync(Running running, IdentityKey owner, CancellationToken cancellationToken)
    {
        if (FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _)
            && await _friends.UpdateDevicesAsync(devices, cancellationToken).ConfigureAwait(false))
        {
            // What their revoked devices wrote too late leaves the index (SPEC §3.2).
            _indexer.QueueOwner(owner);
            // The friend's new device may read own feeds and held ones (SPEC §11.2).
            await _access.GrantAsync(running.Network, running.Identity, null, cancellationToken).ConfigureAwait(false);
            _ = Task.Run(() => GrantHeldAsync(running, running.Token), CancellationToken.None);
        }
    }

    /// <summary>
    /// None of <paramref name="friend"/>'s devices answered: asks mutual friends (the friend's audience members who are
    /// this user's friends, SPEC 1.3 §9.5) to introduce this device, then dials the friend at the addresses they see.
    /// At most once per <see cref="IntroductionPause"/> per friend, so an offline friend costs one question a while.
    /// </summary>
    private async Task<bool> IntroducedAsync(Running running, IdentityKey friend, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        if (_introductions is null || (_introduced.TryGetValue(friend, out DateTimeOffset last) && now - last < IntroductionPause))
        {
            return false;
        }

        _introduced[friend] = now;
        List<IdentityKey> introducers = [.. HeldFeeds(running, friend).SelectMany(f => MeshPeers(running, friend, f)).Distinct()];
        IReadOnlyList<string> addresses = introducers.Count == 0 ? [] : await _introductions.AskAsync(friend, introducers, cancellationToken).ConfigureAwait(false);
        return addresses.Count > 0 && await DialAsync(running, friend, addresses, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Dials <paramref name="friend"/>'s devices with <paramref name="addresses"/> as extra hints, again and again for
    /// <see cref="Introductions.DialFor"/>, while the other side dials this one (SPEC 1.3 §9.5): both routers then let the
    /// other in. Whatever answers is synced as usual. Returns whether a device answered.
    /// </summary>
    private async Task<bool> DialAsync(Running running, IdentityKey friend, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        DateTimeOffset until = _clock.GetUtcNow() + Introductions.DialFor;
        while (!cancellationToken.IsCancellationRequested)
        {
            // Each try is a fresh round: a device that didn't answer a moment ago may now.
            RoundUnreachable.Value = new ConcurrentDictionary<EndpointKey, byte>();
            if (await AskAsync(running, friend, friend, cancellationToken, addresses).ConfigureAwait(false))
            {
                return true;
            }

            if (_clock.GetUtcNow() >= until)
            {
                return false;
            }

            try
            {
                await Task.Delay(Introductions.DialEvery, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Advertises the addresses friends see this device at (SPEC 1.3 §9.5).</summary>
    private async Task AdvertiseAsync(Running running, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        try
        {
            await running.Network.SetExternalAddressesAsync(addresses, cancellationToken).ConfigureAwait(false);
            LogAdvertised(_logger, addresses.Count);
        }
        catch (NetworkException)
        {
            // The network is going away: the next run starts from nothing anyway.
        }
    }

    private async Task SeedAsync(Running running, IdentityKey owner, FeedName feed, IReadOnlyList<(string Path, bool Sequence)> files, CancellationToken cancellationToken)
    {
        Key32 feedId = feed.FeedId(owner);
        foreach ((string path, bool sequence) in files)
        {
            if (sequence)
            {
                await running.Network.AddChunkedAsync(path, feedId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await running.Network.AddFileAsync(path, feedId, cancellationToken).ConfigureAwait(false);
            }
        }

        await _access.GrantReceivedAsync(running.Network, running.Identity, owner, feed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings a feed up to <paramref name="heads"/>, one sync at a time per owner. Its large files follow by themselves, so
    /// neither this owner's other feeds nor whoever asked for the sync waits for them.
    /// </summary>
    /// <param name="running">The running state.</param>
    /// <param name="owner">The feed's owner.</param>
    /// <param name="feed">The feed.</param>
    /// <param name="heads">The heads to reach.</param>
    /// <param name="cancellationToken">Cancels the sync.</param>
    /// <param name="from">Devices that answered with these heads, so they hold the feed.</param>
    /// <param name="ownerServed">Whether <paramref name="from"/> are the owner's own devices (they may tell their device list).</param>
    /// <param name="source">A storage device's mirror to read through, decrypted, instead of asking who has the feed itself.</param>
    private Task SyncFeedAsync(
        Running running, IdentityKey owner, FeedName feed, IReadOnlyList<Head> heads, CancellationToken cancellationToken, IReadOnlyList<EndpointKey>? from = null, bool ownerServed = false,
        Encryption.MirrorSource? source = null)
    {
        return SyncGatedAsync(running, _small, owner, feed, source, async (network, room) =>
        {
            List<EndpointKey>? bootstrapFrom = owner == running.Identity ? null : [.. OwnEndpoints(running), .. ownerServed ? from ?? [] : []];
            bool full = false;
            await foreach (SyncResult portion in _sync.SmallAsync(
                network, running.Identity, owner, feed, _contacts.Get(owner)?.Devices, heads, running.Policy, room, Providers(running, owner, feed, from), bootstrapFrom, cancellationToken).ConfigureAwait(false))
            {
                full |= portion.Full;
                if (portion.Duplicate is string duplicate)
                {
                    LogDuplicate(_logger, feed.Name, duplicate);
                    DuplicateDetected?.Invoke(this, duplicate);
                    return;
                }

                await TakeInAsync(running, owner, feed, portion, cancellationToken).ConfigureAwait(false);
                if (portion.LargeWait && !running.Token.IsCancellationRequested)
                {
                    _ = running.Runs.RunAsync($"large/{owner}/{feed.Name}", async () =>
                    {
                        await SyncLargeAsync(running, owner, feed, from, source).ConfigureAwait(false);
                        return true;
                    });
                }
            }

            if (owner != running.Identity)
            {
                _quotas.Synced(owner, feed, full, _quotaBytes);
                await FollowAsync(running, owner, feed, cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    /// <summary>Fetches the large files a feed names and this device wants, one after the other.</summary>
    private Task SyncLargeAsync(Running running, IdentityKey owner, FeedName feed, IReadOnlyList<EndpointKey>? from, Encryption.MirrorSource? source)
    {
        return SyncGatedAsync(running, _large, owner, feed, source, async (network, room) =>
        {
            await foreach (SyncResult portion in _sync.LargeAsync(network, running.Identity, owner, feed, _contacts.Get(owner)?.Devices, running.Policy, room, Providers(running, owner, feed, from), running.Token).ConfigureAwait(false))
            {
                if (portion.Full)
                {
                    _quotas.Synced(owner, feed, full: true, _quotaBytes);
                }

                await TakeInAsync(running, owner, feed, portion, running.Token).ConfigureAwait(false);
            }
        }, running.Token);
    }

    /// <summary>
    /// Runs one sync of a feed when its owner's gate opens, within what the owner may still take here (SPEC §16: past a
    /// quota, fetching pauses and the user is told once). A failure is logged: the next sync tries again.
    /// </summary>
    private async Task SyncGatedAsync(
        Running running, Gates<IdentityKey> gates, IdentityKey owner, FeedName feed, Encryption.MirrorSource? source, Func<INetworkTransport, long, Task> sync, CancellationToken cancellationToken)
    {
        try
        {
            using IDisposable passage = await gates.EnterAsync(owner, cancellationToken).ConfigureAwait(false);
            long room = running.Token.IsCancellationRequested ? 0 : _quotas.Room(running.Layout, owner, feed, _quotaBytes, _quotaBatches);
            if (room <= 0)
            {
                return;
            }

            INetworkTransport? mirror = source is null ? null : running.Mirrors.Through(source, running.Network);
            try
            {
                await sync(mirror ?? running.Network, room).ConfigureAwait(false);
            }
            finally
            {
                if (mirror is not null)
                {
                    await mirror.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or NetworkException or UnauthorizedAccessException)
        {
            LogSyncFailed(_logger, owner, feed.Name, e);
        }
        catch (OperationCanceledException)
        {
            // Locked meanwhile.
        }
    }

    /// <summary>Who else may have <paramref name="owner"/>'s feed: mutual friends in its audience, own devices, and whoever just answered.</summary>
    private List<EndpointKey> Providers(Running running, IdentityKey owner, FeedName feed, IReadOnlyList<EndpointKey>? from)
    {
        return owner == running.Identity
            ? [.. from ?? []]
            : [.. MeshPeers(running, owner, feed).SelectMany(p => _contacts.Get(p)?.Endpoints ?? []), .. OwnEndpoints(running), .. from ?? []];
    }

    /// <summary>
    /// What follows when a portion of a feed is in the folder: the friend's device list, the index, the blob store and the
    /// grants. For own feeds it all follows through the writer's observers.
    /// </summary>
    private async Task TakeInAsync(Running running, IdentityKey owner, FeedName feed, SyncResult portion, CancellationToken cancellationToken)
    {
        if (owner == running.Identity)
        {
            return;
        }

        // Synced now: the held heads with the time, for the friend's "last synced".
        _quotas.Arrived(owner, portion.NewBatches);
        _indexer.RecordSynced(owner, feed, _clock.GetUtcNow());
        if (feed.Kind == FeedKind.Main)
        {
            await TakeDevicesAsync(running, owner, cancellationToken).ConfigureAwait(false);
        }

        if (!portion.Changed)
        {
            return;
        }

        _indexer.Queue(owner, feed);
        HashSet<string> closed = [.. portion.Sequences.Where(s => !_seeding.Hold(Path.GetRelativePath(running.Layout.Root, s.Path), s.Hash, running.SeedingFor)).Select(s => s.Path)];
        await SeedAsync(running, owner, feed, [.. portion.Stored.Where(s => !closed.Contains(s.Path))], cancellationToken).ConfigureAwait(false);
        await DropExpiredPartsAsync(running, cancellationToken).ConfigureAwait(false);
        if (feed.Kind == FeedKind.ChatOutbox)
        {
            // Comments and reactions on own posts arrive here (SPEC §6.4): copy them into the posts' feeds.
            await _copier.CopyFromAsync(owner, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Joins a friend's feed topic from its held <c>audience.json</c>, moving when the topic key changed.</summary>
    private async Task FollowAsync(Running running, IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        string path = running.Layout.FileInFeed(owner, feed, "audience.json");
        if (!File.Exists(path) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _))
        {
            return;
        }

        Key32 topic = GossipTopic.Id(feed.FeedId(owner), audience.TopicKey);
        string key = $"{owner}/{feed.Name}";
        lock (running.Topics)
        {
            if (running.Topics.TryGetValue(key, out (Key32 Topic, IdentityKey, FeedName) held) && held.Topic == topic)
            {
                return;
            }
        }

        Key32? previous = null;
        lock (running.Topics)
        {
            if (running.Topics.TryGetValue(key, out (Key32 Topic, IdentityKey, FeedName) held))
            {
                previous = held.Topic;
            }

            running.Topics[key] = (topic, owner, feed);
        }

        running.Joining[topic] = true;
        if (previous is Key32 old)
        {
            running.Joining.TryRemove(old, out _);
            await running.Network.LeaveTopicAsync(old, cancellationToken).ConfigureAwait(false);
        }

        // Bootstrap peers (SPEC §9.4): the owner's devices, then the known mesh peers (friends of this user in the audience).
        IEnumerable<EndpointKey> mesh = audience.Mesh
            ? MeshPeers(running, owner, feed).SelectMany(p => _contacts.Get(p)?.Endpoints ?? [])
            : [];
        await running.Network.JoinTopicAsync(topic, [.. (_contacts.Get(owner)?.Endpoints ?? []).Concat(mesh).Distinct()], cancellationToken).ConfigureAwait(false);
    }

    private Task WatchNetworkAsync(Running running, IAsyncEnumerable<NetworkEvent> events)
    {
        return LongRunning.FollowAsync("network events", events, item =>
        {
            switch (item)
            {
                case GossipReceived gossip:
                    OnGossip(running, gossip);
                    break;
                case GossipNeighbor { Up: true } neighbour:
                    OnNeighbour(running, neighbour.TopicId, neighbour.Endpoint);
                    break;
                case PeerConnected connected when _friends.FriendOf(connected.Endpoint) is IdentityKey friend:
                    _ = AskFriendAsync(running, friend);
                    break;
                case PeerConnected connected when OwnEndpoints(running).Contains(connected.Endpoint):
                    _ = AskOwnAsync(running);
                    break;
                case NetworkRestarted:
                    // Events may have been missed: ask everyone again (SPEC §9.4).
                    _ = Task.Run(() => SyncAllAsync(running, running.Token), CancellationToken.None);
                    break;
            }

            return Task.CompletedTask;
        }, _logger, running.Token);
    }

    /// <summary>A verified <c>HEAD_ANNOUNCE</c> on a followed topic, for that topic's feed only, starts a sync.</summary>
    private void OnGossip(Running running, GossipReceived gossip)
    {
        (Key32 Topic, IdentityKey Owner, FeedName Feed)? followed;
        lock (running.Topics)
        {
            followed = running.Topics.Values.Cast<(Key32 Topic, IdentityKey Owner, FeedName Feed)?>().FirstOrDefault(t => t!.Value.Topic == gossip.TopicId);
        }

        if (!HeadAnnounce.TryParse(gossip.Message.Span, out HeadAnnounce? announce, out _))
        {
            return;
        }

        if (announce.Head.Owner == running.Identity)
        {
            // Another own device's batch, announced on an own feed's topic (joined by the publisher): fetch it from them.
            FeedName? own = FolderFeeds.Own(running.Layout).FirstOrDefault(n => n.FeedId(running.Identity) == announce.Head.Feed);
            if (own is not null)
            {
                OnAnnounced(running, running.Identity, own, announce.Head);
            }

            return;
        }

        if (followed is not { } f || announce.Head.Owner != f.Owner || announce.Head.Feed != f.Feed.FeedId(f.Owner))
        {
            return;
        }

        OnAnnounced(running, f.Owner, f.Feed, announce.Head);
    }

    /// <summary>
    /// Syncs a feed up to an announced head. Everyone in a feed's topic may announce, as often as they like (THREAT_MODEL
    /// A7): while a sync runs, what's announced is collected for the next one, the newest head of each device.
    /// </summary>
    private void OnAnnounced(Running running, IdentityKey owner, FeedName feed, Head head)
    {
        string key = $"{owner}/{feed.Name}";
        bool listed = (owner == running.Identity ? OwnListed(head.Signer) : _contacts.Get(owner)?.Devices.FindBySigning(head.Signer)) is not null;
        lock (running.Announced)
        {
            Dictionary<SigningKey, Head> heads = running.Announced.TryGetValue(key, out Dictionary<SigningKey, Head>? known) ? known : running.Announced[key] = [];
            if (heads.TryGetValue(head.Signer, out Head? newest) ? newest.Seq >= head.Seq : !listed && heads.Count >= UnlistedSigners)
            {
                return;
            }

            heads[head.Signer] = head;
        }

        _ = RunAsync(running, $"announced/{key}", "syncing what was announced", ct =>
        {
            Head[] heads;
            lock (running.Announced)
            {
                heads = running.Announced.Remove(key, out Dictionary<SigningKey, Head>? announced) ? [.. announced.Values] : [];
            }

            return heads.Length == 0 ? Task.CompletedTask : SyncFeedAsync(running, owner, feed, heads, ct);
        });
    }

    private DeviceEntry? OwnListed(SigningKey signer)
    {
        try
        {
            return _own.Current.FindBySigning(signer);
        }
        catch (InvalidOperationException)
        {
            return null; // locked meanwhile
        }
    }

    private async Task AntiEntropyAsync(Running running, Task ready, CancellationToken cancellationToken)
    {
        await ready.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        await LongRunning.RepeatAsync("a sync round", async ct =>
        {
            // Looked at before the round: if the friend approved in the middle of it, one more follows soon.
            bool awaited = AwaitsAFriend();
            await SyncAllAsync(running, ct).ConfigureAwait(false);
            await _copier.CopyWaitingAsync(ct).ConfigureAwait(false);
            double jitter = (Random.Shared.NextDouble() * 2) - 1;
            TimeSpan wait = AntiEntropyInterval + (AntiEntropyJitter * jitter);
            TimeSpan soon = wait;
            TimeSpan elapsed = DateTimeOffset.UtcNow - started;

            // A device paired a moment ago may have asked before the other device published the list naming it: while
            // own chains are missing, it asks again soon, for a while (then the usual rounds and announcements).
            if (elapsed < _catchUpWindow && (awaited || MissesOwnChains(running)))
            {
                soon = CatchUpInterval;
            }
            else if (elapsed < ApprovalWindow && awaited)
            {
                soon = _approvalInterval;
            }

            wait = soon < wait ? soon : wait;
            return wait > TimeSpan.Zero ? wait : AntiEntropyInterval;
        }, _afterFailure, TimeProvider.System, _logger, cancellationToken).ConfigureAwait(false);
    }

    internal static List<Head> ReadHeads(string feedDirectory)
    {
        List<Head> heads = [];
        string manifests = Path.Combine(feedDirectory, ".manifest");
        foreach (string chain in Directory.Exists(manifests) ? Directory.EnumerateDirectories(manifests) : [])
        {
            string path = Path.Combine(chain, "head.json");
            if (File.Exists(path) && Head.TryParse(File.ReadAllBytes(path), out Head? head, out _))
            {
                heads.Add(head);
            }
        }

        return heads;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Friend} unreachable: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, IdentityKey friend, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Found {Friend}'s devices through {Mutual} and announced this device: {Outcome} {Detail}")]
    private static partial void LogAnnounced(ILogger logger, IdentityKey friend, IdentityKey mutual, Devices.AnnounceOutcome outcome, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "This device's keys are in use on another machine ({Feed}: {Detail}).")]
    private static partial void LogDuplicate(ILogger logger, string feed, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Seeding friends' feeds failed.")]
    private static partial void LogSeedFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Syncing {Owner}'s {Feed} failed.")]
    private static partial void LogSyncFailed(ILogger logger, IdentityKey owner, string feed, Exception exception);

    private sealed record Running(INetworkTransport Network, IdentityKey Identity, FolderLayout Layout, MediaPolicy InitialPolicy, CancellationTokenSource Stop)
    {
        /// <summary>The media policy (SPEC §14), replaced when the settings change.</summary>
        public MediaPolicy Policy { get; set; } = InitialPolicy;

        /// <summary>How long a received large file's parts are served (SPEC §14, <c>media.seeding_window_days</c>).</summary>
        public TimeSpan SeedingFor { get; set; } = TimeSpan.FromDays(14);

        /// <summary>Reads friends' feeds through their storage devices, and remembers what it read.</summary>
        public Encryption.MirrorReader Mirrors { get; } = new(Layout.Root);

        public Dictionary<string, (Key32 Topic, IdentityKey Owner, FeedName Feed)> Topics { get; } = new(StringComparer.Ordinal);

        /// <summary>Own feeds' audiences as their readers were last told of them, by feed name.</summary>
        public ConcurrentDictionary<string, AudienceDocument> Audiences { get; } = new(StringComparer.Ordinal);

        /// <summary>Friends' topics joined lately, with no neighbour in them yet.</summary>
        public ConcurrentDictionary<Key32, bool> Joining { get; } = new();

        /// <summary>Cancelled when syncing stops (usable even after that, unlike the source's).</summary>
        public CancellationToken Token { get; } = Stop.Token;

        /// <summary>What's being done now: each thing once at a time.</summary>
        public SharedRuns Runs { get; } = new();

        /// <summary>When someone last answered for a friend's feeds (<see cref="Stopwatch"/> time).</summary>
        public ConcurrentDictionary<IdentityKey, long> Answered { get; } = new();

        /// <summary>Heads announced and not synced yet: the newest of each device, by feed.</summary>
        public Dictionary<string, Dictionary<SigningKey, Head>> Announced { get; } = new(StringComparer.Ordinal);

        public Task? Events { get; set; }

        public Task? Rounds { get; set; }

        public Task? Seeding { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Advertising {Count} addresses friends see this device at.")]
    private static partial void LogAdvertised(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Through {Friend}'s storage device, {Feed}: {What}.")]
    private static partial void LogThroughStorage(ILogger logger, IdentityKey friend, string feed, string what);

    [LoggerMessage(Level = LogLevel.Information, Message = "Through {Friend}'s storage device, {Feed}: reading {Files} files up to {Heads} heads.")]
    private static partial void LogReadingThroughStorage(ILogger logger, IdentityKey friend, string feed, int files, int heads);

    [LoggerMessage(Level = LogLevel.Information, Message = "Through {Friend}'s storage device, {Feed}: no storage device answered with a mirror that verifies and opens ({Refusals}).")]
    private static partial void LogNoMirror(ILogger logger, IdentityKey friend, string feed, IReadOnlyList<string> refusals);

    [LoggerMessage(Level = LogLevel.Information, Message = "The seeding window passed for {Count} large files: their parts were dropped; the files stay.")]
    private static partial void LogPartsDropped(ILogger logger, int count);
}
