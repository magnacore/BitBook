// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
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
/// </summary>
/// <param name="options">The folder.</param>
/// <param name="own">The own device list.</param>
/// <param name="sync">The sync engine.</param>
/// <param name="writer">The single writer.</param>
/// <param name="router">Incoming messages.</param>
/// <param name="timings">How often it asks.</param>
/// <param name="logger">The log.</param>
/// <param name="disk">The free space on the folder's disk.</param>
public sealed partial class StorageNode(DaemonOptions options, OwnDevices own, FeedSync sync, FeedWriter writer, RequestRouter router, DaemonTimings timings, ILogger<StorageNode> logger, Media.IDiskSpace? disk = null) : IDisposable
{
    private readonly SemaphoreSlim _round = new(1, 1);
    private (INetworkTransport Network, IdentityKey Identity, CancellationTokenSource Stop, Task Loop)? _running;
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
    public async Task StartAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (!_subscribed)
        {
            _subscribed = true;
            writer.Subscribe(async (published, ct) =>
            {
                if (_running is { } running && published.Owner == running.Identity && published.Feed.Kind == FeedKind.Mirror)
                {
                    await ServeAsync(running.Network, running.Identity, published.Feed, ct).ConfigureAwait(false);
                }
            });
        }

        router.Register(HeadsQuery.Type, (from, _, _, message, ct) => AnswerAsync(from, message, ct));
        CancellationTokenSource stop = new();
        _running = (network, identity, stop, Task.Run(() => LoopAsync(network, identity, stop.Token), CancellationToken.None));
        await RefreshPeersAsync(network, identity, cancellationToken).ConfigureAwait(false);
        foreach (FeedName mirror in FolderFeeds.Mirrors(new FolderLayout(options.Folder, identity)))
        {
            await ServeAsync(network, identity, mirror, cancellationToken).ConfigureAwait(false);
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

        await FetchRoundAsync(running.Network, running.Identity, cancellationToken).ConfigureAwait(false);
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
    public async Task<int> FetchRoundAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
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
                    byte[] answer = await network.RequestAsync(device.Endpoint, query, null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                    reply = Message.TryParse(answer, out JsonObject? message, out string? type, out _) && type == HeadsReply.Type
                        && HeadsReply.TryRead(message, identity, out HeadsReply? parsed, out _) ? parsed : null;
                }
                catch (NetworkException)
                {
                    continue;
                }

                // Only mirror feeds are ever taken, whatever is answered: a storage device holds no plaintext (SPEC §11.4).
                foreach (FeedHeads feed in reply?.Feeds.Where(f => f.Name.Kind == FeedKind.Mirror) ?? [])
                {
                    SyncResult result = await sync.SyncAsync(network, identity, identity, feed.Name, devices, feed.Heads, policy, cancellationToken, [device.Endpoint]).ConfigureAwait(false);
                    batches += result.NewBatches;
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

    /// <summary>What the mirrors held here take, in bytes.</summary>
    private long Held(IdentityKey identity)
    {
        FolderLayout layout = new(options.Folder, identity);
        return FolderFeeds.Mirrors(layout).Sum(mirror => new DirectoryInfo(layout.FeedDirectory(identity, mirror)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));
    }

    /// <summary>
    /// Answers a <c>HEADS_QUERY</c> for the owner's mirror feeds: each one to the endpoints in its <c>readers.json</c> and
    /// to the owner's reading devices. Everything else, and everyone else, gets nothing.
    /// </summary>
    private Task<byte[]?> AnswerAsync(EndpointKey from, JsonObject message, CancellationToken cancellationToken)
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
        return Task.FromResult<byte[]?>(SyncService.FittingReply(allowed));
    }

    /// <summary>Adds a mirror's files to the blob store and grants it to its readers.</summary>
    private async Task ServeAsync(INetworkTransport network, IdentityKey identity, FeedName mirror, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(options.Folder, identity);
        Key32 feedId = mirror.FeedId(identity);
        string directory = layout.FeedDirectory(identity, mirror);
        try
        {
            foreach (string file in Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) : [])
            {
                await network.AddFileAsync(file, feedId, cancellationToken).ConfigureAwait(false);
            }

            DeviceList devices = own.Current;
            List<EndpointKey> readers = [.. Readers(layout, identity, mirror), .. devices.Devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)];
            await network.SetFeedAccessAsync(feedId, [.. readers.Distinct()], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NetworkException or IOException)
        {
            LogServeFailed(logger, mirror.Name, e);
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

    private Task LoopAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        return LongRunning.RepeatAsync("fetching mirrors", async ct =>
        {
            try
            {
                await FetchRoundAsync(network, identity, ct).ConfigureAwait(false);
            }
            finally
            {
                RoundDone?.Invoke(this, EventArgs.Empty);
            }

            return timings.StorageFetchInterval;
        }, timings.StorageFetchInterval, TimeProvider.System, logger, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mirror {Mirror}: {Problem}")]
    private static partial void LogProblem(ILogger logger, string mirror, string problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} encrypted copies don't fit: this device reached storage.disk_cap_gb, or its disk is nearly full. They wait until there's room.")]
    private static partial void LogFull(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Serving {What} failed.")]
    private static partial void LogServeFailed(ILogger logger, string what, Exception exception);
}
