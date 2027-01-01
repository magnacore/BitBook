// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Records;
using BitBook.Core.Settings;

namespace BitBook.Net;

/// <summary>Limits of the transport API.</summary>
public static class TransportLimits
{
    /// <summary>The most <see cref="INetworkTransport.FetchBytesAsync"/> returns (4 MiB); larger blobs go through files.</summary>
    public const int FetchBytesMax = 4 * 1024 * 1024;
}

/// <summary>
/// The boundary between the daemon and the network (AGENTS.md → Architecture, ADR-0002): everything the sync
/// engine needs from the network, in BitBook's own types. No gRPC or Iroh type crosses it. The sidecar
/// enforces what's configured here (SPEC §11); every social and sync decision stays with the caller.
/// </summary>
/// <remarks>
/// Configuration calls (<see cref="SetPeersAsync"/>, grants, hints, relays, mDNS, topics) describe the wanted
/// state and are kept by the transport, so they hold across sidecar restarts.
/// </remarks>
public interface INetworkTransport : IAsyncDisposable
{
    /// <summary>This device's endpoint, known once <see cref="StartAsync"/> has returned.</summary>
    public EndpointKey LocalEndpoint { get; }

    /// <summary>Starts the network with these options. Once.</summary>
    public Task StartAsync(NetworkOptions options, CancellationToken cancellationToken);

    /// <summary>This device's direct addresses and home relay, for presence documents and invites (SPEC §9.2, §10.3).</summary>
    public Task<NetworkAddresses> GetAddressesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the peers: own devices and accepted friends' devices (SPEC §11.1). Everyone else is a stranger, and
    /// open connections of removed peers are closed.
    /// </summary>
    public Task SetPeersAsync(IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken);

    /// <summary>Replaces who may download a feed's blobs (SPEC §11.2, §11.3). Empty removes the grant.</summary>
    public Task SetFeedAccessAsync(Key32 feedId, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken);

    /// <summary>Adds and removes blobs belonging to a feed.</summary>
    public Task UpdateFeedBlobsAsync(Key32 feedId, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken);

    /// <summary>Records where a peer may be reached (presence, invites, pairing, SPEC §10.2).</summary>
    public Task AddAddressHintsAsync(EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken);

    /// <summary>Replaces the relays: the user's plus friends' (SPEC §10.1).</summary>
    public Task SetRelaysAsync(IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken);

    /// <summary>Changes the mDNS mode and trusted networks (SPEC §10.1).</summary>
    public Task SetMdnsAsync(MdnsMode mode, IReadOnlyCollection<string> trustedFingerprints, CancellationToken cancellationToken);

    /// <summary>The open connections.</summary>
    public Task<IReadOnlyList<PeerConnection>> GetConnectionsAsync(CancellationToken cancellationToken);

    /// <summary>Sends one <c>bitbook/1</c> message (SPEC §9.3) and returns the reply.</summary>
    /// <exception cref="NetworkException">The peer is unreachable, refused, or didn't answer in time.</exception>
    public Task<byte[]> RequestAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="RequestAsync"/>, with where the peer answered from (SPEC 1.3 §9.5): <c>ip:port</c> of a direct path,
    /// or <see langword="null"/> over a relay.
    /// </summary>
    /// <exception cref="NetworkException">The peer is unreachable, refused, or didn't answer in time.</exception>
    public Task<NetworkReply> ExchangeAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the public addresses advertised besides the ones the network finds itself (SPEC 1.3 §9.5: where friends
    /// see this device). They appear in <see cref="GetAddressesAsync"/>. At most 16, each <c>ip:port</c>.
    /// </summary>
    public Task SetExternalAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken);

    /// <summary>
    /// Sets the handler for incoming <c>bitbook/1</c> messages. It returns the reply, or <see langword="null"/> to close
    /// the stream without one. Without a handler every incoming message is closed.
    /// </summary>
    public void SetRequestHandler(IncomingRequestHandler handler);

    /// <summary>Imports a file from the folder by reference, granted to <paramref name="feedId"/> if given.</summary>
    public Task<AddedBlob> AddFileAsync(string path, Key32? feedId, CancellationToken cancellationToken);

    /// <summary>Imports a file over 256 MiB as a hash sequence of 32 MiB parts (SPEC §6.8).</summary>
    public Task<AddedBlob> AddChunkedAsync(string path, Key32? feedId, CancellationToken cancellationToken);

    /// <summary>Downloads a blob and places it (a raw blob as a new file in the folder, a hash sequence in staging).</summary>
    public Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Downloads a small blob (at most <paramref name="limit"/> bytes, at most <see cref="TransportLimits.FetchBytesMax"/>) and returns it.</summary>
    public Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken);

    /// <summary>Stops keeping and serving blobs (retention, seeding window).</summary>
    public Task DropAsync(IReadOnlyCollection<HashValue> hashes, CancellationToken cancellationToken);

    /// <summary>The blobs kept until <see cref="DropAsync"/>: what was added and what was fetched, a hash sequence by its own hash.</summary>
    public Task<IReadOnlyList<HashValue>> ListBlobsAsync(CancellationToken cancellationToken);

    /// <summary>Joins a gossip topic with bootstrap peers (SPEC §9.4). Idempotent.</summary>
    public Task JoinTopicAsync(Key32 topicId, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken);

    /// <summary>Leaves a gossip topic.</summary>
    public Task LeaveTopicAsync(Key32 topicId, CancellationToken cancellationToken);

    /// <summary>Broadcasts at most 4 KiB to a joined topic.</summary>
    public Task BroadcastAsync(Key32 topicId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>Network events from now on, until <paramref name="cancellationToken"/> is cancelled.</summary>
    public IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken);
}

/// <summary>Handles one incoming <c>bitbook/1</c> message: the reply, or <see langword="null"/> for no reply.</summary>
public delegate Task<byte[]?> IncomingRequestHandler(IncomingRequest request, CancellationToken cancellationToken);

/// <summary>How the network starts (SPEC §10.1, §15).</summary>
/// <param name="Relays">Relays (empty: none).</param>
/// <param name="Dht">Mainline DHT lookup.</param>
/// <param name="DhtPublish">Publish this device's DHT record (relay URL only).</param>
/// <param name="DhtPublicBootstrap">Fall back to the public bootstrap servers.</param>
/// <param name="DhtBootstrap">Friends' DHT nodes, as <c>ip:port</c>.</param>
/// <param name="Mdns">The mDNS mode.</param>
/// <param name="MdnsTrusted">Trusted network fingerprints.</param>
/// <param name="BindAddresses">Bind only to these <c>ip:port</c> addresses (tests); empty for the defaults.</param>
public sealed record NetworkOptions(
    IReadOnlyList<Uri> Relays,
    bool Dht,
    bool DhtPublish,
    bool DhtPublicBootstrap,
    IReadOnlyList<string> DhtBootstrap,
    MdnsMode Mdns,
    IReadOnlyList<string> MdnsTrusted,
    IReadOnlyList<string> BindAddresses)
{
    /// <summary>
    /// The UDP port to listen on if it's free, 0 for any (TODO 5.34): with the last run's, friends find this device where
    /// it was.
    /// </summary>
    public int PreferredPort { get; init; }

    /// <summary>The network settings of <c>bitbook.toml</c>.</summary>
    public static NetworkOptions From(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new NetworkOptions([.. settings.Relays.Select(r => new Uri(r))], settings.Dht, settings.DhtPublish, settings.DhtPublicBootstrap, [], settings.Mdns, settings.MdnsTrusted, []);
    }

    /// <summary>Loopback only, with no relays, DHT or mDNS: for tests.</summary>
    public static NetworkOptions LoopbackOnly { get; } = new([], false, false, false, [], MdnsMode.Off, [], ["127.0.0.1:0"]);
}

/// <summary>What a peer may do (SPEC §11.2).</summary>
public enum PeerKind
{
    /// <summary>An own <c>full</c> or <c>node</c> device: every blob and protocol.</summary>
    OwnDevice,

    /// <summary>A friend's device, or an own <c>storage</c> device: blobs only through feed grants.</summary>
    Peer,
}

/// <summary>An allowed endpoint.</summary>
/// <param name="Endpoint">Its endpoint key.</param>
/// <param name="Kind">What it may do.</param>
public sealed record Peer(EndpointKey Endpoint, PeerKind Kind);

/// <summary>Where an endpoint may be reached.</summary>
/// <param name="Direct">Direct addresses, <c>ip:port</c>.</param>
/// <param name="Relay">Its home relay, if any.</param>
public sealed record AddressHints(IReadOnlyList<string> Direct, Uri? Relay)
{
    /// <summary>No hints.</summary>
    public static AddressHints None { get; } = new([], null);
}

/// <summary>This device's addresses.</summary>
/// <param name="Direct">Direct addresses, <c>ip:port</c>; shared only with friends (invariant 8).</param>
/// <param name="Relay">The home relay, if any.</param>
public sealed record NetworkAddresses(IReadOnlyList<string> Direct, Uri? Relay)
{
    /// <summary>The DHT node's UDP port on this device's IPv4 addresses, or 0 when no DHT runs (SPEC §10.3 <c>dht</c>, E10).</summary>
    public int DhtPort { get; init; }

    /// <summary>The UDP port this device listens on, or 0 if unknown: the next start's <see cref="NetworkOptions.PreferredPort"/>.</summary>
    public int Port { get; init; }
}

/// <summary>How a connection travels.</summary>
public enum ConnectionType
{
    /// <summary>Not known yet.</summary>
    Unknown,

    /// <summary>Directly, peer to peer.</summary>
    Direct,

    /// <summary>Through a relay.</summary>
    Relay,

    /// <summary>Both, for example while upgrading to direct.</summary>
    Mixed,
}

/// <summary>An open connection.</summary>
/// <param name="Endpoint">The peer.</param>
/// <param name="Type">How it travels.</param>
/// <param name="RoundTrip">The round-trip time, if known.</param>
public sealed record PeerConnection(EndpointKey Endpoint, ConnectionType Type, TimeSpan? RoundTrip);

/// <summary>An incoming <c>bitbook/1</c> message.</summary>
/// <param name="From">The authenticated sender.</param>
/// <param name="FromStranger">Whether the sender isn't a peer: only the stranger-allowed messages apply (SPEC §9.3).</param>
/// <param name="Message">The JSON message.</param>
/// <param name="SeenAt">Where the sender was seen (<c>ip:port</c> of a direct path, SPEC 1.3 §9.5), or <see langword="null"/>.</param>
public sealed record IncomingRequest(EndpointKey From, bool FromStranger, ReadOnlyMemory<byte> Message, string? SeenAt = null);

/// <summary>A reply to a <c>bitbook/1</c> message.</summary>
/// <param name="Message">The reply.</param>
/// <param name="SeenAt">Where the peer answered from (<c>ip:port</c> of a direct path), or <see langword="null"/>.</param>
public sealed record NetworkReply(byte[] Message, string? SeenAt);

/// <summary>An imported blob.</summary>
/// <param name="Hash">The blob hash (SPEC §6.8 <c>hash</c>).</param>
/// <param name="Format">Raw or hash sequence.</param>
/// <param name="Size">The file size.</param>
/// <param name="FileHash">The whole file's BLAKE3 (SPEC §6.8 <c>file_hash</c>).</param>
public sealed record AddedBlob(HashValue Hash, BlobKind Format, long Size, HashValue FileHash);

/// <summary>A download.</summary>
/// <param name="Hash">The blob or hash-sequence hash.</param>
/// <param name="Format">Raw or hash sequence.</param>
/// <param name="Providers">Who to fetch from, in order of preference.</param>
/// <param name="Destination">For raw blobs, the new file in the folder (absolute); for hash sequences, a name in staging.</param>
/// <param name="ExpectedSize">The size the feed declares; more stops the download. An empty file is 0.</param>
/// <param name="Split">Fetch hash-sequence parts from several providers at once.</param>
public sealed record FetchRequest(HashValue Hash, BlobKind Format, IReadOnlyList<EndpointKey> Providers, string Destination, long ExpectedSize, bool Split = false);

/// <summary>Download progress.</summary>
/// <param name="BytesDone">Bytes received.</param>
/// <param name="BytesTotal">The expected total, 0 if unknown.</param>
/// <param name="Provider">The provider now serving, if known.</param>
public sealed record FetchProgress(long BytesDone, long BytesTotal, EndpointKey? Provider);

/// <summary>A finished download.</summary>
/// <param name="Path">Where it was placed.</param>
/// <param name="Size">Its size.</param>
public sealed record FetchResult(string Path, long Size);

/// <summary>Something that happened on the network.</summary>
public abstract record NetworkEvent;

/// <summary>A peer's first connection opened.</summary>
/// <param name="Endpoint">The peer.</param>
/// <param name="Type">How it travels.</param>
public sealed record PeerConnected(EndpointKey Endpoint, ConnectionType Type) : NetworkEvent;

/// <summary>A peer's last connection closed.</summary>
/// <param name="Endpoint">The peer.</param>
public sealed record PeerDisconnected(EndpointKey Endpoint) : NetworkEvent;

/// <summary>A connection moved between relay and direct.</summary>
/// <param name="Endpoint">The peer.</param>
/// <param name="Type">How it travels now.</param>
public sealed record ConnectionTypeChanged(EndpointKey Endpoint, ConnectionType Type) : NetworkEvent;

/// <summary>This device's addresses changed: update presence (at most once per 5 minutes, SPEC §10.3).</summary>
/// <param name="Addresses">The new addresses.</param>
public sealed record AddressesChanged(NetworkAddresses Addresses) : NetworkEvent;

/// <summary>The local network changed (SPEC §10.1).</summary>
/// <param name="Fingerprint">Its fingerprint, or <see langword="null"/> if unknown (untrusted).</param>
/// <param name="MdnsAnnouncing">Whether mDNS announces now.</param>
public sealed record LocalNetworkChanged(string? Fingerprint, bool MdnsAnnouncing) : NetworkEvent;

/// <summary>A gossip message arrived.</summary>
/// <param name="TopicId">The topic.</param>
/// <param name="DeliveredBy">The neighbour that delivered it (not necessarily its author).</param>
/// <param name="Message">The message.</param>
public sealed record GossipReceived(Key32 TopicId, EndpointKey DeliveredBy, ReadOnlyMemory<byte> Message) : NetworkEvent;

/// <summary>A gossip neighbour came or went.</summary>
/// <param name="TopicId">The topic.</param>
/// <param name="Endpoint">The neighbour.</param>
/// <param name="Up">Whether it came.</param>
public sealed record GossipNeighbor(Key32 TopicId, EndpointKey Endpoint, bool Up) : NetworkEvent;

/// <summary>
/// The network was restarted (the sidecar crashed or stopped responding) and its configuration replayed. Events may
/// have been missed meanwhile: ask friends for heads again (anti-entropy, SPEC §9.4).
/// </summary>
/// <param name="Restarts">How many restarts so far.</param>
public sealed record NetworkRestarted(int Restarts) : NetworkEvent;

/// <summary>The network stopped for good and won't restart (for example, an incompatible sidecar).</summary>
/// <param name="Reason">Why.</param>
public sealed record NetworkFailed(string Reason) : NetworkEvent;
