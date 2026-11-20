// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using BitBook.Core.Encodings;
using Geralt;

namespace BitBook.Core.Crypto;

/// <summary>
/// Encrypted blobs for storage nodes (SPEC §12.3):
/// <c>"BBE1" || uint64_be(epoch) || secretstream_header (24) || chunk_1 || … || chunk_n</c>, libsodium's
/// <c>secretstream</c> XChaCha20-Poly1305 (through Geralt, D5) over 64 KiB plaintext chunks, each 17 bytes longer, with
/// empty associated data. Only the last chunk is <c>FINAL</c>: an empty plaintext is one empty <c>FINAL</c> chunk, and a
/// plaintext that's an exact multiple of 64 KiB ends with a full <c>FINAL</c> chunk.
/// </summary>
public static class EncryptedBlob
{
    /// <summary>The plaintext chunk size.</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>What each chunk adds (libsodium's secretstream ABYTES).</summary>
    public const int ChunkOverhead = IncrementalXChaCha20Poly1305.TagSize;

    /// <summary>The prefix before the first chunk: magic, epoch and the secretstream header.</summary>
    public const int PrefixLength = 4 + 8 + IncrementalXChaCha20Poly1305.HeaderSize;

    private const int EncryptedChunkSize = ChunkSize + ChunkOverhead;

    private static ReadOnlySpan<byte> Magic => "BBE1"u8;

    /// <summary>A blob's key: <c>BLAKE3.derive_key("bitbook/v1/blob-key", EK || plaintext hash)</c> (SPEC §12.3).</summary>
    public static Key32 BlobKey(Key32 epochKey, HashValue plaintextHash)
    {
        Span<byte> material = stackalloc byte[2 * Key32.Length];
        epochKey.Span.CopyTo(material);
        plaintextHash.Bytes.Span.CopyTo(material[Key32.Length..]);
        try
        {
            return Hashing.DeriveKey(DomainTags.BlobKey, material);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    /// <summary>The ciphertext length for a plaintext of <paramref name="plaintextLength"/> bytes.</summary>
    public static long CiphertextLength(long plaintextLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        long chunks = Math.Max(1, (plaintextLength + ChunkSize - 1) / ChunkSize);
        return PrefixLength + plaintextLength + (chunks * ChunkOverhead);
    }

    /// <summary>Encrypts a small plaintext (a record, a batch, an index) in memory.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, Key32 key, long epoch)
    {
        using MemoryStream input = new(plaintext.ToArray(), writable: false);
        using MemoryStream output = new((int)CiphertextLength(plaintext.Length));
        Encrypt(input, output, key, epoch);
        return output.ToArray();
    }

    /// <summary>Encrypts <paramref name="plaintext"/> into <paramref name="ciphertext"/>, a chunk at a time.</summary>
    public static void Encrypt(Stream plaintext, Stream ciphertext, Key32 key, long epoch)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentOutOfRangeException.ThrowIfNegative(epoch);
        byte[] prefix = new byte[PrefixLength];
        Magic.CopyTo(prefix);
        BinaryPrimitives.WriteUInt64BigEndian(prefix.AsSpan(4, 8), (ulong)epoch);
        byte[] current = new byte[ChunkSize];
        byte[] next = new byte[ChunkSize];
        byte[] sealedChunk = new byte[EncryptedChunkSize];
        try
        {
            using IncrementalXChaCha20Poly1305 stream = new(prefix.AsSpan(12), key.Span, encryption: true);
            ciphertext.Write(prefix);

            // One chunk of look-ahead: a chunk is FINAL when nothing follows it.
            int currentLength = plaintext.ReadAtLeast(current, ChunkSize, throwOnEndOfStream: false);
            while (true)
            {
                int nextLength = currentLength == ChunkSize ? plaintext.ReadAtLeast(next, ChunkSize, throwOnEndOfStream: false) : 0;
                bool last = nextLength == 0;
                Span<byte> output = sealedChunk.AsSpan(0, currentLength + ChunkOverhead);
                stream.EncryptChunk(output, current.AsSpan(0, currentLength), last ? IncrementalXChaCha20Poly1305.ChunkFlag.Final : IncrementalXChaCha20Poly1305.ChunkFlag.Message);
                ciphertext.Write(output);
                if (last)
                {
                    return;
                }

                (current, next) = (next, current);
                currentLength = nextLength;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(current);
            CryptographicOperations.ZeroMemory(next);
        }
    }

    /// <summary>
    /// Decrypts a small blob in memory, and checks its plaintext hash when <paramref name="expected"/> is given (SPEC
    /// §12.3: a receiver MUST). False, with the reason, for anything but an intact blob under this key.
    /// </summary>
    public static bool TryDecrypt(ReadOnlySpan<byte> ciphertext, Key32 key, HashValue? expected, [NotNullWhen(true)] out byte[]? plaintext, out long epoch, [NotNullWhen(false)] out string? error)
    {
        plaintext = null;
        using MemoryStream input = new(ciphertext.ToArray(), writable: false);
        using MemoryStream output = new();
        if (!TryDecrypt(input, output, key, out epoch, out HashValue hash, out error))
        {
            return false;
        }

        if (expected is HashValue want && want != hash)
        {
            error = "the decrypted content doesn't have the expected hash";
            return false;
        }

        plaintext = output.ToArray();
        return true;
    }

    /// <summary>
    /// Decrypts <paramref name="ciphertext"/> into <paramref name="plaintext"/>, a chunk at a time, and gives the
    /// plaintext's BLAKE3 hash for the caller to check. False, with the reason, for a wrong prefix, a changed or reordered
    /// chunk, a missing <c>FINAL</c>, or anything after it; what was written to <paramref name="plaintext"/> must then be
    /// discarded.
    /// </summary>
    public static bool TryDecrypt(Stream ciphertext, Stream plaintext, Key32 key, out long epoch, out HashValue hash, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(plaintext);
        epoch = 0;
        hash = default;
        byte[] prefix = new byte[PrefixLength];
        if (ciphertext.ReadAtLeast(prefix, PrefixLength, throwOnEndOfStream: false) != PrefixLength || !prefix.AsSpan(0, 4).SequenceEqual(Magic))
        {
            error = "not an encrypted blob (BBE1)";
            return false;
        }

        ulong rawEpoch = BinaryPrimitives.ReadUInt64BigEndian(prefix.AsSpan(4, 8));
        if (rawEpoch > long.MaxValue)
        {
            error = "the epoch is out of range";
            return false;
        }

        epoch = (long)rawEpoch;
        byte[] current = new byte[EncryptedChunkSize];
        byte[] next = new byte[EncryptedChunkSize];
        byte[] opened = new byte[ChunkSize];
        using Blake3.Hasher hasher = Blake3.Hasher.New();
        try
        {
            using IncrementalXChaCha20Poly1305 stream = new(prefix.AsSpan(12), key.Span, encryption: false);
            int currentLength = ciphertext.ReadAtLeast(current, EncryptedChunkSize, throwOnEndOfStream: false);
            while (true)
            {
                if (currentLength < ChunkOverhead)
                {
                    error = "the blob is cut short";
                    return false;
                }

                // Always look one chunk ahead, even after a short one, so nothing appended after the final chunk passes.
                int nextLength = ciphertext.ReadAtLeast(next, EncryptedChunkSize, throwOnEndOfStream: false);
                Span<byte> output = opened.AsSpan(0, currentLength - ChunkOverhead);
                IncrementalXChaCha20Poly1305.ChunkFlag flag;
                try
                {
                    flag = stream.DecryptChunk(output, current.AsSpan(0, currentLength));
                }
                catch (CryptographicException)
                {
                    error = "a chunk doesn't decrypt under this key (changed, reordered or another key)";
                    return false;
                }

                bool final = flag == IncrementalXChaCha20Poly1305.ChunkFlag.Final;
                if (final != (nextLength == 0) || flag is not (IncrementalXChaCha20Poly1305.ChunkFlag.Final or IncrementalXChaCha20Poly1305.ChunkFlag.Message))
                {
                    error = final ? "data follows the final chunk" : "the blob ends without its final chunk";
                    return false;
                }

                hasher.Update(output);
                plaintext.Write(output);
                if (final)
                {
                    hash = new HashValue(new Key32(hasher.Finalize().AsSpan()));
                    error = null;
                    return true;
                }

                (current, next) = (next, current);
                currentLength = nextLength;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(opened);
        }
    }
}
