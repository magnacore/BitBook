// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Records;
using BitBook.Core.Settings;

namespace BitBook.Net.InMemory;

/// <summary>
/// An in-memory network of <see cref="InMemoryTransport"/>s, for sync tests (AGENTS.md → Tests) and demos. It
/// follows the rules the real sidecar enforces, and the same contract tests run against both
/// (<c>tests/BitBook.Net.Tests</c>):
/// <list type="bullet">
/// <item>blobs and gossip travel only between endpoints that list each other as peers (SPEC §11.1);</item>
/// <item>strangers may send one <c>bitbook/1</c> message per connection, rate-limited (SPEC §9.3);</item>
/// <item>a blob is served only to own devices or through a feed grant (SPEC §11.2);</item>
/// <item>fetched files are placed only as new files, inside the folder or staging.</item>
/// </list>
/// Faults can be injected: gossip loss (<see cref="GossipLossRate"/>), devices going offline, and calls that fail
/// (<see cref="Fault"/>).
/// </summary>
/// <param name="seed">Seeds the random gossip loss, so a failing test can be replayed.</param>
public sealed class InMemoryNetwork(int seed = 1)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<EndpointKey, InMemoryTransport> _online = [];
    private readonly Dictionary<EndpointKey, HashSet<(Key32 Topic, EndpointKey With)>> _neighbours = [];
    private readonly Random _random = new(seed);

    /// <summary>The share of gossip deliveries silently dropped, 0 to 1 (gossip is best effort, V8).</summary>
    public double GossipLossRate { get; set; }

    /// <summary>
    /// Makes calls fail, as while the sidecar restarts or because of a defect: asked with the device and the name of the
    /// <see cref="INetworkTransport"/> method it calls, the exception to throw, or <see langword="null"/> to let it through.
    /// Requests ask as <see cref="INetworkTransport.ExchangeAsync"/>.
    /// </summary>
    public Func<EndpointKey, string, Exception?>? Fault { get; set; }

    /// <summary>Creates a transport (not yet started) with a random endpoint.</summary>
    /// <param name="folderRoot">The device's BitBook folder (raw downloads go inside it).</param>
    /// <param name="stagingDirectory">Where hash sequences are reassembled.</param>
    public InMemoryTransport CreateTransport(string folderRoot, string stagingDirectory)
    {
        return CreateTransport(folderRoot, stagingDirectory, new EndpointKey(new Key32(RandomNumberGenerator.GetBytes(32))));
    }

    /// <summary>Creates a transport (not yet started) with a given endpoint, for example the one a device key derives.</summary>
    public InMemoryTransport CreateTransport(string folderRoot, string stagingDirectory, EndpointKey endpoint)
    {
        return new InMemoryTransport(this, endpoint, folderRoot, stagingDirectory);
    }

    internal Lock Sync => _sync;

    private readonly HashSet<(EndpointKey, EndpointKey)> _separated = [];
    private readonly HashSet<EndpointKey> _behindNat = [];
    private readonly Dictionary<(EndpointKey From, EndpointKey To), DateTime> _sent = [];

    /// <summary>How long a router keeps the way back open after a device sent to a peer (30 s by default).</summary>
    public TimeSpan NatPinhole { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Puts a device behind a home router (a port-restricted cone NAT, SPEC 1.3 §9.5): a request reaches it only from a
    /// peer it holds a connection with (as gossip neighbours do, whose traffic keeps the router's mapping alive) or sent
    /// something to within <see cref="NatPinhole"/>, and it's seen at a public address of its own
    /// (<see cref="PublicAddress"/>) instead of its local one. The router starts with no way in open.
    /// </summary>
    public void PutBehindNat(EndpointKey endpoint)
    {
        lock (_sync)
        {
            _behindNat.Add(endpoint);
            foreach ((EndpointKey From, EndpointKey To) opened in _sent.Keys.Where(k => k.From == endpoint).ToList())
            {
                _sent.Remove(opened);
            }
        }
    }

    /// <summary>Where the internet sees a device: its public address behind a router, otherwise its own address.</summary>
    public string PublicAddress(EndpointKey endpoint)
    {
        lock (_sync)
        {
            return _behindNat.Contains(endpoint) ? $"198.18.{endpoint.Key.Span[0]}.{endpoint.Key.Span[1]}:{40000 + endpoint.Key.Span[2]}" : InMemoryTransport.LocalAddress(endpoint);
        }
    }

    /// <summary>Notes that <paramref name="from"/> sent to <paramref name="to"/>: its router lets the answer back in.</summary>
    internal void Sent(EndpointKey from, EndpointKey to)
    {
        lock (_sync)
        {
            _sent[(from, to)] = DateTime.UtcNow;
        }
    }

    /// <summary>Whether a packet from <paramref name="from"/> gets through <paramref name="to"/>'s router, if it has one.</summary>
    internal bool PassesNat(EndpointKey from, EndpointKey to)
    {
        lock (_sync)
        {
            return !_behindNat.Contains(to)
                || (_online.TryGetValue(to, out InMemoryTransport? target) && target.Connected.Contains(from))
                || (_sent.TryGetValue((to, from), out DateTime at) && DateTime.UtcNow - at < NatPinhole);
        }
    }

    /// <summary>
    /// Whether a request from <paramref name="from"/> reaches <paramref name="to"/>: through its router (<see cref="PassesNat"/>),
    /// and, unless they're already connected, sent to the public address it's seen at, which the asker must know from
    /// <paramref name="hints"/> (presence, an invite or an introduction): nothing else tells where a device behind a router is.
    /// </summary>
    internal bool Reaches(EndpointKey from, EndpointKey to, AddressHints? hints)
    {
        lock (_sync)
        {
            return !_behindNat.Contains(to)
                || (_online.TryGetValue(to, out InMemoryTransport? target) && target.Connected.Contains(from))
                || (PassesNat(from, to) && hints is not null && hints.Direct.Contains(PublicAddress(to)));
        }
    }

    internal void SetOnline(InMemoryTransport transport, bool online)
    {
        Switch(transport, online);
        Meet(transport);
    }

    private void Switch(InMemoryTransport transport, bool online)
    {
        List<(InMemoryTransport Side, EndpointKey Other)> disconnected = [];
        lock (_sync)
        {
            if (online)
            {
                _online[transport.LocalEndpoint] = transport;
                return;
            }

            _online.Remove(transport.LocalEndpoint);
            foreach (InMemoryTransport other in _online.Values)
            {
                if (other.Connected.Remove(transport.LocalEndpoint))
                {
                    disconnected.Add((other, transport.LocalEndpoint));
                }
            }

            foreach (EndpointKey peer in transport.Connected)
            {
                disconnected.Add((transport, peer));
            }

            transport.Connected.Clear();
        }

        foreach ((InMemoryTransport side, EndpointKey other) in disconnected)
        {
            side.Events.Publish(new PeerDisconnected(other));
        }
    }

    internal InMemoryTransport? Find(EndpointKey endpoint)
    {
        lock (_sync)
        {
            return _online.GetValueOrDefault(endpoint);
        }
    }

    /// <summary>
    /// Tells two devices that they're neighbours in a topic once both are in it and may talk, as iroh-gossip does, and
    /// that they no longer are. Called after anything about <paramref name="changed"/> changed.
    /// </summary>
    internal void Meet(InMemoryTransport changed)
    {
        List<(InMemoryTransport To, GossipNeighbor Event)> told = [];
        lock (_sync)
        {
            EndpointKey here = changed.LocalEndpoint;
            bool online = _online.ContainsKey(here) && !DropGossip;
            HashSet<(Key32 Topic, EndpointKey With)> now = [.. _online.Values
                .Where(other => online && other != changed && MutualPeers(changed, other))
                .SelectMany(other => changed.Topics.Intersect(other.Topics).Select(topic => (topic, other.LocalEndpoint)))];
            HashSet<(Key32 Topic, EndpointKey With)> before = _neighbours.TryGetValue(here, out HashSet<(Key32 Topic, EndpointKey With)>? known) ? known : [];
            foreach ((Key32 topic, EndpointKey with) in now.Except(before).Concat(before.Except(now)).ToArray())
            {
                bool up = now.Contains((topic, with));
                if (!_neighbours.TryGetValue(with, out HashSet<(Key32 Topic, EndpointKey With)>? theirs))
                {
                    theirs = _neighbours[with] = [];
                }

                _ = up ? theirs.Add((topic, here)) : theirs.Remove((topic, here));
                told.Add((changed, new GossipNeighbor(topic, with, up)));
                if (_online.TryGetValue(with, out InMemoryTransport? other))
                {
                    told.Add((other, new GossipNeighbor(topic, here, up)));
                }
            }

            _neighbours[here] = now;
        }

        foreach ((InMemoryTransport to, GossipNeighbor item) in told)
        {
            to.Events.Publish(item);
        }
    }

    /// <summary>Records a connection between two online endpoints, from each side that allows the other.</summary>
    internal void Connect(InMemoryTransport a, InMemoryTransport b)
    {
        bool aNew;
        bool bNew;
        lock (_sync)
        {
            aNew = a.Peers.ContainsKey(b.LocalEndpoint) && a.Connected.Add(b.LocalEndpoint);
            bNew = b.Peers.ContainsKey(a.LocalEndpoint) && b.Connected.Add(a.LocalEndpoint);
        }

        if (aNew)
        {
            a.Events.Publish(new PeerConnected(b.LocalEndpoint, ConnectionType.Direct));
        }

        if (bNew)
        {
            b.Events.Publish(new PeerConnected(a.LocalEndpoint, ConnectionType.Direct));
        }

        if (aNew || bNew)
        {
            Meet(a);
        }
    }

    /// <summary>
    /// Whether a gossip connection between the two is allowed: each lists the other, nothing separates them, and one can
    /// dial the other (behind routers, <see cref="PutBehindNat"/>, only an existing connection does: gossip has no addresses).
    /// </summary>
    internal static bool MutualPeers(InMemoryTransport a, InMemoryTransport b)
    {
        return a.Peers.ContainsKey(b.LocalEndpoint) && b.Peers.ContainsKey(a.LocalEndpoint) && !a.Network.AreSeparated(a.LocalEndpoint, b.LocalEndpoint)
            && (a.Network.Reaches(a.LocalEndpoint, b.LocalEndpoint, null) || a.Network.Reaches(b.LocalEndpoint, a.LocalEndpoint, null));
    }

    /// <summary>
    /// Cuts every connection between two devices (requests, blobs, gossip), as if they were on networks that can't reach
    /// each other, until <see cref="Rejoin"/>: tests make two devices act at once without seeing each other.
    /// </summary>
    public void Separate(EndpointKey a, EndpointKey b)
    {
        lock (_sync)
        {
            _separated.Add((a, b));
            _separated.Add((b, a));
        }
    }

    /// <summary>Undoes <see cref="Separate"/>.</summary>
    public void Rejoin(EndpointKey a, EndpointKey b)
    {
        lock (_sync)
        {
            _separated.Remove((a, b));
            _separated.Remove((b, a));
        }
    }

    internal bool AreSeparated(EndpointKey a, EndpointKey b)
    {
        lock (_sync)
        {
            return _separated.Contains((a, b));
        }
    }

    /// <summary>Spreads a gossip message over mutual-peer links between members of the topic, with loss.</summary>
    /// <summary>
    /// Drops every gossip message (best effort, SPEC §9.4): tests prove that anti-entropy alone still spreads every head
    /// (V8, TODO 2.17).
    /// </summary>
    public bool DropGossip { get; set; }

    /// <summary>Makes every blob download hang without progress until cancelled (a provider that stopped sending).</summary>
    public bool StallFetches { get; set; }

    /// <summary>Makes every blob download crawl a byte every 20 ms until cancelled (a provider that trickles).</summary>
    public bool TrickleFetches { get; set; }

    /// <summary>
    /// Devices that announce and answer as usual, but never send a byte of any blob: who downloads from one waits until it
    /// gives up by itself (THREAT_MODEL A7).
    /// </summary>
    public ConcurrentDictionary<EndpointKey, bool> Silent { get; } = new();

    internal void Gossip(InMemoryTransport from, Key32 topic, byte[] message)
    {
        if (DropGossip)
        {
            return;
        }

        List<(InMemoryTransport To, EndpointKey Via)> deliveries = [];
        List<(InMemoryTransport, InMemoryTransport)> links = [];
        lock (_sync)
        {
            HashSet<EndpointKey> reached = [from.LocalEndpoint];
            Queue<InMemoryTransport> frontier = new([from]);
            while (frontier.TryDequeue(out InMemoryTransport? node))
            {
                foreach (InMemoryTransport next in _online.Values)
                {
                    if (next.Topics.Contains(topic) && MutualPeers(node, next) && reached.Add(next.LocalEndpoint))
                    {
                        frontier.Enqueue(next);
                        links.Add((node, next));
                        if (_random.NextDouble() >= GossipLossRate)
                        {
                            deliveries.Add((next, node.LocalEndpoint));
                        }
                    }
                }
            }
        }

        // Gossip travels over real connections, so the neighbours see each other connect (as with the sidecar).
        foreach ((InMemoryTransport a, InMemoryTransport b) in links)
        {
            Connect(a, b);
        }

        foreach ((InMemoryTransport to, EndpointKey via) in deliveries)
        {
            to.Events.Publish(new GossipReceived(topic, via, message));
        }
    }
}

/// <summary>One device on an <see cref="InMemoryNetwork"/>.</summary>
public sealed class InMemoryTransport : INetworkTransport
{
    private readonly InMemoryNetwork _network;

    /// <summary>The network this device is on.</summary>
    internal InMemoryNetwork Network => _network;
    private readonly string _folderRoot;
    private readonly string _stagingDirectory;
    private readonly Dictionary<Key32, HashSet<EndpointKey>> _readers = [];
    private readonly Dictionary<HashValue, HashSet<Key32>> _blobFeeds = [];
    private readonly Dictionary<HashValue, StoredBlob> _store = [];
    private readonly HashSet<string> _external = [];
    private readonly Dictionary<EndpointKey, Queue<DateTime>> _strangers = [];
    private IncomingRequestHandler? _handler;
    private NetworkAddresses? _addresses;
    private bool _started;
    private bool _disposed;

    internal InMemoryTransport(InMemoryNetwork network, EndpointKey endpoint, string folderRoot, string stagingDirectory)
    {
        _network = network;
        LocalEndpoint = endpoint;
        _folderRoot = Path.GetFullPath(folderRoot);
        _stagingDirectory = Path.GetFullPath(stagingDirectory);
    }

    /// <inheritdoc />
    public EndpointKey LocalEndpoint { get; }

    /// <summary>What was configured, for assertions: relays.</summary>
    public IReadOnlyCollection<Uri> Relays { get; private set; } = [];

    /// <summary>What was configured, for assertions: the mDNS mode.</summary>
    public MdnsMode Mdns { get; private set; } = MdnsMode.Trusted;

    /// <summary>What was configured, for assertions: address hints per endpoint.</summary>
    public Dictionary<EndpointKey, AddressHints> Hints { get; } = [];

    internal Dictionary<EndpointKey, PeerKind> Peers { get; } = [];

    internal HashSet<EndpointKey> Connected { get; } = [];

    internal HashSet<Key32> Topics { get; } = [];

    /// <summary>Whether this transport has joined <paramref name="topicId"/> (tests wait for it: gossip reaches joined members only).</summary>
    public bool HasJoined(Key32 topicId)
    {
        lock (_network.Sync)
        {
            return Topics.Contains(topicId);
        }
    }

    /// <summary>Whether this transport's store holds <paramref name="hash"/> (tests check what the daemon kept or dropped).</summary>
    public bool Holds(HashValue hash)
    {
        lock (_network.Sync)
        {
            return _store.ContainsKey(hash);
        }
    }

    /// <summary>The bootstrap peers this transport last joined <paramref name="topicId"/> with (tests check what the daemon passed).</summary>
    public IReadOnlyList<EndpointKey> BootstrapOf(Key32 topicId)
    {
        lock (_network.Sync)
        {
            return _bootstraps.GetValueOrDefault(topicId) ?? [];
        }
    }

    private readonly Dictionary<Key32, IReadOnlyList<EndpointKey>> _bootstraps = [];

    internal EventHub Events { get; } = new();

    /// <summary>The DHT bootstrap nodes it was started with (there's no DHT here; tests check what the daemon passed).</summary>
    public IReadOnlyList<string> DhtBootstrap { get; private set; } = [];

    /// <inheritdoc />
    public Task StartAsync(NetworkOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (_started)
        {
            throw new InvalidOperationException("The network was already started.");
        }

        _started = true;
        Relays = [.. options.Relays];
        Mdns = options.Mdns;
        DhtBootstrap = [.. options.DhtBootstrap];
        _network.SetOnline(this, true);
        return Task.CompletedTask;
    }

    /// <summary>Takes the device offline (its connections close) or back online, keeping its configuration.</summary>
    public void SetOnline(bool online)
    {
        RequireStarted();
        _network.SetOnline(this, online);
    }

    /// <inheritdoc />
    public Task<NetworkAddresses> GetAddressesAsync(CancellationToken cancellationToken)
    {
        RequireStarted();
        if (Volatile.Read(ref _addresses) is NetworkAddresses changed)
        {
            return Task.FromResult(changed);
        }

        return Task.FromResult(OwnAddresses());
    }

    /// <summary>
    /// A loopback address in the same ip:port form the sidecar reports (an invite carries it, SPEC §9.2), and the external
    /// addresses set (SPEC 1.3 §9.5).
    /// </summary>
    private NetworkAddresses OwnAddresses()
    {
        string[] external;
        lock (_network.Sync)
        {
            external = [.. _external];
        }

        return new NetworkAddresses([LocalAddress(LocalEndpoint), .. external.Where(e => e != LocalAddress(LocalEndpoint))], null);
    }

    /// <summary>A device's local address on the in-memory network.</summary>
    internal static string LocalAddress(EndpointKey endpoint) => $"127.0.0.1:{20000 + (endpoint.Key.Span[0] << 6) + (endpoint.Key.Span[1] & 63)}";

    /// <inheritdoc />
    public Task SetExternalAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        RequireStarted();
        if (addresses.Count > 16)
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "at most 16 external addresses");
        }

        bool changed;
        lock (_network.Sync)
        {
            changed = !_external.SetEquals(addresses);
            _external.Clear();
            _external.UnionWith(addresses);
        }

        if (changed && Volatile.Read(ref _addresses) is null)
        {
            Events.Publish(new AddressesChanged(OwnAddresses()));
        }

        return Task.CompletedTask;
    }

    /// <summary>Moves the device to new addresses (another network), reporting <see cref="AddressesChanged"/> as the sidecar does.</summary>
    public void ChangeAddresses(NetworkAddresses addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        RequireStarted();
        Volatile.Write(ref _addresses, addresses);
        Events.Publish(new AddressesChanged(addresses));
    }

    /// <inheritdoc />
    public Task SetPeersAsync(IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peers);
        List<EndpointKey> dropped;
        lock (_network.Sync)
        {
            Peers.Clear();
            foreach (Peer peer in peers)
            {
                Peers[peer.Endpoint] = peer.Kind;
            }

            dropped = [.. Connected.Where(c => !Peers.ContainsKey(c))];
        }

        // Unfriending closes open connections on both ends at once.
        foreach (EndpointKey endpoint in dropped)
        {
            lock (_network.Sync)
            {
                Connected.Remove(endpoint);
            }

            Events.Publish(new PeerDisconnected(endpoint));
            if (_network.Find(endpoint) is InMemoryTransport other)
            {
                bool removed;
                lock (_network.Sync)
                {
                    removed = other.Connected.Remove(LocalEndpoint);
                }

                if (removed)
                {
                    other.Events.Publish(new PeerDisconnected(LocalEndpoint));
                }
            }
        }

        _network.Meet(this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetFeedAccessAsync(Key32 feedId, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readers);
        lock (_network.Sync)
        {
            if (readers.Count == 0)
            {
                _readers.Remove(feedId);
            }
            else
            {
                _readers[feedId] = [.. readers];
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateFeedBlobsAsync(Key32 feedId, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        lock (_network.Sync)
        {
            foreach (HashValue hash in add)
            {
                Grant(feedId, hash);
            }

            foreach (HashValue hash in remove)
            {
                if (_blobFeeds.TryGetValue(hash, out HashSet<Key32>? feeds) && feeds.Remove(feedId) && feeds.Count == 0)
                {
                    _blobFeeds.Remove(hash);
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task AddAddressHintsAsync(EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken)
    {
        Hints[endpoint] = hints ?? throw new ArgumentNullException(nameof(hints));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetRelaysAsync(IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken)
    {
        Relays = [.. relays ?? throw new ArgumentNullException(nameof(relays))];
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetMdnsAsync(MdnsMode mode, IReadOnlyCollection<string> trustedFingerprints, CancellationToken cancellationToken)
    {
        Mdns = mode;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PeerConnection>> GetConnectionsAsync(CancellationToken cancellationToken)
    {
        lock (_network.Sync)
        {
            return Task.FromResult<IReadOnlyList<PeerConnection>>([.. Connected.Select(e => new PeerConnection(e, ConnectionType.Direct, TimeSpan.Zero))]);
        }
    }

    /// <inheritdoc />
    public async Task<byte[]> RequestAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        return (await ExchangeAsync(endpoint, message, hints, timeout, cancellationToken).ConfigureAwait(false)).Message;
    }

    /// <inheritdoc />
    public async Task<NetworkReply> ExchangeAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        RequireStarted();
        if (message.Length > 1024 * 1024)
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "a bitbook/1 message is at most 1 MiB");
        }

        // Sending opens this side's router for the answer, whether or not the packet gets through the other's (SPEC 1.3 §9.5).
        _network.Sent(LocalEndpoint, endpoint);
        InMemoryTransport target = _network.Find(endpoint) is { } found && !_network.AreSeparated(LocalEndpoint, endpoint) && _network.Reaches(LocalEndpoint, endpoint, hints)
            ? found
            : throw new NetworkException(NetworkErrorKind.Unavailable, "the peer is unreachable");
        bool stranger;
        lock (_network.Sync)
        {
            stranger = !target.Peers.ContainsKey(LocalEndpoint);
        }

        if (stranger && !target.AllowStranger(LocalEndpoint))
        {
            throw new NetworkException(NetworkErrorKind.Unavailable, "rate limited");
        }

        if (!stranger)
        {
            _network.Connect(this, target);
        }

        IncomingRequestHandler handler = Volatile.Read(ref target._handler) ?? throw new NetworkException(NetworkErrorKind.Unavailable, "closed without a reply");
        byte[]? reply;
        try
        {
            reply = await handler(new IncomingRequest(LocalEndpoint, stranger, message.ToArray(), _network.PublicAddress(LocalEndpoint)), cancellationToken).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw new NetworkException(NetworkErrorKind.Timeout, "the exchange timed out", e);
        }

        // The answer travels back on the same path: the other side's router now knows this one too.
        _network.Sent(endpoint, LocalEndpoint);
        return reply is null
            ? throw new NetworkException(NetworkErrorKind.Unavailable, "closed without a reply")
            : new NetworkReply(reply, _network.PublicAddress(endpoint));
    }

    /// <inheritdoc />
    public void SetRequestHandler(IncomingRequestHandler handler)
    {
        Volatile.Write(ref _handler, handler ?? throw new ArgumentNullException(nameof(handler)));
    }

    /// <inheritdoc />
    public async Task<AddedBlob> AddFileAsync(string path, Key32? feedId, CancellationToken cancellationToken)
    {
        string file = FileInFolder(path);
        byte[] data = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        HashValue hash = Hashing.Blake3(data);
        lock (_network.Sync)
        {
            _store[hash] = new StoredBlob(BlobKind.Raw, data, []);
            if (feedId is Key32 feed)
            {
                Grant(feed, hash);
            }
        }

        return new AddedBlob(hash, BlobKind.Raw, data.Length, hash);
    }

    /// <inheritdoc />
    public async Task<AddedBlob> AddChunkedAsync(string path, Key32? feedId, CancellationToken cancellationToken)
    {
        string file = FileInFolder(path);
        byte[] data = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        int partSize = (int)Core.Limits.PartSizeBytes;
        List<HashValue> parts = [];
        for (int offset = 0; offset < data.Length; offset += partSize)
        {
            parts.Add(Hashing.Blake3(data.AsSpan(offset, Math.Min(partSize, data.Length - offset))));
        }

        // A hash sequence's hash is the BLAKE3 of its part hashes, concatenated (as in iroh-blobs).
        byte[] sequence = [.. parts.SelectMany(p => p.Bytes.Span.ToArray())];
        HashValue root = Hashing.Blake3(sequence);
        lock (_network.Sync)
        {
            _store[root] = new StoredBlob(BlobKind.HashSeq, data, parts);
            if (feedId is Key32 feed)
            {
                Grant(feed, root);
            }
        }

        return new AddedBlob(root, BlobKind.HashSeq, data.Length, Hashing.Blake3(data));
    }

    /// <inheritdoc />
    public async Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string target = request.Format == BlobKind.Raw ? NewFileInFolder(request.Destination) : NewFileInStaging(request.Destination);
        (StoredBlob blob, EndpointKey provider) = Download(request.Hash, request.Providers);
        if (_network.StallFetches || _network.Silent.ContainsKey(provider))
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        for (long crawled = 1; _network.TrickleFetches; crawled++)
        {
            progress?.Report(new FetchProgress(crawled, request.ExpectedSize, provider));
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        if (request.ExpectedSize > 0 && blob.Data.Length > request.ExpectedSize)
        {
            throw new NetworkException(NetworkErrorKind.TooLarge, "more data arrived than expected");
        }

        progress?.Report(new FetchProgress(blob.Data.Length, request.ExpectedSize, provider));
        if (request.Format != BlobKind.Raw)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        }

        await using (FileStream file = new(target, FileMode.CreateNew, FileAccess.Write))
        {
            await file.WriteAsync(blob.Data, cancellationToken).ConfigureAwait(false);
        }

        return new FetchResult(target, blob.Data.Length);
    }

    /// <inheritdoc />
    public async Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, TransportLimits.FetchBytesMax);
        (StoredBlob blob, EndpointKey provider) = Download(hash, providers);
        if (_network.Silent.ContainsKey(provider))
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        return blob.Data.Length > limit
            ? throw new NetworkException(NetworkErrorKind.TooLarge, "the blob is larger than the limit")
            : blob.Data.ToArray();
    }

    /// <inheritdoc />
    public Task DropAsync(IReadOnlyCollection<HashValue> hashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        lock (_network.Sync)
        {
            foreach (HashValue hash in hashes)
            {
                _store.Remove(hash);
                _blobFeeds.Remove(hash);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<HashValue>> ListBlobsAsync(CancellationToken cancellationToken)
    {
        RequireStarted();
        lock (_network.Sync)
        {
            return Task.FromResult<IReadOnlyList<HashValue>>([.. _store.Keys]);
        }
    }

    /// <inheritdoc />
    public Task JoinTopicAsync(Key32 topicId, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        lock (_network.Sync)
        {
            Topics.Add(topicId);
            _bootstraps[topicId] = [.. bootstrap];
        }

        _network.Meet(this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task LeaveTopicAsync(Key32 topicId, CancellationToken cancellationToken)
    {
        lock (_network.Sync)
        {
            Topics.Remove(topicId);
        }

        _network.Meet(this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task BroadcastAsync(Key32 topicId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        RequireStarted();
        if (message.Length > Core.Limits.GossipMessageBytes)
        {
            throw new NetworkException(NetworkErrorKind.TooLarge, "a gossip message is at most 4 KiB (SPEC §16)");
        }

        lock (_network.Sync)
        {
            if (!Topics.Contains(topicId))
            {
                throw new NetworkException(NetworkErrorKind.NotJoined, "the topic isn't joined");
            }
        }

        _network.Gossip(this, topicId, message.ToArray());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken)
    {
        return Events.SubscribeAsync(cancellationToken);
    }

    /// <summary>Takes the device off the network for good: later calls fail with <see cref="NetworkErrorKind.NotRunning"/>.</summary>
    public ValueTask DisposeAsync()
    {
        if (_started && !_disposed)
        {
            _network.SetOnline(this, false);
        }

        _disposed = true;
        return ValueTask.CompletedTask;
    }

    private void RequireStarted([CallerMemberName] string call = "")
    {
        if (!_started || _disposed)
        {
            throw new NetworkException(NetworkErrorKind.NotRunning, "the network isn't started");
        }

        if (_network.Fault?.Invoke(LocalEndpoint, call) is { } fault)
        {
            throw fault;
        }
    }

    private void Grant(Key32 feed, HashValue hash)
    {
        if (!_blobFeeds.TryGetValue(hash, out HashSet<Key32>? feeds))
        {
            feeds = [];
            _blobFeeds[hash] = feeds;
        }

        feeds.Add(feed);
    }

    /// <summary>Whether this endpoint serves <paramref name="hash"/> to <paramref name="requester"/> (SPEC §11.2). Holds the lock.</summary>
    private bool Serves(HashValue hash, EndpointKey requester)
    {
        if (!_store.ContainsKey(hash) || !Peers.TryGetValue(requester, out PeerKind kind))
        {
            return false;
        }

        return kind == PeerKind.OwnDevice
            || (_blobFeeds.TryGetValue(hash, out HashSet<Key32>? feeds) && feeds.Any(f => _readers.TryGetValue(f, out HashSet<EndpointKey>? readers) && readers.Contains(requester)));
    }

    private (StoredBlob Blob, EndpointKey Provider) Download(HashValue hash, IReadOnlyList<EndpointKey> providers)
    {
        RequireStarted();
        if (providers.Count == 0)
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "a fetch needs at least one provider");
        }

        foreach (EndpointKey endpoint in providers)
        {
            if (_network.Find(endpoint) is not InMemoryTransport provider)
            {
                continue;
            }

            StoredBlob? blob = null;
            lock (_network.Sync)
            {
                // A fetch dials the provider: behind a router, only over a connection a request already made.
                if (Peers.ContainsKey(endpoint) && !_network.AreSeparated(LocalEndpoint, endpoint) && _network.Reaches(LocalEndpoint, endpoint, null)
                    && provider.Serves(hash, LocalEndpoint))
                {
                    blob = provider._store[hash];
                    _store[hash] = blob;
                }
            }

            if (blob is not null)
            {
                _network.Connect(this, provider);
                return (blob, endpoint);
            }
        }

        throw new NetworkException(NetworkErrorKind.NotFound, "no provider had the blob");
    }

    private bool AllowStranger(EndpointKey stranger)
    {
        lock (_network.Sync)
        {
            DateTime now = DateTime.UtcNow;
            if (!_strangers.TryGetValue(stranger, out Queue<DateTime>? times))
            {
                times = new Queue<DateTime>();
                _strangers[stranger] = times;
            }

            while (times.TryPeek(out DateTime oldest) && now - oldest >= TimeSpan.FromMinutes(1))
            {
                times.Dequeue();
            }

            if (times.Count >= 5)
            {
                return false;
            }

            times.Enqueue(now);
            return true;
        }
    }

    private string FileInFolder(string path)
    {
        string full = Path.GetFullPath(path);
        FileInfo info = new(full);
        if (!info.Exists || info.LinkTarget is not null)
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "not a regular file (symbolic links are never followed)");
        }

        return IsInside(full, _folderRoot) ? full : throw new NetworkException(NetworkErrorKind.InvalidArgument, "the path is outside the BitBook folder");
    }

    private string NewFileInFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Split('/', '\\').Any(s => s is "." or ".."))
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "folder_path must be absolute and normalized");
        }

        string full = Path.GetFullPath(path);
        if (!IsInside(full, _folderRoot))
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "folder_path is outside the BitBook folder");
        }

        // As the sidecar: it checks where the directory really is, so the directory must exist.
        if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "folder_path's directory: No such file or directory");
        }

        return MustNotExist(full);
    }

    private string NewFileInStaging(string name)
    {
        if (name.Length == 0 || Path.IsPathRooted(name) || name.Split('/', '\\').Any(s => s is "" or "." or ".."))
        {
            throw new NetworkException(NetworkErrorKind.InvalidArgument, "staging_name must be a plain relative path");
        }

        return MustNotExist(Path.Combine(_stagingDirectory, name));
    }

    private static string MustNotExist(string path)
    {
        return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null
            ? throw new NetworkException(NetworkErrorKind.AlreadyExists, "the destination exists: the network never overwrites")
            : path;
    }

    private static bool IsInside(string path, string root)
    {
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }

    private sealed record StoredBlob(BlobKind Kind, byte[] Data, IReadOnlyList<HashValue> Parts);
}
