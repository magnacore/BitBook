// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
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
/// Reads friends' feeds through their storage devices (SPEC §12.4, TODO 5.1d): a mirror's newest batches (signed by the
/// owner's primary, checked with <see cref="BatchRules"/>), its newest index (decrypted with the epoch key), and the
/// plaintext feed's heads found in it.
/// </summary>
/// <remarks>
/// <b>A read costs what's new, not the whole history</b> (TODO 5.35). The chain is followed back only to its newest index:
/// that batch's signature covers it, and the batches before it say nothing more. Heads carry no name in a mirror, so small
/// files have to be opened to find them; what the held feed names already, and what was opened in an earlier read, can't be
/// a new head. One of these lives as long as the network runs: what it remembers is gone when the daemon locks.
/// </remarks>
/// <param name="folder">The BitBook folder: an index over 4 MiB passes through its <c>.local/tmp/</c>.</param>
public sealed class MirrorReader(string folder)
{
    /// <summary>The largest plaintext tried as a head (a head is a few hundred bytes).</summary>
    private const long MaxHeadBytes = 4096;

    /// <summary>The most batches followed back in one mirror chain (a bound against endless chains).</summary>
    private const int MaxBatches = 100_000;

    /// <summary>The largest index read: room for some 300,000 files in one epoch.</summary>
    private const long MaxIndexBytes = 64L * 1024 * 1024;

    /// <summary>How many small files are fetched at once.</summary>
    private const int AtOnce = 8;

    private readonly ConcurrentDictionary<(IdentityKey Owner, string Feed), Read> _last = new();
    private readonly ConcurrentDictionary<HashValue, bool> _fetched = new();

    /// <summary>What the last read of a feed's mirror found: for which state of the mirror, and every head in it.</summary>
    private sealed record Read(Opened From, IReadOnlyDictionary<HashValue, Head> Heads);

    /// <summary>A mirror's newest index, and the batches its chains ended with then.</summary>
    private sealed record Opened(IReadOnlySet<HashValue> Tips, MirrorIndex Index)
    {
        public HashSet<HashValue> Plain { get; } = [.. Index.Entries.Select(e => e.Plain)];
    }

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
    /// <param name="known">The hashes the feed held here names (asked for only if nothing is remembered); none of them is a head.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    /// <param name="refusals">If given, why each storage device's answer wasn't used, for the log.</param>
    public async Task<MirrorSource?> OpenAsync(
        INetworkTransport network, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey, DeviceList ownerDevices, IReadOnlyList<EndpointKey> storage,
        Func<IReadOnlySet<HashValue>>? known, CancellationToken cancellationToken, ICollection<string>? refusals = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        foreach (EndpointKey endpoint in storage)
        {
            try
            {
                if (await IndexAsync(network, owner, feed, epoch, epochKey, ownerDevices, endpoint, refusals, cancellationToken).ConfigureAwait(false) is not { } opened)
                {
                    continue;
                }

                Read? last = Last(owner, feed, epoch);
                IReadOnlyDictionary<HashValue, Head> heads = last?.From == opened
                    ? last.Heads
                    : await HeadsAsync(network, opened, last, known, epochKey, endpoint, feed.FeedId(owner), owner, cancellationToken).ConfigureAwait(false);
                _last[(owner, feed.Name)] = new Read(opened, heads);
                return new MirrorSource(opened.Index, [.. heads.Values.GroupBy(h => h.Signer).Select(chain => chain.MaxBy(h => h.Seq)!)], epochKey, [endpoint]);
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
    /// Opens the mirror only to fetch <paramref name="wanted"/>, a file of the feed: from a storage device whose index lists
    /// it, without looking for heads. Null if none does. The other parameters are <see cref="OpenAsync"/>'s.
    /// </summary>
    public async Task<MirrorSource?> FindAsync(
        INetworkTransport network, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey, DeviceList ownerDevices, IReadOnlyList<EndpointKey> storage, HashValue wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        foreach (EndpointKey endpoint in storage)
        {
            try
            {
                if (await IndexAsync(network, owner, feed, epoch, epochKey, ownerDevices, endpoint, null, cancellationToken).ConfigureAwait(false) is { } opened && opened.Plain.Contains(wanted))
                {
                    return new MirrorSource(opened.Index, [], epochKey, [endpoint]);
                }
            }
            catch (NetworkException)
            {
                // That storage device can't be reached: the next one.
            }
        }

        return null;
    }

    /// <summary>
    /// A view of <paramref name="network"/> that answers the sync engine's fetches from a mirror, decrypted and checked.
    /// Dispose it after the sync: what was fetched from mirrors then leaves the blob store.
    /// </summary>
    public INetworkTransport Through(MirrorSource source, INetworkTransport network)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(network);
        return new DecryptingTransport(network, source, _fetched);
    }

    private Read? Last(IdentityKey owner, FeedName feed, long epoch) =>
        _last.TryGetValue((owner, feed.Name), out Read? read) && read.From.Index.Epoch == epoch ? read : null;

    /// <summary>The newest index of the mirror one storage device serves, its batch verified; null if it has none that opens.</summary>
    private async Task<Opened?> IndexAsync(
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

        List<Head> tips = [.. heads.Heads.Where(h => h.Feed == mirrorId && h.Owner == owner)];
        HashSet<HashValue> now = [.. tips.Select(h => h.BatchHash)];
        if (Last(owner, feed, epoch) is { } last && last.From.Tips.SetEquals(now))
        {
            return last.From;
        }

        IReadOnlyList<EndpointKey> from = [endpoint];
        AddOp? newest = null;
        long newestSeq = 0;
        foreach (Head head in tips)
        {
            // Back from the head to the first batch with an index, each one checked: the primary's, linked, within the
            // rules. Every index in a chain is newer than the ones before it.
            bool found = false;
            HashValue? next = head.BatchHash;
            for (int walked = 0; !found && next is HashValue hash && walked < MaxBatches; walked++)
            {
                byte[] bytes = await FetchBytesAsync(network, hash, from, Limits.BatchBytes, cancellationToken).ConfigureAwait(false);
                if (!Batch.TryParse(bytes, out Batch? batch, out _) || batch.Hash != hash || batch.Feed != mirrorId || batch.Signer != head.Signer
                    || BatchRules.Check(batch, mirror, ownerDevices) is not null)
                {
                    refusals?.Add($"{endpoint}: batch {hash} doesn't verify");
                    return null;
                }

                foreach (AddOp op in batch.Ops.OfType<AddOp>())
                {
                    if (TryReadIndexSeq(op.Path, out long seq))
                    {
                        found = true;
                        if (seq > newestSeq)
                        {
                            (newest, newestSeq) = (op, seq);
                        }
                    }
                }

                next = batch.Prev;
            }
        }

        if (newest is null || newest.Size > MaxIndexBytes)
        {
            refusals?.Add(newest is null ? $"{endpoint}: no index in {mirror.Name}" : $"{endpoint}: index/{newestSeq} is {newest.Size} bytes");
            return null;
        }

        byte[] stored = await FetchIndexAsync(network, newest, from, cancellationToken).ConfigureAwait(false);
        if (Hashing.Blake3(stored) != newest.Hash || !MirrorIndex.TryDecrypt(stored, epochKey, out MirrorIndex? index, out _)
            || index.FeedId != feed.FeedId(owner) || index.Epoch != epoch)
        {
            refusals?.Add($"{endpoint}: index/{newestSeq} doesn't open");
            return null;
        }

        return new Opened(now, index);
    }

    private static bool TryReadIndexSeq(string path, out long seq)
    {
        const string Folder = "index/";
        seq = 0;
        return path.StartsWith(Folder, StringComparison.Ordinal) && long.TryParse(path[Folder.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    /// <summary>The plaintext feed's heads in this index: those found before that it still lists, and those among its new small files.</summary>
    private async Task<IReadOnlyDictionary<HashValue, Head>> HeadsAsync(
        INetworkTransport network, Opened opened, Read? last, Func<IReadOnlySet<HashValue>>? known, Key32 epochKey, EndpointKey from, Key32 feedId, IdentityKey owner, CancellationToken cancellationToken)
    {
        IReadOnlySet<HashValue> tried = last?.From.Plain ?? known?.Invoke() ?? new HashSet<HashValue>();
        ConcurrentDictionary<HashValue, Head> heads = new((last?.Heads ?? new Dictionary<HashValue, Head>()).Where(h => opened.Plain.Contains(h.Key)));
        await Parallel.ForEachAsync(
            opened.Index.Entries.Where(e => e.Size <= MaxHeadBytes && !tried.Contains(e.Plain)),
            new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken },
            async (entry, ct) =>
            {
                byte[] cipher = await FetchBytesAsync(network, entry.Cipher, [from], (int)EncryptedBlob.CiphertextLength(entry.Size), ct).ConfigureAwait(false);
                if (EncryptedBlob.TryDecrypt(cipher, EncryptedBlob.BlobKey(epochKey, entry.Plain), entry.Plain, out byte[]? plain, out _, out _)
                    && Head.TryParse(plain, out Head? head, out _) && head.Feed == feedId && head.Owner == owner)
                {
                    heads[entry.Plain] = head;
                }
            }).ConfigureAwait(false);
        return heads;
    }

    /// <summary>An index's stored bytes, through a temporary file if it's larger than what comes back as bytes.</summary>
    private async Task<byte[]> FetchIndexAsync(INetworkTransport network, AddOp index, IReadOnlyList<EndpointKey> from, CancellationToken cancellationToken)
    {
        if (index.Size <= TransportLimits.FetchBytesMax)
        {
            return await FetchBytesAsync(network, index.Hash, from, (int)Math.Max(index.Size, 1), cancellationToken).ConfigureAwait(false);
        }

        string directory = Path.Combine(folder, ".local", "tmp");
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            _fetched.TryAdd(index.Hash, true);
            await network.FetchAsync(new FetchRequest(index.Hash, Core.Records.BlobKind.Raw, from, temporary, index.Size), null, cancellationToken).ConfigureAwait(false);
            return await File.ReadAllBytesAsync(temporary, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            PatientFile.Delete(temporary);
        }
    }

    /// <summary>Fetches a small blob and notes it: it stays in the blob store until the read is over (<see cref="Through"/>).</summary>
    private Task<byte[]> FetchBytesAsync(INetworkTransport network, HashValue hash, IReadOnlyList<EndpointKey> from, int limit, CancellationToken cancellationToken)
    {
        _fetched.TryAdd(hash, true);
        return network.FetchBytesAsync(hash, from, limit, cancellationToken);
    }
}
