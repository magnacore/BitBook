// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using BitBook.Core.Encodings;
using BitBook.Core.Settings;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using V1 = BitBook.Contracts.Sidecar.V1;

namespace BitBook.Net.Sidecar;

/// <summary>
/// <see cref="INetworkTransport"/> over the Rust sidecar (ADR-0002, ADR-0014), with its supervisor: it launches the
/// sidecar, checks the version handshake and health, restarts it with backoff when it crashes or hangs, and replays
/// the remembered configuration (peers, grants, hints, relays, mDNS, topics) into every new sidecar, which starts
/// with everything denied. A version mismatch stops it for good.
/// </summary>
public sealed partial class SidecarTransport : INetworkTransport
{
    private const int ReplayChunk = 10_000;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);

    private readonly ISidecarLauncher _launcher;
    private readonly bool _ownsLauncher;
    private readonly ILogger<SidecarTransport> _logger;
    private readonly SupervisorOptions _supervisor;
    private readonly EventHub _events = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WantedState _wanted = new();
    private TaskCompletionSource<Live> _ready = NewReady();
    private Live? _live;
    private NetworkOptions? _options;
    private EndpointKey? _local;
    private IncomingRequestHandler? _handler;
    private Task? _supervision;
    private int _restarts;
    private int _disposed;

    /// <summary>Creates the transport. Nothing starts until <see cref="StartAsync"/>.</summary>
    /// <param name="launcher">Starts sidecars.</param>
    /// <param name="logger">Logging.</param>
    /// <param name="supervisor">Supervision timing (defaults if null).</param>
    /// <param name="ownsLauncher">Dispose the launcher (if it's disposable) with the transport: it may hold a key copy.</param>
    public SidecarTransport(ISidecarLauncher launcher, ILogger<SidecarTransport> logger, SupervisorOptions? supervisor = null, bool ownsLauncher = false)
    {
        _ownsLauncher = ownsLauncher;
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _supervisor = supervisor ?? SupervisorOptions.Default;
    }

    /// <inheritdoc />
    public EndpointKey LocalEndpoint => _local ?? throw new NetworkException(NetworkErrorKind.NotRunning, "the network isn't started");

    /// <summary>How many times the sidecar was restarted.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <summary>The running sidecar, for tests (crash injection).</summary>
    internal ISidecarInstance? CurrentInstance => _live?.Instance;

    /// <inheritdoc />
    public async Task StartAsync(NetworkOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Interlocked.CompareExchange(ref _options, options, null) is not null)
        {
            throw new InvalidOperationException("The network was already started.");
        }

        Live live = await BringUpAsync(cancellationToken).ConfigureAwait(false);
        _supervision = Task.Run(() => SuperviseAsync(live, _lifetime.Token), CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<NetworkAddresses> GetAddressesAsync(CancellationToken cancellationToken)
    {
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        return ProtoMapping.Addresses(await Call(live.Instance.Client.GetAddressesAsync(new V1.GetAddressesRequest(), cancellationToken: cancellationToken)).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public Task SetPeersAsync(IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peers);
        List<Peer> copy = [.. peers];
        return ConfigureAsync(state => state.Peers = copy, (client, ct) => ApplyPeers(client, copy, ct), cancellationToken);
    }

    /// <inheritdoc />
    public Task SetFeedAccessAsync(Key32 feedId, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readers);
        List<EndpointKey> copy = [.. readers];
        return ConfigureAsync(
            state =>
            {
                if (copy.Count == 0)
                {
                    state.FeedReaders.Remove(feedId);
                }
                else
                {
                    state.FeedReaders[feedId] = copy;
                }
            },
            (client, ct) => ApplyFeedAccess(client, feedId, copy, ct),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task UpdateFeedBlobsAsync(Key32 feedId, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        List<HashValue> added = [.. add];
        List<HashValue> removed = [.. remove];
        return ConfigureAsync(state => state.UpdateBlobs(feedId, added, removed), (client, ct) => ApplyFeedBlobs(client, feedId, added, removed, ct), cancellationToken);
    }

    /// <inheritdoc />
    public Task AddAddressHintsAsync(EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hints);
        return ConfigureAsync(state => state.Hints[endpoint] = hints, (client, ct) => ApplyHints(client, endpoint, hints, ct), cancellationToken);
    }

    /// <inheritdoc />
    public Task SetRelaysAsync(IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(relays);
        List<Uri> copy = [.. relays];
        return ConfigureAsync(state => state.Relays = copy, (client, ct) => ApplyRelays(client, copy, ct), cancellationToken);
    }

    /// <inheritdoc />
    public Task SetMdnsAsync(MdnsMode mode, IReadOnlyCollection<string> trustedFingerprints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trustedFingerprints);
        List<string> copy = [.. trustedFingerprints];
        return ConfigureAsync(state => state.Mdns = (mode, copy), (client, ct) => ApplyMdns(client, mode, copy, ct), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PeerConnection>> GetConnectionsAsync(CancellationToken cancellationToken)
    {
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.GetConnectionsResponse response = await Call(live.Instance.Client.GetConnectionsAsync(new V1.GetConnectionsRequest(), cancellationToken: cancellationToken)).ConfigureAwait(false);
        return [.. response.Connections.Select(c => new PeerConnection(
            ProtoMapping.Endpoint(c.EndpointId), ProtoMapping.Connection(c.Type), c.RttMs == 0 ? null : TimeSpan.FromMilliseconds(c.RttMs)))];
    }

    /// <inheritdoc />
    public async Task<byte[]> RequestAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        return (await ExchangeAsync(endpoint, message, hints, timeout, cancellationToken).ConfigureAwait(false)).Message;
    }

    /// <inheritdoc />
    public async Task SetExternalAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.SetExternalAddressesRequest request = new();
        request.Addresses.AddRange(addresses);
        await Call(live.Instance.Client.SetExternalAddressesAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<NetworkReply> ExchangeAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.OutgoingRequest request = new()
        {
            EndpointId = ProtoMapping.Bytes(endpoint),
            Message = Google.Protobuf.ByteString.CopyFrom(message.Span),
            TimeoutMs = checked((uint)Math.Max(1, timeout.TotalMilliseconds)),
        };
        if (hints is not null)
        {
            request.Direct.AddRange(hints.Direct);
            request.Relay = hints.Relay is null ? string.Empty : ProtoMapping.RelayText(hints.Relay);
        }

        DateTime deadline = DateTime.UtcNow + timeout + TimeSpan.FromSeconds(5);
        V1.RequestReply reply = await Call(live.Instance.Client.RequestAsync(request, deadline: deadline, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return new NetworkReply(reply.Message.ToByteArray(), reply.SeenAt.Length == 0 ? null : reply.SeenAt);
    }

    /// <inheritdoc />
    public void SetRequestHandler(IncomingRequestHandler handler)
    {
        Volatile.Write(ref _handler, handler ?? throw new ArgumentNullException(nameof(handler)));
    }

    /// <inheritdoc />
    public async Task<AddedBlob> AddFileAsync(string path, Key32? feedId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.AddFileRequest request = new() { Path = Path.GetFullPath(path) };
        if (feedId is Key32 feed)
        {
            request.FeedId = ProtoMapping.Bytes(feed);
        }

        AddedBlob added = ProtoMapping.Added(await Call(live.Instance.Client.AddFileAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false));
        await RememberGrantAsync(feedId, added.Hash, cancellationToken).ConfigureAwait(false);
        return added;
    }

    /// <inheritdoc />
    public async Task<AddedBlob> AddChunkedAsync(string path, Key32? feedId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.AddChunkedRequest request = new() { Path = Path.GetFullPath(path), PartSize = (ulong)Core.Limits.PartSizeBytes };
        if (feedId is Key32 feed)
        {
            request.FeedId = ProtoMapping.Bytes(feed);
        }

        AddedBlob added = ProtoMapping.Added(await Call(live.Instance.Client.AddChunkedAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false));
        await RememberGrantAsync(feedId, added.Hash, cancellationToken).ConfigureAwait(false);
        return added;
    }

    /// <inheritdoc />
    public async Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using AsyncServerStreamingCall<V1.FetchProgress> call = live.Instance.Client.Fetch(ProtoMapping.Fetch(request), cancellationToken: cancellationToken);
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                V1.FetchProgress item = call.ResponseStream.Current;
                if (item.KindCase == V1.FetchProgress.KindOneofCase.Done)
                {
                    return new FetchResult(item.Done.Path, checked((long)item.Done.Size));
                }

                if (item.KindCase == V1.FetchProgress.KindOneofCase.Status && progress is not null)
                {
                    V1.FetchStatus status = item.Status;
                    progress.Report(new FetchProgress(checked((long)status.BytesDone), checked((long)status.BytesTotal), status.Provider.Length == 0 ? null : ProtoMapping.Endpoint(status.Provider)));
                }
            }
        }
        catch (RpcException e)
        {
            throw ProtoMapping.Error(e);
        }

        throw new NetworkException(NetworkErrorKind.Internal, "the fetch ended without a result");
    }

    /// <inheritdoc />
    public async Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, TransportLimits.FetchBytesMax);
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.FetchBytesRequest request = new() { Hash = ProtoMapping.Bytes(hash), Limit = (uint)limit };
        request.Providers.AddRange(providers.Select(ProtoMapping.Bytes));
        return (await Call(live.Instance.Client.FetchBytesAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false)).Data.ToByteArray();
    }

    /// <inheritdoc />
    public async Task DropAsync(IReadOnlyCollection<HashValue> hashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        List<HashValue> dropped = [.. hashes];
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _wanted.Forget(dropped);
        }
        finally
        {
            _gate.Release();
        }

        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.DropRequest request = new();
        request.Hashes.AddRange(dropped.Select(ProtoMapping.Bytes));
        await Call(live.Instance.Client.DropAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HashValue>> ListBlobsAsync(CancellationToken cancellationToken)
    {
        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        List<HashValue> kept = [];
        using AsyncServerStreamingCall<V1.KeptBlobs> call = live.Instance.Client.ListBlobs(new V1.ListBlobsRequest(), cancellationToken: cancellationToken);
        try
        {
            await foreach (V1.KeptBlobs some in call.ResponseStream.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                kept.AddRange(some.Hashes.Select(h => new HashValue(new Key32(h.Span))));
            }
        }
        catch (RpcException e)
        {
            throw ProtoMapping.Error(e);
        }

        return kept;
    }

    /// <inheritdoc />
    public Task JoinTopicAsync(Key32 topicId, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        List<EndpointKey> copy = [.. bootstrap];
        return ConfigureAsync(
            state => state.Topics[topicId] = [.. state.Topics.GetValueOrDefault(topicId, []).Union(copy)],
            (client, ct) => ApplyJoin(client, topicId, copy, ct),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task LeaveTopicAsync(Key32 topicId, CancellationToken cancellationToken)
    {
        return ConfigureAsync(
            state => state.Topics.Remove(topicId),
            (client, ct) => Call(client.LeaveTopicAsync(new V1.LeaveTopicRequest { TopicId = ProtoMapping.Bytes(topicId) }, cancellationToken: ct)),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task BroadcastAsync(Key32 topicId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (message.Length > Core.Limits.GossipMessageBytes)
        {
            throw new NetworkException(NetworkErrorKind.TooLarge, "a gossip message is at most 4 KiB (SPEC §16)");
        }

        Live live = await ReadyAsync(cancellationToken).ConfigureAwait(false);
        V1.BroadcastRequest request = new() { TopicId = ProtoMapping.Bytes(topicId), Message = Google.Protobuf.ByteString.CopyFrom(message.Span) };
        await Call(live.Instance.Client.BroadcastAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken)
    {
        return _events.SubscribeAsync(cancellationToken);
    }

    /// <summary>
    /// Stops supervising, asks the sidecar to shut down, and waits for it to exit. Later calls fail with
    /// <see cref="NetworkErrorKind.NotRunning"/>. Safe to call more than once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        // Callers waiting for (or holding) the old sidecar get NotRunning from now on.
        TaskCompletionSource<Live> stopped = NewReady();
        stopped.SetException(new NetworkException(NetworkErrorKind.NotRunning, "the network was stopped"));
        Volatile.Write(ref _ready, stopped);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_supervision is not null)
        {
            await _supervision.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Live? live = Interlocked.Exchange(ref _live, null);
        if (live is not null)
        {
            try
            {
                await live.Instance.Client.ShutdownAsync(new V1.ShutdownRequest(), deadline: DateTime.UtcNow + ShutdownTimeout);
            }
            catch (RpcException)
            {
                // It's going away regardless.
            }

            await live.StopAsync().ConfigureAwait(false);
        }

        _lifetime.Dispose();
        _gate.Dispose();
        if (_ownsLauncher && _launcher is IDisposable owned)
        {
            owned.Dispose();
        }
    }

    // ---- Lifecycle ----

    private static TaskCompletionSource<Live> NewReady()
    {
        return new TaskCompletionSource<Live>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task<Live> ReadyAsync(CancellationToken cancellationToken)
    {
        if (_options is null || Volatile.Read(ref _disposed) == 1)
        {
            throw new NetworkException(NetworkErrorKind.NotRunning, _options is null ? "the network isn't started" : "the network was stopped");
        }

        return await Volatile.Read(ref _ready).Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Launches a sidecar, checks the handshake, starts it, opens the streams and replays the wanted state.</summary>
    private async Task<Live> BringUpAsync(CancellationToken cancellationToken)
    {
        NetworkOptions options = _options!;
        ISidecarInstance instance = await _launcher.LaunchAsync(cancellationToken).ConfigureAwait(false);
        Live? live = null;
        try
        {
            V1.GetVersionResponse version = await Call(instance.Client.GetVersionAsync(new V1.GetVersionRequest(), cancellationToken: cancellationToken)).ConfigureAwait(false);
            string? mismatch = Supervision.CheckVersion(version);
            if (mismatch is not null)
            {
                throw new IncompatibleSidecarException(mismatch);
            }

            V1.StartResponse started = await Call(instance.Client.StartAsync(ProtoMapping.Start(options), cancellationToken: cancellationToken)).ConfigureAwait(false);
            EndpointKey endpoint = ProtoMapping.Endpoint(started.EndpointId);
            if (_local is EndpointKey known && known != endpoint)
            {
                throw new IncompatibleSidecarException("the restarted sidecar has another endpoint key");
            }

            // A sidecar that crashed comes back at the same port, so nobody has to look for this device.
            _options = options with { PreferredPort = (int)(started.Addresses?.Port ?? 0) };
            live = new Live(instance);
            live.Pumps.Add(Task.Run(() => PumpEventsAsync(live), CancellationToken.None));
            live.Pumps.Add(Task.Run(() => PumpRequestsAsync(live), CancellationToken.None));

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ReplayAsync(instance.Client, cancellationToken).ConfigureAwait(false);
                _local = endpoint;
                Volatile.Write(ref _live, live);
                _ready.TrySetResult(live);
            }
            finally
            {
                _gate.Release();
            }

            LogStarted(_logger, endpoint, version.SidecarVersion);
            return live;
        }
        catch
        {
            if (live is not null)
            {
                await live.StopAsync().ConfigureAwait(false);
            }
            else
            {
                await instance.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task SuperviseAsync(Live live, CancellationToken lifetime)
    {
        int failures = 0;
        DateTime upSince = DateTime.UtcNow;
        while (!lifetime.IsCancellationRequested)
        {
            string reason = await WatchAsync(live, lifetime).ConfigureAwait(false);
            if (lifetime.IsCancellationRequested)
            {
                return;
            }

            LogDown(_logger, reason);
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Volatile.Write(ref _live, null);
                Volatile.Write(ref _ready, NewReady());
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                await live.StopAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                LogStopFailed(_logger, e.Message);
            }

            if (DateTime.UtcNow - upSince >= _supervisor.StableAfter)
            {
                failures = 0;
            }

            while (!lifetime.IsCancellationRequested)
            {
                TimeSpan wait = Supervision.Backoff(failures, _supervisor, Random.Shared);
                try
                {
                    await Task.Delay(wait, lifetime).ConfigureAwait(false);
                    live = await BringUpAsync(lifetime).ConfigureAwait(false);
                    upSince = DateTime.UtcNow;
                    int restarts = Interlocked.Increment(ref _restarts);
                    _events.Publish(new NetworkRestarted(restarts));
                    break;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (IncompatibleSidecarException e)
                {
                    Fail(e.Message);
                    return;
                }
                catch (Exception e)
                {
                    // Whatever it is: giving up would leave the daemon without a network until its own restart (TODO 5.27).
                    failures++;
                    LogRestartFailed(_logger, failures, e.Message);
                }
            }
        }
    }

    /// <summary>Returns when the sidecar exits or stops answering health checks.</summary>
    private async Task<string> WatchAsync(Live live, CancellationToken lifetime)
    {
        int failed = 0;
        while (!lifetime.IsCancellationRequested)
        {
            Task tick = Task.Delay(_supervisor.HealthInterval, lifetime);
            Task done = await Task.WhenAny(live.Instance.Exited, tick).ConfigureAwait(false);
            if (done == live.Instance.Exited)
            {
                return "the sidecar exited";
            }

            if (lifetime.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await live.Instance.Client.GetVersionAsync(new V1.GetVersionRequest(), deadline: DateTime.UtcNow + _supervisor.HealthTimeout, cancellationToken: lifetime);
                failed = 0;
            }
            catch (Exception)
            {
                if (++failed >= _supervisor.FailedChecksBeforeRestart)
                {
                    live.Instance.Kill();
                    return "the sidecar stopped answering";
                }
            }
        }

        return "stopping";
    }

    private void Fail(string reason)
    {
        LogFailed(_logger, reason);
        _ready.TrySetException(new NetworkException(NetworkErrorKind.NotRunning, $"the network stopped: {reason}"));
        _events.Publish(new NetworkFailed(reason));
    }

    // ---- Wanted state and replay ----

    private async Task ConfigureAsync(Action<WantedState> remember, Func<V1.Sidecar.SidecarClient, CancellationToken, Task> apply, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            remember(_wanted);
            if (_live is Live live)
            {
                try
                {
                    await apply(live.Instance.Client, cancellationToken).ConfigureAwait(false);
                }
                catch (NetworkException e) when (e.Kind is NetworkErrorKind.Unavailable or NetworkErrorKind.NotRunning or NetworkErrorKind.Internal)
                {
                    // The sidecar is going away: the next one gets the remembered state at replay.
                    LogApplyDeferred(_logger, e.Message);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RememberGrantAsync(Key32? feedId, HashValue hash, CancellationToken cancellationToken)
    {
        if (feedId is not Key32 feed)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _wanted.UpdateBlobs(feed, [hash], []);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Replays everything a fresh sidecar needs (it starts with everything denied). Holds the gate.</summary>
    private async Task ReplayAsync(V1.Sidecar.SidecarClient client, CancellationToken cancellationToken)
    {
        await ApplyPeers(client, _wanted.Peers, cancellationToken).ConfigureAwait(false);
        if (_wanted.Relays is List<Uri> relays)
        {
            await ApplyRelays(client, relays, cancellationToken).ConfigureAwait(false);
        }

        if (_wanted.Mdns is (MdnsMode mode, List<string> trusted))
        {
            await ApplyMdns(client, mode, trusted, cancellationToken).ConfigureAwait(false);
        }

        foreach ((EndpointKey endpoint, AddressHints hints) in _wanted.Hints)
        {
            await ApplyHints(client, endpoint, hints, cancellationToken).ConfigureAwait(false);
        }

        foreach ((Key32 feed, List<EndpointKey> readers) in _wanted.FeedReaders)
        {
            await ApplyFeedAccess(client, feed, readers, cancellationToken).ConfigureAwait(false);
        }

        foreach ((Key32 feed, HashSet<HashValue> blobs) in _wanted.FeedBlobs)
        {
            foreach (HashValue[] chunk in blobs.Chunk(ReplayChunk))
            {
                await ApplyFeedBlobs(client, feed, chunk, [], cancellationToken).ConfigureAwait(false);
            }
        }

        foreach ((Key32 topic, List<EndpointKey> bootstrap) in _wanted.Topics)
        {
            await ApplyJoin(client, topic, bootstrap, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyPeers(V1.Sidecar.SidecarClient client, IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken)
    {
        V1.SetPeersRequest request = new();
        request.Peers.AddRange(peers.Select(p => new V1.Peer
        {
            EndpointId = ProtoMapping.Bytes(p.Endpoint),
            Kind = p.Kind == PeerKind.OwnDevice ? V1.PeerKind.OwnDevice : V1.PeerKind.Peer,
        }));
        await Call(client.SetPeersAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyFeedAccess(V1.Sidecar.SidecarClient client, Key32 feed, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken)
    {
        V1.SetFeedAccessRequest request = new() { FeedId = ProtoMapping.Bytes(feed) };
        request.EndpointIds.AddRange(readers.Select(ProtoMapping.Bytes));
        await Call(client.SetFeedAccessAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyFeedBlobs(V1.Sidecar.SidecarClient client, Key32 feed, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken)
    {
        V1.UpdateFeedBlobsRequest request = new() { FeedId = ProtoMapping.Bytes(feed) };
        request.Add.AddRange(add.Select(ProtoMapping.Bytes));
        request.Remove.AddRange(remove.Select(ProtoMapping.Bytes));
        await Call(client.UpdateFeedBlobsAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyHints(V1.Sidecar.SidecarClient client, EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken)
    {
        V1.AddAddressHintsRequest request = new()
        {
            EndpointId = ProtoMapping.Bytes(endpoint),
            Relay = hints.Relay is null ? string.Empty : ProtoMapping.RelayText(hints.Relay),
        };
        request.Direct.AddRange(hints.Direct);
        await Call(client.AddAddressHintsAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyRelays(V1.Sidecar.SidecarClient client, IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken)
    {
        V1.SetRelaysRequest request = new();
        request.Relays.AddRange(relays.Select(ProtoMapping.RelayText));
        await Call(client.SetRelaysAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyMdns(V1.Sidecar.SidecarClient client, MdnsMode mode, IReadOnlyCollection<string> trusted, CancellationToken cancellationToken)
    {
        V1.SetMdnsRequest request = new() { Mode = ProtoMapping.Mdns(mode) };
        request.Trusted.AddRange(trusted);
        await Call(client.SetMdnsAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task ApplyJoin(V1.Sidecar.SidecarClient client, Key32 topic, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken)
    {
        V1.JoinTopicRequest request = new() { TopicId = ProtoMapping.Bytes(topic) };
        request.Bootstrap.AddRange(bootstrap.Select(ProtoMapping.Bytes));
        await Call(client.JoinTopicAsync(request, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    // ---- Streams ----

    private async Task PumpEventsAsync(Live live)
    {
        try
        {
            using AsyncServerStreamingCall<V1.Event> call = live.Instance.Client.Events(new V1.EventsRequest(), cancellationToken: live.Stopping.Token);
            while (await call.ResponseStream.MoveNext(live.Stopping.Token).ConfigureAwait(false))
            {
                if (ProtoMapping.Event(call.ResponseStream.Current) is NetworkEvent networkEvent)
                {
                    _events.Publish(networkEvent);
                }
            }
        }
        catch (Exception e) when (e is RpcException or OperationCanceledException or NetworkException)
        {
            // The sidecar went away; the supervisor restarts it.
        }
    }

    private async Task PumpRequestsAsync(Live live)
    {
        Channel<V1.ServeReply> replies = Channel.CreateUnbounded<V1.ServeReply>(new UnboundedChannelOptions { SingleReader = true });
        try
        {
            using AsyncDuplexStreamingCall<V1.ServeReply, V1.IncomingRequest> call = live.Instance.Client.Serve(cancellationToken: live.Stopping.Token);
            Task writer = WriteRepliesAsync(call.RequestStream, replies.Reader, live.Stopping.Token);
            while (await call.ResponseStream.MoveNext(live.Stopping.Token).ConfigureAwait(false))
            {
                V1.IncomingRequest request = call.ResponseStream.Current;
                _ = Task.Run(() => AnswerAsync(request, replies.Writer, live.Stopping.Token), CancellationToken.None);
            }

            replies.Writer.TryComplete();
            await writer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception e) when (e is RpcException or OperationCanceledException or NetworkException)
        {
            replies.Writer.TryComplete();
        }
    }

    private async Task AnswerAsync(V1.IncomingRequest request, ChannelWriter<V1.ServeReply> replies, CancellationToken cancellationToken)
    {
        V1.ServeReply reply = new() { RequestId = request.RequestId, Close = true };
        IncomingRequestHandler? handler = Volatile.Read(ref _handler);
        if (handler is not null)
        {
            try
            {
                IncomingRequest incoming = new(ProtoMapping.Endpoint(request.EndpointId), request.FromStranger, request.Message.ToByteArray(), request.SeenAt.Length == 0 ? null : request.SeenAt);
                byte[]? answer = await handler(incoming, cancellationToken).ConfigureAwait(false);
                if (answer is not null)
                {
                    reply = new V1.ServeReply { RequestId = request.RequestId, Reply = Google.Protobuf.ByteString.CopyFrom(answer) };
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // A failing handler closes the stream; it never crashes the network.
                LogHandlerFailed(_logger, e);
            }
        }

        replies.TryWrite(reply);
    }

    private static async Task WriteRepliesAsync(IClientStreamWriter<V1.ServeReply> stream, ChannelReader<V1.ServeReply> replies, CancellationToken cancellationToken)
    {
        await foreach (V1.ServeReply reply in replies.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await stream.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<T> Call<T>(AsyncUnaryCall<T> call)
    {
        try
        {
            return await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException e)
        {
            throw ProtoMapping.Error(e);
        }
        finally
        {
            call.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Network started: endpoint {Endpoint}, sidecar {Version}.")]
    private static partial void LogStarted(ILogger logger, EndpointKey endpoint, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The network sidecar is down ({Reason}); restarting.")]
    private static partial void LogDown(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cleaning up after the network sidecar failed: {Reason}")]
    private static partial void LogStopFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restarting the network sidecar failed ({Failures} so far): {Reason}")]
    private static partial void LogRestartFailed(ILogger logger, int failures, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The network stopped for good: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A configuration change waits for the next sidecar: {Reason}")]
    private static partial void LogApplyDeferred(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An incoming bitbook/1 message's handler failed; the stream was closed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception);

    /// <summary>One running sidecar with its stream pumps.</summary>
    private sealed class Live(ISidecarInstance instance)
    {
        public ISidecarInstance Instance { get; } = instance;

        public CancellationTokenSource Stopping { get; } = new();

        public List<Task> Pumps { get; } = [];

        public async Task StopAsync()
        {
            await Stopping.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(Pumps).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Instance.DisposeAsync().ConfigureAwait(false);
            Stopping.Dispose();
        }
    }

    /// <summary>The configuration every sidecar must have: replayed after each start (memento).</summary>
    private sealed class WantedState
    {
        public List<Peer> Peers { get; set; } = [];

        public Dictionary<Key32, List<EndpointKey>> FeedReaders { get; } = [];

        public Dictionary<Key32, HashSet<HashValue>> FeedBlobs { get; } = [];

        public Dictionary<EndpointKey, AddressHints> Hints { get; } = [];

        public List<Uri>? Relays { get; set; }

        public (MdnsMode Mode, List<string> Trusted)? Mdns { get; set; }

        public Dictionary<Key32, List<EndpointKey>> Topics { get; } = [];

        public void UpdateBlobs(Key32 feed, IEnumerable<HashValue> add, IEnumerable<HashValue> remove)
        {
            if (!FeedBlobs.TryGetValue(feed, out HashSet<HashValue>? blobs))
            {
                blobs = [];
                FeedBlobs[feed] = blobs;
            }

            blobs.UnionWith(add);
            blobs.ExceptWith(remove);
            if (blobs.Count == 0)
            {
                FeedBlobs.Remove(feed);
            }
        }

        public void Forget(IReadOnlyCollection<HashValue> hashes)
        {
            foreach (Key32 feed in FeedBlobs.Keys.ToList())
            {
                UpdateBlobs(feed, [], hashes);
            }
        }
    }
}

/// <summary>The sidecar speaks another API or protocol revision: restarting it won't help.</summary>
public sealed class IncompatibleSidecarException : Exception
{
    /// <summary>Creates the exception.</summary>
    public IncompatibleSidecarException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public IncompatibleSidecarException()
        : base("incompatible sidecar")
    {
    }

    /// <summary>Creates the exception.</summary>
    public IncompatibleSidecarException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
