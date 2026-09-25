// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Core.Crypto;

/// <summary>BLAKE3 hashing and key derivation (SPEC §2.1), through the vetted Blake3 package.</summary>
public static class Hashing
{
    /// <summary>The BLAKE3 hash of <paramref name="data"/>.</summary>
    public static HashValue Blake3(ReadOnlySpan<byte> data)
    {
        Span<byte> output = stackalloc byte[Key32.Length];
        global::Blake3.Hasher.Hash(data, output);
        return new HashValue(new Key32(output));
    }

    /// <summary>
    /// The BLAKE3 hash of a file, streamed in 1 MiB chunks so a multi-gigabyte video never has to fit in memory.
    /// </summary>
    public static async Task<HashValue> Blake3FileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] buffer = new byte[1024 * 1024];
        using global::Blake3.Hasher hasher = global::Blake3.Hasher.New();
        await using FileStream stream = new(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.Asynchronous | FileOptions.SequentialScan });
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.Update(buffer.AsSpan(0, read));
        }

        byte[] output = new byte[Key32.Length];
        hasher.Finalize(output);
        return new HashValue(new Key32(output));
    }

    /// <summary>
    /// BLAKE3 <c>derive_key</c> with a registered context (SPEC §2.3): 32 bytes of output.
    /// </summary>
    /// <exception cref="ArgumentException">The context isn't registered in <see cref="DomainTags"/>.</exception>
    public static Key32 DeriveKey(string context, ReadOnlySpan<byte> keyMaterial)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!DomainTags.DeriveContexts.Contains(context))
        {
            throw new ArgumentException($"'{context}' isn't a registered derive_key context (SPEC §2.3).", nameof(context));
        }

        using global::Blake3.Hasher hasher = global::Blake3.Hasher.NewDeriveKey(context);
        hasher.Update(keyMaterial);
        Span<byte> output = stackalloc byte[Key32.Length];
        hasher.Finalize(output);
        return new Key32(output);
    }
}
