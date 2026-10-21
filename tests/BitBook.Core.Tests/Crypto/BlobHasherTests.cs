// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;

namespace BitBook.Core.Tests.Crypto;

/// <summary>Blob hashes of SPEC §6.8: raw files and hash sequences, against <c>derive.json</c> → <c>hash_sequence</c>.</summary>
public sealed class BlobHasherTests : IDisposable
{
    private static readonly JsonElement Sequence = TestVectors.Json("derive.json").GetProperty("hash_sequence");
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "blobhash", Guid.NewGuid().ToString("N")[..8]);

    public BlobHasherTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(1024 * 1024)]
    [InlineData(999_983)]
    [InlineData(33_554_433)]
    public void AHashSequenceMatchesTheVectorWhateverTheChunks(int chunk)
    {
        byte[] content = VectorContent();
        using BlobHasher hasher = new(sequence: true);
        for (int offset = 0; offset < content.Length; offset += chunk)
        {
            hasher.Update(content.AsSpan(offset, Math.Min(chunk, content.Length - offset)));
        }

        BlobHashes hashes = hasher.Finish();
        Assert.Equal(Sequence.Str("hash"), hashes.Hash.ToString());
        Assert.Equal(Sequence.Str("file_hash"), hashes.FileHash.ToString());
        Assert.Equal((content.LongLength, (long?)Limits.PartSizeBytes, true), (hashes.Size, hashes.PartSize, hashes.IsSequence));
    }

    [Fact]
    public async Task SmallFilesAreRawAndCopiesHashWhatTheyWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = Path.Combine(_folder, "photo.jpg");
        await File.WriteAllBytesAsync(source, [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251))], ct);
        BlobHashes hashes = await BlobHasher.HashFileAsync(source, ct);
        Assert.False(hashes.IsSequence);
        Assert.Equal(hashes.FileHash, hashes.Hash);
        Assert.Equal(await Hashing.Blake3FileAsync(source, ct), hashes.FileHash);

        string copy = Path.Combine(_folder, "copy.jpg");
        Assert.Equal(hashes, await BlobHasher.CopyAsync(source, copy, ct));
        Assert.Equal(await File.ReadAllBytesAsync(source, ct), await File.ReadAllBytesAsync(copy, ct));
        await Assert.ThrowsAsync<IOException>(() => BlobHasher.CopyAsync(source, copy, ct)); // never overwrites
    }

    [Fact]
    public void TheThresholdIs256MebibytesAndAHasherIsUsedOnce()
    {
        using BlobHasher at = BlobHasher.ForSize(Limits.RawBlobMaxBytes);
        using BlobHasher above = BlobHasher.ForSize(Limits.RawBlobMaxBytes + 1);
        Assert.False(at.Finish().IsSequence);
        Assert.True(above.Finish().IsSequence);
        Assert.Throws<ObjectDisposedException>(() => at.Update([1]));
        Assert.Throws<ObjectDisposedException>(() => at.Finish());
    }

    private static byte[] VectorContent()
    {
        byte[] content = new byte[Sequence.GetProperty("size").GetInt64()];
        for (int i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(i % 251);
        }

        return content;
    }
}
