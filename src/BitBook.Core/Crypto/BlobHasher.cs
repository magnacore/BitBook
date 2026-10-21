// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Core.Crypto;

/// <summary>A file's blob identity (SPEC §6.8).</summary>
/// <param name="FileHash">The BLAKE3 of the whole file (<c>file_hash</c>).</param>
/// <param name="Hash">
/// The blob hash (<c>hash</c>): the file hash for a raw blob, or the BLAKE3 of the concatenated 32 MiB part hashes
/// for a hash sequence.
/// </param>
/// <param name="Size">The file size.</param>
/// <param name="PartSize">32 MiB for a hash sequence, <see langword="null"/> for a raw blob.</param>
public sealed record BlobHashes(HashValue FileHash, HashValue Hash, long Size, long? PartSize)
{
    /// <summary>Whether the blob is a hash sequence.</summary>
    public bool IsSequence => PartSize is not null;
}

/// <summary>
/// Hashes a file in one pass, however it's read: the whole-file BLAKE3 and, for a hash sequence, every 32 MiB part's
/// BLAKE3 (SPEC §6.8, test vector <c>derive.json</c> → <c>hash_sequence</c>). Files over 256 MiB are hash sequences;
/// that's a constant of <c>format: 1</c>.
/// </summary>
public sealed class BlobHasher : IDisposable
{
    private readonly global::Blake3.Hasher _file = global::Blake3.Hasher.New();
    private readonly List<byte> _parts = [];
    private global::Blake3.Hasher? _part;
    private long _partFill;
    private long _size;
    private bool _finished;

    /// <summary>Starts hashing. A sequence's part hashes are only computed when <paramref name="sequence"/> is set.</summary>
    public BlobHasher(bool sequence)
    {
        _part = sequence ? global::Blake3.Hasher.New() : null;
    }

    /// <summary>A hasher for a file of <paramref name="size"/> bytes: a hash sequence above 256 MiB.</summary>
    public static BlobHasher ForSize(long size)
    {
        return new BlobHasher(size > Limits.RawBlobMaxBytes);
    }

    /// <summary>Hashes a file from disk, streamed in 1 MiB chunks.</summary>
    public static async Task<BlobHashes> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        await using FileStream stream = OpenRead(path);
        using BlobHasher hasher = ForSize(stream.Length);
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.Update(buffer.AsSpan(0, read));
        }

        return hasher.Finish();
    }

    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/>, hashing what's written.</summary>
    public static async Task<BlobHashes> CopyAsync(string source, string destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        await using FileStream input = OpenRead(source);
        await using FileStream output = new(destination, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous });
        using BlobHasher hasher = ForSize(input.Length);
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.Update(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);

        // The hasher decided raw or sequence from the size when opened; a file that grew meanwhile is refused.
        BlobHashes hashes = hasher.Finish();
        if (hashes.IsSequence != hashes.Size > Limits.RawBlobMaxBytes)
        {
            throw new IOException($"{source} changed size while it was copied.");
        }

        return hashes;
    }

    /// <summary>Adds the next bytes of the file.</summary>
    public void Update(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _file.Update(data);
        _size += data.Length;
        while (_part is not null && data.Length > 0)
        {
            int take = (int)Math.Min(data.Length, Limits.PartSizeBytes - _partFill);
            _part.Update(data[..take]);
            _partFill += take;
            data = data[take..];
            if (_partFill == Limits.PartSizeBytes)
            {
                ClosePart();
            }
        }
    }

    /// <summary>The hashes of everything added.</summary>
    public BlobHashes Finish()
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;
        HashValue file = Finalize(_file);
        if (_part is null)
        {
            return new BlobHashes(file, file, _size, null);
        }

        if (_partFill > 0 || _parts.Count == 0)
        {
            ClosePart();
        }

        return new BlobHashes(file, Hashing.Blake3([.. _parts]), _size, Limits.PartSizeBytes);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _finished = true;
        _file.Dispose();
        _part?.Dispose();
    }

    private void ClosePart()
    {
        _parts.AddRange(Finalize(_part!).Bytes.Span);
        _part!.Dispose();
        _part = global::Blake3.Hasher.New();
        _partFill = 0;
    }

    private static HashValue Finalize(global::Blake3.Hasher hasher)
    {
        byte[] output = new byte[Key32.Length];
        hasher.Finalize(output);
        return new HashValue(new Key32(output));
    }

    private static FileStream OpenRead(string path)
    {
        return new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.Asynchronous | FileOptions.SequentialScan });
    }
}
