// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Daemon.Publishing;

/// <summary>A file a batch adds or replaces.</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Kind">The op kind; it must match the path (SPEC §4.1).</param>
/// <param name="Content">The file's bytes.</param>
public sealed record FileWrite(string Path, string Kind, ReadOnlyMemory<byte> Content);

/// <summary>
/// Appends batches to this device's chains (SPEC §8.1, §8.2): the folder's single writer (AGENTS.md → Parallelism).
/// One batch at a time: the files first, then the batch, then the head, each written to a temporary file and moved
/// into place, so a crash leaves at worst files that no batch carries yet (which the loader ignores) or a head one
/// batch behind (the next batch follows the highest batch on disk).
/// </summary>
/// <param name="folder">The BitBook folder.</param>
/// <param name="clock">The clock for batch and head times.</param>
public sealed class FeedWriter(string folder, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
    }

    /// <summary>
    /// Writes <paramref name="files"/> into an own feed and appends one batch carrying them to the chain of
    /// <paramref name="signer"/>. Content paths must be new; state documents and <c>profile.md</c> are replaced.
    /// </summary>
    /// <exception cref="InvalidOperationException">A content path already exists, or this device's chain is damaged.</exception>
    public async Task<Batch> PublishAsync(IdentityKey owner, FeedName feed, Ed25519KeyPair signer, IReadOnlyList<FileWrite> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(files);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Publish(owner, feed, signer, files);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Batch Publish(IdentityKey owner, FeedName feed, Ed25519KeyPair signer, IReadOnlyList<FileWrite> files)
    {
        FolderLayout layout = new(folder, owner);
        SigningKey signing = new(signer.PublicKey);
        string chain = layout.ManifestDirectory(owner, feed, signing);
        string batches = Path.Combine(chain, "batches");
        (long seq, HashValue? prev) = ReadTip(batches, signing);
        long? lastSnapshot = ReadLastSnapshot(Path.Combine(chain, "head.json"));

        List<BatchOp> ops = [];
        foreach (FileWrite file in files)
        {
            string path = layout.FileInFeed(owner, feed, file.Path);
            bool replaceable = file.Kind is "state" or "profile";
            if (!replaceable && File.Exists(path))
            {
                throw new InvalidOperationException($"'{file.Path}' already exists, and content files are never replaced.");
            }

            WriteAtomically(path, file.Content.Span, replaceable);
            ops.Add(new AddOp(file.Path, Hashing.Blake3(file.Content.Span), file.Content.Length, file.Kind));
        }

        DateTimeOffset now = clock.GetUtcNow();
        Batch batch = Batch.Create(feed.FeedId(owner), owner, signer, seq + 1, prev, now, null, ops);
        WriteAtomically(Path.Combine(batches, $"{batch.Seq.ToString(CultureInfo.InvariantCulture)}.json"), batch.StoredBytes.Span, replace: false);

        string audience = layout.FileInFeed(owner, feed, "audience.json");
        HashValue? audienceHash = File.Exists(audience) ? Hashing.Blake3(File.ReadAllBytes(audience)) : null;
        Head head = Head.Create(batch, lastSnapshot, audienceHash, now, signer);
        WriteAtomically(Path.Combine(chain, "head.json"), head.StoredBytes, replace: true);
        return batch;
    }

    /// <summary>The highest batch of this chain on disk: its <c>seq</c> and hash, or 0 and no hash for a new chain.</summary>
    private static (long Seq, HashValue? Hash) ReadTip(string batches, SigningKey signing)
    {
        if (!Directory.Exists(batches))
        {
            return (0, null);
        }

        long highest = 0;
        foreach (string file in Directory.EnumerateFiles(batches, "*.json"))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out long seq) && seq > highest)
            {
                highest = seq;
            }
        }

        if (highest == 0)
        {
            return (0, null);
        }

        byte[] bytes = File.ReadAllBytes(Path.Combine(batches, $"{highest.ToString(CultureInfo.InvariantCulture)}.json"));
        if (!Batch.TryParse(bytes, out Batch? tip, out string? error) || tip.Signer != signing || tip.Seq != highest)
        {
            // Never build on a chain this device can't read back: a fork of its own chain would follow.
            throw new InvalidOperationException($"This device's chain is damaged at batch {highest}: {error ?? "it belongs to another chain"}.");
        }

        return (tip.Seq, tip.Hash);
    }

    private static long? ReadLastSnapshot(string headPath)
    {
        return File.Exists(headPath) && Head.TryParse(File.ReadAllBytes(headPath), out Head? head, out _) ? head.LastSnapshot : null;
    }

    /// <summary>
    /// Writes to a temporary file in <c>.local/tmp/</c> (the same file system, never inside a feed), flushes it to
    /// disk, and moves it into place.
    /// </summary>
    private void WriteAtomically(string path, ReadOnlySpan<byte> content, bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryDirectory = Path.Combine(folder, ".local", "tmp");
        Directory.CreateDirectory(temporaryDirectory);
        string temporary = Path.Combine(temporaryDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
