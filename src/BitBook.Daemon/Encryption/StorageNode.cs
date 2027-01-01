// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Threading.Channels;
using BitBook.Core;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Messaging;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Sync;
using BitBook.Net;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// What a <c>storage</c> device does (SPEC §11.2, §11.4, §12.4, TODO 5.1d): it holds only its owner's mirror feeds,
/// fetched from the owner's own devices with the ordinary sync engine and verified the same way, and serves each one
/// only to the endpoints its <c>readers.json</c> names (and the owner's reading devices). It never receives a plaintext
/// feed, holds no epoch key (it isn't a recipient), and runs none of the services that read content.
/// <para>
/// Finding each other (TODO 5.10a): it publishes where it is in a chain of its own in <c>main</c>, holding nothing but its
/// presence (SPEC §3.2, §10.3), and serves that to the owner's reading devices, whose <c>main</c> carries it to friends.
/// It finds the owner's devices where their own queries came from (<see cref="OwnSightings"/>), and fetches as soon as
/// one asks: that's how an owner's device says there's something new.
/// </para>
/// </summary>
/// <param name="options">The folder.</param>
/// <param name="own">The own device list.</param>
/// <param name="sync">The sync engine.</param>
/// <param name="writer">The single writer.</param>
/// <param name="router">Incoming messages.</param>
/// <param name="timings">How often it asks.</param>
/// <param name="logger">The log.</param>
/// <param name="sightings">Where the owner's devices were seen.</param>
/// <param name="disk">The free space on the folder's disk.</param>
public sealed partial class StorageNode(
    DaemonOptions options, OwnDevices own, FeedSync sync, FeedWriter writer, RequestRouter router, DaemonTimings timings, ILogger<StorageNode> logger, OwnSightings sightings, Media.IDiskSpace? disk = null) : IDisposable
{
    private readonly SemaphoreSlim _round = new(1, 1);

    /// <summary>Holds a mark while one of the owner's devices asked since the last round began.</summary>
    private readonly Channel<bool> _asked = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private (INetworkTransport Network, IdentityKey Identity, Uri? Relay, CancellationTokenSource Stop, Task Loop)? _running;

    /// <summary>The files that never change and are in the blob store since this run began.</summary>
    private readonly ConcurrentDictionary<string, bool> _served = new(StringComparer.Ordinal);
    private bool _subscribed;
    private long _limit = long.MaxValue;
    private int _waiting;

    /// <summary>How many encrypted copies didn't fit in the last round (TODO 5.10a): they wait for room.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>A round of fetching finished (tests wait for it).</summary>
    public event EventHandler? RoundDone;

    /// <summary>The most this device holds, in bytes (<c>storage.disk_cap_gb</c>); from the next round on.</summary>
    public void Limit(long bytes) => Volatile.Write(ref _limit, bytes);

    /// <summary>Starts serving and fetching.</summary>
    /// <param name="network">The network.</param>
    /// <param name="identity">The owner.</param>
    /// <param name="relay">This device's relay, where the owner's devices may be too: a relayed connection tells no address.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    public async Task StartAsync(INetworkTransport network, IdentityKey identity, Uri? relay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (!_subscribed)
        {
            _subscribed = true;
            writer.Subscribe(async (published, ct) =>
            {
                if (_running is { } running && published.Owner == running.Identity && published.Feed.Kind is FeedKind.Mirror or FeedKind.Main)
                {
                    await DropAsync(running.Network, published.Released, ct).ConfigureAwait(false);
                    await ServeAsync(running.Network, running.Identity, published.Feed, ct).ConfigureAwait(false);
                }
            });

            // A device added or revoked: who may read this device's presence follows (a mirror's readers.json says its own).
            own.Changed += (_, _) =>
            {
                if (_running is { } running)
                {
                    _ = Task.Run(() => ServeAsync(running.Network, running.Identity, FeedName.Main, running.Stop.Token), CancellationToken.None);
                }
            };
        }

        _served.Clear();
        router.Register(HeadsQuery.Type, (from, _, seenAt, message, ct) => AnswerAsync(from, seenAt, message, ct));
        CancellationTokenSource stop = new();
        _running = (network, identity, relay, stop, Task.Run(() => LoopAsync(network, identity, relay, stop.Token), CancellationToken.None));
        await RefreshPeersAsync(network, identity, cancellationToken).ConfigureAwait(false);
        foreach (FeedName feed in FolderFeeds.Mirrors(new FolderLayout(options.Folder, identity)).Append(FeedName.Main))
        {
            await ServeAsync(network, identity, feed, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _running?.Stop.Cancel();
        _round.Dispose();
    }

    /// <summary>A fetch round now, outside the interval (false while not running).</summary>
    public async Task<bool> FetchNowAsync(CancellationToken cancellationToken)
    {
        if (_running is not { } running)
        {
            return false;
        }

        await FetchRoundAsync(running.Network, running.Identity, running.Relay, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Stops.</summary>
    public async Task StopAsync()
    {
        if (_running is { } running)
        {
            _running = null;
            await running.Stop.CancelAsync().ConfigureAwait(false);
            await running.Loop.ConfigureAwait(false);
            running.Stop.Dispose();
        }
    }

    /// <summary>One round: asks each own reading device for the mirror heads, and syncs every mirror it answers.</summary>
    private async Task<int> FetchRoundAsync(INetworkTransport network, IdentityKey identity, Uri? relay, CancellationToken cancellationToken)
    {
        await _round.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DeviceList devices = own.Current;
            int batches = 0;
            byte[] query = new HeadsQuery(identity, null).ToBytes();
            SpaceBudget budget = new(Volatile.Read(ref _limit), Held(identity), disk is null ? null : () => disk.FreeBytes(options.Folder));
            MediaPolicy policy = new(long.MaxValue, long.MaxValue, _ => true) { TakesCopy = budget.TryTake };
            foreach (DeviceEntry device in devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node && d.Endpoint != network.LocalEndpoint))
            {
                HeadsReply? reply;
                try
                {
                    // Where it was seen, for the question and for the files after it.
                    IReadOnlyList<string> seen = sightings.Of(device.Endpoint);
                    if (seen.Count > 0 || relay is not null)
                    {
                        await network.AddAddressHintsAsync(device.Endpoint, new AddressHints(seen, relay), cancellationToken).ConfigureAwait(false);
                    }

                    byte[] answer = await network.RequestAsync(device.Endpoint, query, null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    reply = Message.TryParse(answer, out JsonObject? message, out string? type, out _) && type == HeadsReply.Type
                        && HeadsReply.TryRead(message, identity, out HeadsReply? parsed, out _) ? parsed : null;
                }
                catch (NetworkException)
                {
                    continue;
                }

                // Only mirror feeds are ever taken, whatever is answered: a storage device holds no plaintext (SPEC §11.4).
                List<FeedHeads> mirrors = [.. reply?.Feeds.Where(f => f.Name.Kind == FeedKind.Mirror) ?? []];
                await LearnNewPrimaryAsync(network, identity, mirrors, device.Endpoint, cancellationToken).ConfigureAwait(false);
                foreach (FeedHeads feed in mirrors)
                {
                    SyncResult result = await sync.SyncAsync(network, identity, identity, feed.Name, own.Current, feed.Heads, policy, cancellationToken, [device.Endpoint]).ConfigureAwait(false);
                    batches += result.NewBatches;
                    FollowDeviceList(identity, feed.Name);

                    // Copies that had waited for room come without a new batch.
                    await ServeAsync(network, identity, feed.Name, cancellationToken).ConfigureAwait(false);
                    foreach (string problem in result.Problems)
                    {
                        LogProblem(logger, feed.Name.Name, problem);
                    }
                }
            }

            if (Interlocked.Exchange(ref _waiting, budget.Refused) == 0 && budget.Refused > 0)
            {
                LogFull(logger, budget.Refused);
            }

            await RefreshPeersAsync(network, identity, cancellationToken).ConfigureAwait(false);
            return batches;
        }
        finally
        {
            _round.Release();
        }
    }

    /// <summary>
    /// Takes over the owner's device list from a mirror, if it's a newer one (TODO 5.44): who's been paired may ask here,
    /// and who's been revoked no longer may.
    /// </summary>
    private void FollowDeviceList(IdentityKey identity, FeedName mirror)
    {
        string path = new FolderLayout(options.Folder, identity).FileInFeed(identity, mirror, "devices.json");
        if (File.Exists(path) && DeviceList.TryParse(File.ReadAllBytes(path), out DeviceList? list, out _) && list.Identity == identity)
        {
            own.KeepLocalCopy(list);
        }
    }

    /// <summary>
    /// A mirror written by a device that isn't a primary in the list held here: its owner may have made it one since. The
    /// mirror's own chain carries the list that says so, but that chain is refused by the old one, so the list is read on
    /// its own first. It proves itself (the identity key signed it), and only a valid successor is taken (SPEC §3.2).
    /// </summary>
    private async Task LearnNewPrimaryAsync(INetworkTransport network, IdentityKey identity, List<FeedHeads> mirrors, EndpointKey from, CancellationToken cancellationToken)
    {
        foreach (FeedHeads mirror in mirrors)
        {
            DeviceList devices = own.Current;
            List<Head> unknown = [.. mirror.Heads.Where(h => !devices.Devices.Any(d => d.Signing == h.Signer && (d.Endpoint == devices.Primary || devices.FormerPrimaries.Contains(d.Endpoint))))];
            if (unknown.Count > 0
                && await FeedSync.BootstrapDevicesAsync(network, [from], identity, mirror.Name.FeedId(identity), unknown, cancellationToken).ConfigureAwait(false) is { } list)
            {
                own.KeepLocalCopy(list);
            }
        }
    }

    /// <summary>What the mirrors held here take, in bytes.</summary>
    private long Held(IdentityKey identity)
    {
        FolderLayout layout = new(options.Folder, identity);
        return FolderFeeds.Mirrors(layout).Sum(mirror => new DirectoryInfo(layout.FeedDirectory(identity, mirror)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
    }

    /// <summary>
    /// Answers a <c>HEADS_QUERY</c> for the owner's mirror feeds: each one to the endpoints in its <c>readers.json</c> and
    /// to the owner's reading devices, which also get this device's own chain in <c>main</c> (its presence). Everything
    /// else, and everyone else, gets nothing. One of the owner's devices asking is where it can be found, and a reason to
    /// fetch now: it asks when it has something new.
    /// </summary>
    private Task<byte[]?> AnswerAsync(EndpointKey from, string? seenAt, JsonObject message, CancellationToken cancellationToken)
    {
        if (_running is not { } running || !HeadsQuery.TryRead(message, out HeadsQuery? query, out string? error))
        {
            return Task.FromResult<byte[]?>(Message.Error(ErrorCodes.BadRequest, "bad query"));
        }

        _ = error;
        if (query.Owner != running.Identity)
        {
            return Task.FromResult<byte[]?>(SyncService.FittingReply([]));
        }

        FolderLayout layout = new(options.Folder, running.Identity);
        bool ownReader = own.Current.FindByEndpoint(from) is { IsRevoked: false, Role: DeviceRole.Full or DeviceRole.Node };
        List<FeedHeads> allowed = [.. SyncService.MirrorHeads(layout, running.Identity, query.Feeds).Where(f => ownReader || Readers(layout, running.Identity, f.Name).Contains(from))];
        if (ownReader)
        {
            Key32 main = FeedName.Main.FeedId(running.Identity);
            if (query.Feeds is null || query.Feeds.Contains(main))
            {
                allowed.Add(new FeedHeads(FeedName.Main, main, SyncService.ReadHeads(layout.FeedDirectory(running.Identity, FeedName.Main))));
            }

            sightings.Note(from, seenAt);
            _asked.Writer.TryWrite(true);
        }

        return Task.FromResult<byte[]?>(SyncService.FittingReply(allowed, seen: seenAt));
    }

    /// <summary>Lets the blob store forget what was removed from a mirror, above all the copied parts of large files (SPEC §6.8).</summary>
    private async Task DropAsync(INetworkTransport network, IReadOnlyList<HashValue> released, CancellationToken cancellationToken)
    {
        try
        {
            if (released.Count > 0)
            {
                await network.DropAsync(released, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (NetworkException e)
        {
            LogServeFailed(logger, "removed copies", e);
        }
    }

    /// <summary>
    /// Adds a mirror's files, or this device's presence in <c>main</c>, to the blob store and grants it to its readers. A
    /// file that never changes is added once in a run: a mirror may hold many thousands.
    /// </summary>
    private async Task ServeAsync(INetworkTransport network, IdentityKey identity, FeedName feed, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(options.Folder, identity);
        Key32 feedId = feed.FeedId(identity);
        string directory = layout.FeedDirectory(identity, feed);
        try
        {
            foreach (string file in Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) : [])
            {
                string path = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
                bool fixedContent = path.StartsWith("c/", StringComparison.Ordinal) || path.StartsWith("index/", StringComparison.Ordinal) || path.Contains("/batches/", StringComparison.Ordinal);
                if (fixedContent && _served.ContainsKey(file))
                {
                    continue;
                }

                // Over 256 MiB, readers ask for its hash sequence (SPEC §6.8).
                _ = new FileInfo(file).Length > Limits.RawBlobMaxBytes
                    ? await network.AddChunkedAsync(file, feedId, cancellationToken).ConfigureAwait(false)
                    : await network.AddFileAsync(file, feedId, cancellationToken).ConfigureAwait(false);
                if (fixedContent)
                {
                    _served.TryAdd(file, true);
                }
            }

            DeviceList devices = own.Current;
            List<EndpointKey> readers = [.. Readers(layout, identity, feed), .. devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)];
            await network.SetFeedAccessAsync(feedId, [.. readers.Distinct()], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NetworkException or IOException)
        {
            LogServeFailed(logger, feed.Name, e);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// Who may connect: the owner's devices, and every reader of a held mirror (as peers: blobs only through grants).
    /// </summary>
    private async Task RefreshPeersAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(options.Folder, identity);
        DeviceList devices = own.Current;
        List<Peer> peers = [.. devices.Devices.Where(d => !d.IsRevoked && d.Endpoint != network.LocalEndpoint)
            .Select(d => new Peer(d.Endpoint, d.Role is DeviceRole.Full or DeviceRole.Node ? PeerKind.OwnDevice : PeerKind.Peer))];
        HashSet<EndpointKey> listed = [.. peers.Select(p => p.Endpoint)];
        foreach (FeedName mirror in FolderFeeds.Mirrors(layout))
        {
            peers.AddRange(Readers(layout, identity, mirror).Where(listed.Add).Select(e => new Peer(e, PeerKind.Peer)));
        }

        try
        {
            await network.SetPeersAsync(peers, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException e)
        {
            LogServeFailed(logger, "peers", e);
        }
    }

    private static IReadOnlyList<EndpointKey> Readers(FolderLayout layout, IdentityKey identity, FeedName mirror)
    {
        string path = layout.FileInFeed(identity, mirror, "readers.json");
        return File.Exists(path) && ReadersDocument.TryParse(File.ReadAllBytes(path), out ReadersDocument? readers, out _) && readers.Feed == mirror.Name ? readers.Endpoints : [];
    }

    private Task LoopAsync(INetworkTransport network, IdentityKey identity, Uri? relay, CancellationToken cancellationToken)
    {
        return LongRunning.RepeatAsync("fetching mirrors", async ct =>
        {
            // Asked from here on: another round.
            _asked.Reader.TryRead(out _);
            try
            {
                await FetchRoundAsync(network, identity, relay, ct).ConfigureAwait(false);
            }
            finally
            {
                RoundDone?.Invoke(this, EventArgs.Empty);
            }

            using CancellationTokenSource pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pause.CancelAfter(timings.StorageFetchInterval);
            try
            {
                await _asked.Reader.WaitToReadAsync(pause.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Nobody asked: time for the usual round.
            }

            return TimeSpan.Zero;
        }, timings.StorageFetchInterval, TimeProvider.System, logger, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mirror {Mirror}: {Problem}")]
    private static partial void LogProblem(ILogger logger, string mirror, string problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} encrypted copies don't fit: this device reached storage.disk_cap_gb, or its disk is nearly full. They wait until there's room.")]
    private static partial void LogFull(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Serving {What} failed.")]
    private static partial void LogServeFailed(ILogger logger, string what, Exception exception);
}
