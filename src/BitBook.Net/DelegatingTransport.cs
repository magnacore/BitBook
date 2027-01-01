// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Settings;

namespace BitBook.Net;

/// <summary>
/// A view of another transport that passes every call on. A view that answers some calls itself overrides just those
/// (reading through a storage device, or a test that counts). The network belongs to whoever started it: a view doesn't
/// dispose it.
/// </summary>
/// <param name="inner">The transport behind it.</param>
public abstract class DelegatingTransport(INetworkTransport inner) : INetworkTransport
{
    /// <summary>The transport behind this view.</summary>
    protected INetworkTransport Inner { get; } = inner;

    /// <inheritdoc />
    public virtual EndpointKey LocalEndpoint => Inner.LocalEndpoint;

    /// <inheritdoc />
    public virtual Task StartAsync(NetworkOptions options, CancellationToken cancellationToken) => Inner.StartAsync(options, cancellationToken);

    /// <inheritdoc />
    public virtual Task<NetworkAddresses> GetAddressesAsync(CancellationToken cancellationToken) => Inner.GetAddressesAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task SetPeersAsync(IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken) => Inner.SetPeersAsync(peers, cancellationToken);

    /// <inheritdoc />
    public virtual Task SetFeedAccessAsync(Key32 feedId, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken) => Inner.SetFeedAccessAsync(feedId, readers, cancellationToken);

    /// <inheritdoc />
    public virtual Task UpdateFeedBlobsAsync(Key32 feedId, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken) =>
        Inner.UpdateFeedBlobsAsync(feedId, add, remove, cancellationToken);

    /// <inheritdoc />
    public virtual Task AddAddressHintsAsync(EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken) => Inner.AddAddressHintsAsync(endpoint, hints, cancellationToken);

    /// <inheritdoc />
    public virtual Task SetRelaysAsync(IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken) => Inner.SetRelaysAsync(relays, cancellationToken);

    /// <inheritdoc />
    public virtual Task SetMdnsAsync(MdnsMode mode, IReadOnlyCollection<string> trustedFingerprints, CancellationToken cancellationToken) => Inner.SetMdnsAsync(mode, trustedFingerprints, cancellationToken);

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<PeerConnection>> GetConnectionsAsync(CancellationToken cancellationToken) => Inner.GetConnectionsAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task<byte[]> RequestAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken) =>
        Inner.RequestAsync(endpoint, message, hints, timeout, cancellationToken);

    /// <inheritdoc />
    public virtual Task<NetworkReply> ExchangeAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken) =>
        Inner.ExchangeAsync(endpoint, message, hints, timeout, cancellationToken);

    /// <inheritdoc />
    public virtual Task SetExternalAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken) => Inner.SetExternalAddressesAsync(addresses, cancellationToken);

    /// <inheritdoc />
    public virtual void SetRequestHandler(IncomingRequestHandler handler) => Inner.SetRequestHandler(handler);

    /// <inheritdoc />
    public virtual Task<AddedBlob> AddFileAsync(string path, Key32? feedId, CancellationToken cancellationToken) => Inner.AddFileAsync(path, feedId, cancellationToken);

    /// <inheritdoc />
    public virtual Task<AddedBlob> AddChunkedAsync(string path, Key32? feedId, CancellationToken cancellationToken) => Inner.AddChunkedAsync(path, feedId, cancellationToken);

    /// <inheritdoc />
    public virtual Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken) => Inner.FetchAsync(request, progress, cancellationToken);

    /// <inheritdoc />
    public virtual Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken) =>
        Inner.FetchBytesAsync(hash, providers, limit, cancellationToken);

    /// <inheritdoc />
    public virtual Task DropAsync(IReadOnlyCollection<HashValue> hashes, CancellationToken cancellationToken) => Inner.DropAsync(hashes, cancellationToken);

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<HashValue>> ListBlobsAsync(CancellationToken cancellationToken) => Inner.ListBlobsAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task JoinTopicAsync(Key32 topicId, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken) => Inner.JoinTopicAsync(topicId, bootstrap, cancellationToken);

    /// <inheritdoc />
    public virtual Task LeaveTopicAsync(Key32 topicId, CancellationToken cancellationToken) => Inner.LeaveTopicAsync(topicId, cancellationToken);

    /// <inheritdoc />
    public virtual Task BroadcastAsync(Key32 topicId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => Inner.BroadcastAsync(topicId, message, cancellationToken);

    /// <inheritdoc />
    public virtual IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken) => Inner.SubscribeAsync(cancellationToken);

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
