// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Contracts;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Manifests;
using BitBook.Core.Mirrors;
using BitBook.Net;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// A friend's feed as their storage device holds it, opened by a <see cref="MirrorReader"/>. Through
/// <see cref="MirrorReader.Through"/>, the ordinary sync engine then fetches the feed itself, every file decrypted and
/// checked against the hash its batch names, and verifies everything as from the owner (SPEC §8.4).
/// </summary>
/// <param name="Index">Which ciphertext holds which plaintext.</param>
/// <param name="Heads">The plaintext feed's heads, newest per chain.</param>
/// <param name="EpochKey">The epoch key.</param>
/// <param name="Storage">The storage endpoint that answered.</param>
public sealed record MirrorSource(MirrorIndex Index, IReadOnlyList<Head> Heads, Key32 EpochKey, IReadOnlyList<EndpointKey> Storage);

/// <summary>
/// The sync engine's network, with fetches answered from a mirror: a plaintext hash is looked up in the index, its
/// ciphertext fetched from the storage device, decrypted with its blob key and checked against the hash asked for. Anything
/// the mirror doesn't hold isn't found. Everything else goes to the real network. Disposing it makes the blob store forget
/// the ciphertexts: nobody asks this device for them, and the folder has the plaintext.
/// </summary>
/// <param name="inner">The network.</param>
/// <param name="source">The mirror.</param>
/// <param name="fetched">What the blob store holds from mirrors: every fetch is noted here.</param>
internal sealed class DecryptingTransport(INetworkTransport inner, MirrorSource source, ConcurrentDictionary<HashValue, bool> fetched) : DelegatingTransport(inner)
{
    /// <summary>The most hashes in one call to the blob store.</summary>
    private const int DropAtOnce = 1000;

    private readonly Dictionary<HashValue, MirrorEntry> _entries = source.Index.Entries.ToDictionary(e => e.Plain);

    /// <inheritdoc />
    public override async Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken)
    {
        MirrorEntry entry = Entry(hash);
        if (entry.Size > limit)
        {
            throw new NetworkException(NetworkErrorKind.TooLarge, $"{hash} is larger than {limit} bytes.");
        }

        fetched.TryAdd(entry.Cipher, true);
        byte[] cipher = await Inner.FetchBytesAsync(entry.Cipher, source.Storage, (int)Math.Min(EncryptedBlob.CiphertextLength(entry.Size), TransportLimits.FetchBytesMax), cancellationToken).ConfigureAwait(false);
        return EncryptedBlob.TryDecrypt(cipher, EncryptedBlob.BlobKey(source.EpochKey, hash), hash, out byte[]? plain, out _, out string? error)
            ? plain
            : throw new NetworkException(NetworkErrorKind.NotFound, $"The mirror's copy of {hash} doesn't open: {error}");
    }

    /// <inheritdoc />
    public override async Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        MirrorEntry entry = Entry(request.Hash);
        long cipherLength = EncryptedBlob.CiphertextLength(entry.Size);

        // A ciphertext over 256 MiB is a hash sequence like any other file of that size (SPEC §6.8), and so arrives in staging.
        FetchRequest cipher = cipherLength > Limits.RawBlobMaxBytes
            ? new FetchRequest(entry.Cipher, Core.Records.BlobKind.HashSeq, source.Storage, Guid.NewGuid().ToString("N"), cipherLength, Split: true)
            : new FetchRequest(entry.Cipher, Core.Records.BlobKind.Raw, source.Storage, request.Destination + ".cipher", cipherLength);
        fetched.TryAdd(entry.Cipher, true);
        string cipherPath = (await Inner.FetchAsync(cipher, progress, cancellationToken).ConfigureAwait(false)).Path;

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

    /// <summary>Drops every ciphertext fetched, here and by the reader; the network itself belongs to the daemon and stays.</summary>
    public override async ValueTask DisposeAsync()
    {
        try
        {
            foreach (HashValue[] some in fetched.Keys.Chunk(DropAtOnce))
            {
                await Inner.DropAsync(some, CancellationToken.None).ConfigureAwait(false);
                foreach (HashValue hash in some)
                {
                    fetched.TryRemove(hash, out _);
                }
            }
        }
        catch (Exception e) when (e is NetworkException or ObjectDisposedException)
        {
            // Stopping: they stay noted, and go after the next read.
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private MirrorEntry Entry(HashValue hash) =>
        _entries.TryGetValue(hash, out MirrorEntry? entry) ? entry : throw new NetworkException(NetworkErrorKind.NotFound, $"{hash} isn't in the mirror.");
}
