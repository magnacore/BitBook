// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.Mirrors;
using BitBook.Net;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// A friend's feed read through their storage device (SPEC §12.4, TODO 5.1d): the mirror's chain (signed by the owner's
/// primary, checked with <see cref="BatchRules"/>), its newest index (decrypted with the epoch key), and the plaintext
/// feed's heads found in it. With <see cref="Transport"/>, the ordinary sync engine then fetches the feed itself, every
/// file decrypted and checked against the hash its batch names, and verifies everything as from the owner (§8.4).
/// </summary>
/// <param name="Index">Which ciphertext holds which plaintext.</param>
/// <param name="Heads">The plaintext feed's heads, newest per chain.</param>
/// <param name="EpochKey">The epoch key.</param>
/// <param name="Storage">The storage endpoints that answered.</param>
public sealed record MirrorSource(MirrorIndex Index, IReadOnlyList<Head> Heads, Key32 EpochKey, IReadOnlyList<EndpointKey> Storage)
{
    /// <summary>The largest plaintext tried as a head (a head is a few hundred bytes).</summary>
    private const long MaxHeadBytes = 4096;

    /// <summary>The most batches walked back in one mirror chain (a bound against endless chains).</summary>
    private const int MaxBatches = 100_000;

    /// <summary>
    /// Opens <paramref name="owner"/>'s mirror of <paramref name="feed"/> at <paramref name="epoch"/> from
    /// <paramref name="storage"/>; null if no storage device answers with a mirror that verifies and opens.
    /// </summary>
    /// <param name="network">The network.</param>
    /// <param name="owner">The feed's owner.</param>
    /// <param name="feed">The plaintext feed.</param>
    /// <param name="epoch">The epoch whose mirror is read.</param>
    /// <param name="epochKey">That epoch's key.</param>
    /// <param name="ownerDevices">The owner's device list, which the mirror's batches are checked against.</param>
    /// <param name="storage">The owner's storage endpoints, asked in order.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    /// <param name="refusals">If given, why each storage device's answer wasn't used, for the log.</param>
    public static async Task<MirrorSource?> OpenAsync(
        INetworkTransport network, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey, DeviceList ownerDevices, IReadOnlyList<EndpointKey> storage, CancellationToken cancellationToken,
        ICollection<string>? refusals = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        foreach (EndpointKey endpoint in storage)
        {
            try
            {
                if (await IndexAsync(network, owner, feed, epoch, epochKey, ownerDevices, endpoint, refusals, cancellationToken).ConfigureAwait(false) is { } index)
                {
                    List<Head> plainHeads = await HeadsAsync(network, index, epochKey, [endpoint], feed.FeedId(owner), owner, cancellationToken).ConfigureAwait(false);
                    return new MirrorSource(index, plainHeads, epochKey, [endpoint]);
                }
            }
            catch (NetworkException e)
            {
                // That storage device can't be reached: the next one.
                refusals?.Add($"{endpoint}: {e.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Opens the mirror only to fetch <paramref name="wanted"/>, a file of the feed: from the storage devices whose index lists
    /// it, without reading any heads. Null if none does. The other parameters are <see cref="OpenAsync"/>'s.
    /// </summary>
    public static async Task<MirrorSource?> FindAsync(
        INetworkTransport network, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey, DeviceList ownerDevices, IReadOnlyList<EndpointKey> storage, HashValue wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        foreach (EndpointKey endpoint in storage)
        {
            try
            {
                if (await IndexAsync(network, owner, feed, epoch, epochKey, ownerDevices, endpoint, null, cancellationToken).ConfigureAwait(false) is { } index && index.Entries.Any(e => e.Plain == wanted))
                {
                    return new MirrorSource(index, [], epochKey, [endpoint]);
                }
            }
            catch (NetworkException)
            {
                // That storage device can't be reached: the next one.
            }
        }

        return null;
    }

    /// <summary>The newest index of the mirror one storage device serves, its chain verified; null if it has none that opens.</summary>
    private static async Task<MirrorIndex?> IndexAsync(
        INetworkTransport network, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey, DeviceList ownerDevices, EndpointKey endpoint, ICollection<string>? refusals, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(ownerDevices);
        FeedName mirror = Mirrors.MirrorOf(feed, epoch);
        Key32 mirrorId = mirror.FeedId(owner);
        byte[] query = new HeadsQuery(owner, [mirrorId]).ToBytes();
        byte[] answer = await network.RequestAsync(endpoint, query, null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!Message.TryParse(answer, out JsonObject? message, out string? type, out _) || type != HeadsReply.Type
            || !HeadsReply.TryRead(message, owner, out HeadsReply? reply, out _) || reply.Feeds.FirstOrDefault(f => f.FeedId == mirrorId) is not { } heads)
        {
            refusals?.Add($"{endpoint}: no heads of {mirror.Name}");
            return null;
        }

        IReadOnlyList<EndpointKey> from = [endpoint];
        AddOp? newestIndex = null;
        long newestSeq = 0;
        foreach (Head head in heads.Heads.Where(h => h.Feed == mirrorId && h.Owner == owner))
        {
            // Walk the chain from its head, each batch checked: the primary's, linked, within the rules.
            HashValue? next = head.BatchHash;
            for (int walked = 0; next is HashValue hash && walked < MaxBatches; walked++)
            {
                byte[] bytes = await network.FetchBytesAsync(hash, from, Limits.BatchBytes, cancellationToken).ConfigureAwait(false);
                if (!Batch.TryParse(bytes, out Batch? batch, out _) || batch.Hash != hash || batch.Feed != mirrorId || batch.Signer != head.Signer
                    || BatchRules.Check(batch, mirror, ownerDevices) is not null)
                {
                    refusals?.Add($"{endpoint}: batch {hash} doesn't verify");
                    return null;
                }

                foreach (AddOp op in batch.Ops.OfType<AddOp>().Where(o => o.Path.StartsWith("index/", StringComparison.Ordinal)))
                {
                    if (long.TryParse(op.Path["index/".Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long seq) && seq > newestSeq)
                    {
                        (newestIndex, newestSeq) = (op, seq);
                    }
                }

                next = batch.Prev;
            }
        }

        if (newestIndex is null)
        {
            refusals?.Add($"{endpoint}: no index in {mirror.Name}");
            return null;
        }

        byte[] stored = await network.FetchBytesAsync(newestIndex.Hash, from, (int)Math.Min(newestIndex.Size, TransportLimits.FetchBytesMax), cancellationToken).ConfigureAwait(false);
        if (Hashing.Blake3(stored) != newestIndex.Hash || !MirrorIndex.TryDecrypt(stored, epochKey, out MirrorIndex? index, out _)
            || index.FeedId != feed.FeedId(owner) || index.Epoch != epoch)
        {
            refusals?.Add($"{endpoint}: index/{newestSeq} doesn't open");
            return null;
        }

        return index;
    }

    /// <summary>A transport that answers the sync engine's fetches from this mirror, decrypted and checked.</summary>
    public INetworkTransport Transport(INetworkTransport inner) => new DecryptingTransport(inner, this);

    /// <summary>The plaintext feed's heads: the newest valid head per chain among the small files of the mirror.</summary>
    private static async Task<List<Head>> HeadsAsync(
        INetworkTransport network, MirrorIndex index, Key32 epochKey, IReadOnlyList<EndpointKey> from, Key32 feedId, IdentityKey owner, CancellationToken cancellationToken)
    {
        Dictionary<SigningKey, Head> newest = [];
        foreach (MirrorEntry entry in index.Entries.Where(e => e.Size <= MaxHeadBytes))
        {
            byte[] cipher = await network.FetchBytesAsync(entry.Cipher, from, (int)EncryptedBlob.CiphertextLength(entry.Size), cancellationToken).ConfigureAwait(false);
            if (EncryptedBlob.TryDecrypt(cipher, EncryptedBlob.BlobKey(epochKey, entry.Plain), entry.Plain, out byte[]? plain, out _, out _)
                && Head.TryParse(plain, out Head? head, out _) && head.Feed == feedId && head.Owner == owner
                && (!newest.TryGetValue(head.Signer, out Head? held) || head.Seq > held.Seq))
            {
                newest[head.Signer] = head;
            }
        }

        return [.. newest.Values];
    }

    /// <summary>
    /// The sync engine's network, with fetches answered from the mirror: a plaintext hash is looked up in the index, its
    /// ciphertext fetched from the storage device, decrypted with its blob key and checked against the hash asked for.
    /// Anything the mirror doesn't hold isn't found. Everything else goes to the real network.
    /// </summary>
    private sealed class DecryptingTransport(INetworkTransport inner, MirrorSource source) : INetworkTransport
    {
        private readonly Dictionary<HashValue, MirrorEntry> _entries = source.Index.Entries.ToDictionary(e => e.Plain);

        public EndpointKey LocalEndpoint => inner.LocalEndpoint;

        public async Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken)
        {
            MirrorEntry entry = Entry(hash);
            if (entry.Size > limit)
            {
                throw new NetworkException(NetworkErrorKind.TooLarge, $"{hash} is larger than {limit} bytes.");
            }

            byte[] cipher = await inner.FetchBytesAsync(entry.Cipher, source.Storage, (int)Math.Min(EncryptedBlob.CiphertextLength(entry.Size), TransportLimits.FetchBytesMax), cancellationToken).ConfigureAwait(false);
            return EncryptedBlob.TryDecrypt(cipher, EncryptedBlob.BlobKey(source.EpochKey, hash), hash, out byte[]? plain, out _, out string? error)
                ? plain
                : throw new NetworkException(NetworkErrorKind.NotFound, $"The mirror's copy of {hash} doesn't open: {error}");
        }

        public async Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            MirrorEntry entry = Entry(request.Hash);
            long cipherLength = EncryptedBlob.CiphertextLength(entry.Size);

            // A ciphertext over 256 MiB is a hash sequence like any other file of that size (SPEC §6.8), and so arrives in staging.
            FetchRequest cipher = cipherLength > Limits.RawBlobMaxBytes
                ? new FetchRequest(entry.Cipher, Core.Records.BlobKind.HashSeq, source.Storage, Guid.NewGuid().ToString("N"), cipherLength, Split: true)
                : new FetchRequest(entry.Cipher, Core.Records.BlobKind.Raw, source.Storage, request.Destination + ".cipher", cipherLength);
            string cipherPath = (await inner.FetchAsync(cipher, progress, cancellationToken).ConfigureAwait(false)).Path;

            // What was asked for as a hash sequence goes to staging too, beside its (always longer) ciphertext.
            string destination = request.Format == Core.Records.BlobKind.HashSeq
                ? Path.Combine(Path.GetDirectoryName(cipherPath)!, Path.GetFileName(request.Destination))
                : request.Destination;
            try
            {
                bool opened;
                string? error;
                await using (FileStream input = File.OpenRead(cipherPath))
                await using (FileStream output = new(destination, FileMode.Create, FileAccess.Write))
                {
                    opened = EncryptedBlob.TryDecrypt(input, output, EncryptedBlob.BlobKey(source.EpochKey, request.Hash), out _, out _, out error);
                }

                // The hash the batch names: BLAKE3, or the hash sequence's for a file over 256 MiB (SPEC §6.8).
                if (!opened || (await BlobHasher.HashFileAsync(destination, cancellationToken).ConfigureAwait(false)).Hash != request.Hash)
                {
                    PatientFile.Delete(destination);
                    throw new NetworkException(NetworkErrorKind.NotFound, $"The mirror's copy of {request.Hash} doesn't open or doesn't match: {error ?? "another file"}");
                }

                return new FetchResult(destination, entry.Size);
            }
            finally
            {
                PatientFile.Delete(cipherPath);
            }
        }

        public Task StartAsync(NetworkOptions options, CancellationToken cancellationToken) => inner.StartAsync(options, cancellationToken);

        public Task<NetworkAddresses> GetAddressesAsync(CancellationToken cancellationToken) => inner.GetAddressesAsync(cancellationToken);

        public Task SetPeersAsync(IReadOnlyCollection<Peer> peers, CancellationToken cancellationToken) => inner.SetPeersAsync(peers, cancellationToken);

        public Task SetFeedAccessAsync(Key32 feedId, IReadOnlyCollection<EndpointKey> readers, CancellationToken cancellationToken) => inner.SetFeedAccessAsync(feedId, readers, cancellationToken);

        public Task UpdateFeedBlobsAsync(Key32 feedId, IReadOnlyCollection<HashValue> add, IReadOnlyCollection<HashValue> remove, CancellationToken cancellationToken) => inner.UpdateFeedBlobsAsync(feedId, add, remove, cancellationToken);

        public Task AddAddressHintsAsync(EndpointKey endpoint, AddressHints hints, CancellationToken cancellationToken) => inner.AddAddressHintsAsync(endpoint, hints, cancellationToken);

        public Task SetRelaysAsync(IReadOnlyCollection<Uri> relays, CancellationToken cancellationToken) => inner.SetRelaysAsync(relays, cancellationToken);

        public Task SetMdnsAsync(Core.Settings.MdnsMode mode, IReadOnlyCollection<string> trustedFingerprints, CancellationToken cancellationToken) => inner.SetMdnsAsync(mode, trustedFingerprints, cancellationToken);

        public Task<IReadOnlyList<PeerConnection>> GetConnectionsAsync(CancellationToken cancellationToken) => inner.GetConnectionsAsync(cancellationToken);

        public Task<byte[]> RequestAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken) => inner.RequestAsync(endpoint, message, hints, timeout, cancellationToken);


        public Task<NetworkReply> ExchangeAsync(EndpointKey endpoint, ReadOnlyMemory<byte> message, AddressHints? hints, TimeSpan timeout, CancellationToken cancellationToken) =>

            inner.ExchangeAsync(endpoint, message, hints, timeout, cancellationToken);


        public Task SetExternalAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken cancellationToken) => inner.SetExternalAddressesAsync(addresses, cancellationToken);

        public void SetRequestHandler(IncomingRequestHandler handler) => inner.SetRequestHandler(handler);

        public Task<AddedBlob> AddFileAsync(string path, Key32? feedId, CancellationToken cancellationToken) => inner.AddFileAsync(path, feedId, cancellationToken);

        public Task<AddedBlob> AddChunkedAsync(string path, Key32? feedId, CancellationToken cancellationToken) => inner.AddChunkedAsync(path, feedId, cancellationToken);

        public Task DropAsync(IReadOnlyCollection<HashValue> hashes, CancellationToken cancellationToken) => inner.DropAsync(hashes, cancellationToken);

        public Task JoinTopicAsync(Key32 topicId, IReadOnlyCollection<EndpointKey> bootstrap, CancellationToken cancellationToken) => inner.JoinTopicAsync(topicId, bootstrap, cancellationToken);

        public Task LeaveTopicAsync(Key32 topicId, CancellationToken cancellationToken) => inner.LeaveTopicAsync(topicId, cancellationToken);

        public Task BroadcastAsync(Key32 topicId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken) => inner.BroadcastAsync(topicId, message, cancellationToken);

        public IAsyncEnumerable<NetworkEvent> SubscribeAsync(CancellationToken cancellationToken) => inner.SubscribeAsync(cancellationToken);

        // The real network belongs to the daemon: this view doesn't dispose it.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private MirrorEntry Entry(HashValue hash) =>
            _entries.TryGetValue(hash, out MirrorEntry? entry) ? entry : throw new NetworkException(NetworkErrorKind.NotFound, $"{hash} isn't in the mirror.");
    }
}
