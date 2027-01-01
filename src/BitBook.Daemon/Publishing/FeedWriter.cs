// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Globalization;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Daemon.Media;

namespace BitBook.Daemon.Publishing;

/// <summary>A file a batch adds or replaces, from bytes in memory (records, state documents, events).</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Kind">The op kind; it must match the path (SPEC §4.1).</param>
/// <param name="Content">The file's bytes.</param>
/// <param name="Origin">For a record copied from a friend's outbox (SPEC §6.4): the outbox chain and batch that carried it.</param>
public sealed record FileWrite(string Path, string Kind, ReadOnlyMemory<byte> Content, Origin? Origin = null);

/// <summary>
/// A new content file already copied and hashed into <c>.local/tmp/</c> (<see cref="FeedWriter.NewTemporaryPath"/>):
/// media too large to hold in memory. The writer moves it into place.
/// </summary>
/// <param name="Path">The feed path.</param>
/// <param name="Kind">The op kind (<c>media</c>, <c>thumb</c>).</param>
/// <param name="Source">The temporary file.</param>
/// <param name="Hashes">Its hashes, from <see cref="BlobHasher"/>.</param>
public sealed record StagedFile(string Path, string Kind, string Source, BlobHashes Hashes);

/// <summary>A friend's chain as received: its new batches (oldest first, verified) and its head.</summary>
/// <param name="Batches">The new batches.</param>
/// <param name="Head">The head.</param>
/// <param name="Manifests">The manifests of the snapshot batches among them, verified against their batches (SPEC §8.1).</param>
public sealed record ReceivedChain(IReadOnlyList<Batch> Batches, Head Head, IReadOnlyList<SnapshotManifest>? Manifests = null);

/// <summary>A file a published batch added.</summary>
/// <param name="Path">The feed path.</param>
/// <param name="FullPath">Where it is on disk.</param>
/// <param name="Hash">The blob hash the batch carries (a hash sequence's for large files).</param>
/// <param name="IsSequence">Whether it's a hash sequence (over 256 MiB).</param>
public sealed record PublishedFile(string Path, string FullPath, HashValue Hash, bool IsSequence);

/// <summary>A batch that was just appended to one of this device's chains.</summary>
/// <param name="Owner">The feed owner (this identity).</param>
/// <param name="Feed">The feed.</param>
/// <param name="Batch">The batch.</param>
/// <param name="Head">The chain's new head.</param>
/// <param name="BatchPath">The batch file (a raw blob itself, SPEC §8.1).</param>
/// <param name="Files">The files it added.</param>
public sealed record PublishedBatch(IdentityKey Owner, FeedName Feed, Batch Batch, Head Head, string BatchPath, IReadOnlyList<PublishedFile> Files)
{
    /// <summary>
    /// Whether another own device wrote it and this device stored it (SPEC §3.5): seeded, granted and indexed alike, but
    /// not this device's publication.
    /// </summary>
    public bool FromOtherDevice { get; init; }

    /// <summary>For a snapshot batch, its manifest file (a raw blob too, SPEC §8.1), seeded with the batch.</summary>
    public string? ManifestPath { get; init; }

    /// <summary>
    /// The blobs of the files this batch removed that no own feed uses any more (TODO 5.19): the blob store lets them go,
    /// above all the copied parts of large files (SPEC §6.8), which would otherwise stay after the post is deleted.
    /// </summary>
    public IReadOnlyList<HashValue> Released { get; init; } = [];
}

/// <summary>What pruning a chain removed (SPEC §13 author retention).</summary>
/// <param name="Batches">The batch files removed.</param>
/// <param name="Hashes">Their hashes, and those of the snapshot manifests removed with them, to drop from the blob store.</param>
public sealed record PrunedChain(int Batches, IReadOnlyList<HashValue> Hashes);

/// <summary>
/// Appends batches to this device's chains (SPEC §8.1, §8.2): the folder's single writer (AGENTS.md → Parallelism).
/// One batch at a time: the files first, then the batch, then the head, each written to a temporary file and moved
/// into place, so a crash leaves at worst files that no batch carries yet (which the loader ignores) or a head one
/// batch behind (the next batch follows the highest batch on disk). Observers (observer pattern) hear of every batch
/// after the lock is released: the publisher adds its blobs and announces the head.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
/// <param name="clock">The clock for batch and head times.</param>
public sealed class FeedWriter(string folder, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _observersLock = new();
    private readonly List<Func<PublishedBatch, CancellationToken, Task>> _observers = [];
    private long _version;

    /// <summary>
    /// Counts writes: odd while one is in progress, and different after every write. A reader that sees the same even
    /// value before and after looking at the folder saw no write in between (the file watcher relies on this).
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
    }

    /// <summary>
    /// A batch is published and every observer has dealt with it: its blobs are in the store, its readers have their grants,
    /// its feed's topic is joined. Whoever is told about it now can have it.
    /// </summary>
    public event EventHandler<PublishedBatch>? Settled;

    /// <summary>Calls <paramref name="observer"/> after every published batch. It must not throw.</summary>
    public void Subscribe(Func<PublishedBatch, CancellationToken, Task> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_observersLock)
        {
            _observers.Add(observer);
        }
    }

    /// <summary>A new temporary file name in <c>.local/tmp/</c>, on the folder's file system.</summary>
    public string NewTemporaryPath()
    {
        string directory = Path.Combine(folder, ".local", "tmp");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
    }

    /// <summary>
    /// Writes <paramref name="files"/> (and moves <paramref name="staged"/> files) into an own feed and appends one
    /// batch carrying them to the chain of <paramref name="signer"/>. Content paths must be new; state documents and
    /// <c>profile.md</c> are replaced. Each of <paramref name="removals"/> (content paths) gets a <c>remove</c> op, and
    /// its file, if still there, is moved to <c>.local/trash/</c>, never deleted.
    /// </summary>
    /// <exception cref="InvalidOperationException">A content path already exists, or this device's chain is damaged.</exception>
    public async Task<PublishedBatch> PublishAsync(
        IdentityKey owner, FeedName feed, Ed25519KeyPair signer, IReadOnlyList<FileWrite> files, CancellationToken cancellationToken,
        IReadOnlyList<StagedFile>? staged = null, IReadOnlyList<string>? removals = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(files);
        PublishedBatch published;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            IReadOnlyList<HashValue> released = Released(new FolderLayout(folder, owner), feed, removals ?? []);
            published = Publish(owner, feed, signer, files, staged ?? [], removals ?? []) with { Released = released };
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }

        await NotifyAsync(published, cancellationToken).ConfigureAwait(false);
        return published;
    }

    /// <summary>
    /// Appends a snapshot batch (SPEC §8.1) to the chain of <paramref name="signer"/> in an own feed: the manifest goes to
    /// <c>snapshots/&lt;seq&gt;.json</c>, then the batch (no ops, the manifest's reference), then the head with
    /// <c>last_snapshot</c> set. The batch is checked as a reader would check it first (<see cref="BatchRules.Check"/>).
    /// Writes nothing and returns <see langword="null"/> when the chain's tip is no longer <paramref name="expectedTip"/>:
    /// the manifest was made before a batch published meanwhile, and would leave it out.
    /// </summary>
    /// <exception cref="InvalidOperationException">A reader would refuse the snapshot, or this device's chain is damaged.</exception>
    public async Task<PublishedBatch?> PublishSnapshotAsync(
        IdentityKey owner, FeedName feed, Ed25519KeyPair signer, SnapshotManifest manifest, DeviceList devices, long expectedTip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(devices);
        PublishedBatch published;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            FolderLayout layout = new(folder, owner);
            SigningKey signing = new(signer.PublicKey);
            string chain = layout.ManifestDirectory(owner, feed, signing);
            (long seq, HashValue? prev) = ReadTip(Path.Combine(chain, "batches"), signing);
            if (seq != expectedTip)
            {
                return null;
            }

            DateTimeOffset now = clock.GetUtcNow();
            Batch batch = Batch.Create(feed.FeedId(owner), owner, signer, seq + 1, prev, now, manifest.Reference, []);
            string? refused = BatchRules.Check(batch, feed, devices, manifest);
            if (refused is not null)
            {
                throw new InvalidOperationException($"A reader would refuse this snapshot: {refused}.");
            }

            string name = $"{batch.Seq.ToString(CultureInfo.InvariantCulture)}.json";
            string manifestPath = Path.Combine(chain, "snapshots", name);
            string batchPath = Path.Combine(chain, "batches", name);
            WriteAtomically(manifestPath, manifest.StoredBytes, replace: true);
            WriteAtomically(batchPath, batch.StoredBytes.Span, replace: false);
            KeepOriginal(batch.StoredBytes.Span);
            Head head = Head.Create(batch, batch.Seq, AudienceHash(layout, owner, feed), now, signer);
            WriteAtomically(Path.Combine(chain, "head.json"), head.StoredBytes, replace: true);
            published = new PublishedBatch(owner, feed, batch, head, batchPath, []) { ManifestPath = manifestPath };
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }

        await NotifyAsync(published, cancellationToken).ConfigureAwait(false);
        return published;
    }

    /// <summary>
    /// Author retention (SPEC §13): removes the batches of this device's chain in an own feed below
    /// <paramref name="belowSeq"/>, with the manifests of the snapshot batches among them. <paramref name="belowSeq"/> must
    /// be a snapshot batch held with its manifest: it carries the feed's whole state, so a reader that's further behind
    /// starts from it (SPEC §8.4 step 2) and nothing is lost.
    /// </summary>
    /// <exception cref="InvalidOperationException">No snapshot batch of this chain is held at <paramref name="belowSeq"/>.</exception>
    public async Task<PrunedChain> PruneOwnChainAsync(IdentityKey owner, FeedName feed, SigningKey signer, long belowSeq, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        FolderLayout layout = new(folder, owner);
        string chain = layout.ManifestDirectory(owner, feed, signer);
        string batches = Path.Combine(chain, "batches");
        string snapshots = Path.Combine(chain, "snapshots");
        List<HashValue> hashes = [];
        int removed = 0;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            string keep = $"{belowSeq.ToString(CultureInfo.InvariantCulture)}.json";
            string keptBatch = Path.Combine(batches, keep);
            if (!File.Exists(keptBatch) || !File.Exists(Path.Combine(snapshots, keep))
                || !Batch.TryParse(File.ReadAllBytes(keptBatch), out Batch? snapshot, out _) || snapshot.Signer != signer || snapshot.Snapshot is null)
            {
                throw new InvalidOperationException($"No snapshot batch {belowSeq} of this chain is held: nothing older may go.");
            }

            foreach (string file in Directory.EnumerateFiles(batches, "*.json"))
            {
                if (!long.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out long seq) || seq >= belowSeq)
                {
                    continue;
                }

                hashes.Add(Hashing.Blake3(File.ReadAllBytes(file)));
                PatientFile.Delete(file);
                removed++;
                string manifest = Path.Combine(snapshots, Path.GetFileName(file));
                if (File.Exists(manifest))
                {
                    hashes.Add(Hashing.Blake3(File.ReadAllBytes(manifest)));
                    PatientFile.Delete(manifest);
                }
            }
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }

        return new PrunedChain(removed, hashes);
    }

    /// <summary>
    /// Deletes files of a friend's feed for good: retention and the disk cap (SPEC §13). The caller records them as local
    /// purges first, so they're never fetched again and the watcher doesn't take them for hand removals.
    /// </summary>
    /// <exception cref="ArgumentException">An own feed: retention never touches what the user wrote.</exception>
    public async Task PruneReceivedAsync(IdentityKey self, IdentityKey owner, FeedName feed, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(paths);
        if (owner == self)
        {
            throw new ArgumentException("Retention prunes friends' feeds only.", nameof(owner));
        }

        FolderLayout layout = new(folder, self);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            foreach (string path in paths)
            {
                PatientFile.Delete(layout.FileInFeed(owner, feed, path));
            }
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }
    }

    /// <summary>
    /// Puts back the file a batch carries at <paramref name="path"/> (hand-edited or deleted), from the copy kept in
    /// <c>.local/originals/</c>. Returns whether a copy was there.
    /// </summary>
    public async Task<bool> RestoreAsync(IdentityKey owner, FeedName feed, string path, HashValue hash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        byte[]? original = TryReadOriginal(hash);
        if (original is null)
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            WriteAtomically(new FolderLayout(folder, owner).FileInFeed(owner, feed, path), original, replace: true);
            return true;
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }
    }

    /// <summary>
    /// Stores verified data of a received feed (SPEC §8.4 step 5: only after verification): small files from memory,
    /// reassembled hash sequences moved in from staging, then each chain's new batches and head. The owner's removals
    /// delete those files here: the author asked for it (SPEC §13). Raw media the sidecar placed itself is already there.
    /// <para>
    /// An own feed receives another own device's chains (SPEC §3.5, §7.5): never this device's own chain
    /// (<paramref name="thisDevice"/>), removals go to <c>.local/trash/</c> as for own removals, small files are kept as
    /// originals, and observers hear of every stored batch (<see cref="PublishedBatch.FromOtherDevice"/>), so seeding,
    /// grants, topics, the index and the watcher follow as for this device's own batches.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">An own feed without <paramref name="thisDevice"/>, or a chain of this device.</exception>
    public async Task StoreReceivedAsync(
        IdentityKey self, IdentityKey owner, FeedName feed, IReadOnlyList<FileWrite> files, IReadOnlyList<StagedFile> staged, IReadOnlyList<ReceivedChain> chains, IReadOnlyList<string> removals,
        CancellationToken cancellationToken, SigningKey? thisDevice = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentNullException.ThrowIfNull(chains);
        ArgumentNullException.ThrowIfNull(removals);
        bool own = owner == self;
        if (own && (thisDevice is not SigningKey mine || chains.Any(c => c.Head.Signer == mine)))
        {
            throw new ArgumentException("An own feed receives only other own devices' chains, never this device's.", nameof(chains));
        }

        FolderLayout layout = new(folder, self);
        List<PublishedBatch> stored = [];
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        try
        {
            DateTimeOffset now = clock.GetUtcNow();
            IReadOnlyList<HashValue> released = own ? Released(layout, feed, removals) : [];
            foreach (FileWrite file in files)
            {
                WriteAtomically(layout.FileInFeed(owner, feed, file.Path), file.Content.Span, replace: true);
                if (own && file.Kind != "cipher")
                {
                    KeepOriginal(file.Content.Span);
                }
                else if (!own && IsAnyFile(file.Kind))
                {
                    DownloadMark.Set(layout.FileInFeed(owner, feed, file.Path));
                }
            }

            foreach (StagedFile file in staged)
            {
                string path = layout.FileInFeed(owner, feed, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                PatientFile.Move(file.Source, path, overwrite: true);
                if (!own && IsAnyFile(file.Kind))
                {
                    DownloadMark.Set(path);
                }
            }

            List<(Key32 Feed, SigningKey Signer, long Seq)> receipts = [];
            foreach (ReceivedChain chain in chains)
            {
                string directory = layout.ManifestDirectory(owner, feed, chain.Head.Signer);
                foreach (Batch batch in chain.Batches)
                {
                    string name = $"{batch.Seq.ToString(CultureInfo.InvariantCulture)}.json";
                    string path = Path.Combine(directory, "batches", name);
                    string? manifestPath = null;
                    if (batch.Snapshot is SnapshotRef snapshot)
                    {
                        // The manifest first: a snapshot batch on disk without it couldn't be loaded.
                        SnapshotManifest manifest = chain.Manifests?.FirstOrDefault(m => m.Reference == snapshot)
                            ?? throw new ArgumentException($"Snapshot batch {batch.Seq} comes without its manifest.", nameof(chains));
                        manifestPath = Path.Combine(directory, "snapshots", name);
                        WriteAtomically(manifestPath, manifest.StoredBytes, replace: true);
                    }

                    if (!File.Exists(path))
                    {
                        WriteAtomically(path, batch.StoredBytes.Span, replace: false);
                        receipts.Add((batch.Feed, batch.Signer, batch.Seq));
                    }

                    if (own)
                    {
                        KeepOriginal(batch.StoredBytes.Span);
                        stored.Add(new PublishedBatch(owner, feed, batch, chain.Head, path, [.. batch.Ops.OfType<AddOp>()
                            .Select(op => (Op: op, Full: layout.FileInFeed(owner, feed, op.Path)))
                            .Where(f => IsVersionOnDisk(f.Full, f.Op))
                            .Select(f => new PublishedFile(f.Op.Path, f.Full, f.Op.Hash, f.Op.PartSize is not null))])
                        { FromOtherDevice = true, ManifestPath = manifestPath });
                    }
                }

                WriteAtomically(Path.Combine(directory, "head.json"), chain.Head.StoredBytes, replace: true);
            }

            if (stored.Count > 0)
            {
                stored[^1] = stored[^1] with { Released = released };
            }

            // Own devices' batches: when this device got them, for revocation (SPEC §3.2).
            if (own)
            {
                ReceiptLog.Append(folder, receipts, now);
            }

            foreach (string removal in removals)
            {
                string path = layout.FileInFeed(owner, feed, removal);
                if (own)
                {
                    Trash(path, feed, removal, now);
                }
                else
                {
                    PatientFile.Delete(path);
                }
            }
        }
        finally
        {
            Interlocked.Increment(ref _version);
            _gate.Release();
        }

        Func<PublishedBatch, CancellationToken, Task>[] observers;
        lock (_observersLock)
        {
            observers = [.. _observers];
        }

        foreach (PublishedBatch batch in stored)
        {
            foreach (Func<PublishedBatch, CancellationToken, Task> observer in observers)
            {
                await observer(batch, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Tells the observers of files of an own feed that came after the batches naming them: a large one, or a later
    /// portion of many small ones. They hear it as the newest batch of another own device, announced again with these files.
    /// </summary>
    public async Task ArrivedAsync(IdentityKey owner, FeedName feed, SigningKey? thisDevice, IReadOnlyList<PublishedFile> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(files);
        string manifests = Path.Combine(new FolderLayout(folder, owner).FeedDirectory(owner, feed), ".manifest");
        if (files.Count == 0 || !Directory.Exists(manifests))
        {
            return;
        }

        foreach (string chain in Directory.EnumerateDirectories(manifests).OrderBy(d => Path.GetFileName(d) == thisDevice?.ToString()).ThenBy(d => d, StringComparer.Ordinal))
        {
            string headPath = Path.Combine(chain, "head.json");
            if (!File.Exists(headPath) || !Head.TryParse(await File.ReadAllBytesAsync(headPath, cancellationToken).ConfigureAwait(false), out Head? head, out _))
            {
                continue;
            }

            string batchPath = Path.Combine(chain, "batches", $"{head.Seq.ToString(CultureInfo.InvariantCulture)}.json");
            if (File.Exists(batchPath) && Batch.TryParse(await File.ReadAllBytesAsync(batchPath, cancellationToken).ConfigureAwait(false), out Batch? batch, out _))
            {
                await NotifyAsync(new PublishedBatch(owner, feed, batch, head, batchPath, files) { FromOtherDevice = true }, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// Keeps a copy of a small published file in <c>.local/originals/&lt;hash&gt;</c> (content-addressed, a cache), so a
    /// hand-edited signed file can be put back as it was (SPEC §2.5 rule 5). Idempotent.
    /// </summary>
    public void KeepOriginal(ReadOnlySpan<byte> content)
    {
        string path = OriginalPath(Hashing.Blake3(content));
        if (File.Exists(path))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = NewTemporaryPath();
        File.WriteAllBytes(temporary, content.ToArray());
        PatientFile.Move(temporary, path, overwrite: true);
    }

    /// <summary>The kept copy of a file with this hash, if any (and if it still hashes right).</summary>
    public byte[]? TryReadOriginal(HashValue hash)
    {
        string path = OriginalPath(hash);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes = File.ReadAllBytes(path);
        return Hashing.Blake3(bytes) == hash ? bytes : null;
    }

    private string OriginalPath(HashValue hash)
    {
        return Path.Combine(folder, ".local", "originals", hash.ToHex());
    }

    private PublishedBatch Publish(IdentityKey owner, FeedName feed, Ed25519KeyPair signer, IReadOnlyList<FileWrite> files, IReadOnlyList<StagedFile> staged, IReadOnlyList<string> removals)
    {
        FolderLayout layout = new(folder, owner);
        SigningKey signing = new(signer.PublicKey);
        string chain = layout.ManifestDirectory(owner, feed, signing);
        string batches = Path.Combine(chain, "batches");
        (long seq, HashValue? prev) = ReadTip(batches, signing);
        long? lastSnapshot = ReadLastSnapshot(Path.Combine(chain, "head.json"));

        List<BatchOp> ops = [];
        List<PublishedFile> added = [];
        List<string> created = [];
        List<(string Path, string Source)> moved = [];
        try
        {
            foreach (FileWrite file in files)
            {
                string path = layout.FileInFeed(owner, feed, file.Path);
                bool replaceable = file.Kind is "state" or "profile";
                RefuseExistingContent(path, file.Path, replaceable);
                WriteAtomically(path, file.Content.Span, replaceable);
                if (file.Kind != "cipher")
                {
                    // Nobody edits a ciphertext by hand, and a mirror's indexes are its largest small files.
                    KeepOriginal(file.Content.Span);
                }

                if (!replaceable)
                {
                    created.Add(path);
                }

                HashValue hash = Hashing.Blake3(file.Content.Span);
                ops.Add(new AddOp(file.Path, hash, file.Content.Length, file.Kind, Origin: file.Origin));
                added.Add(new PublishedFile(file.Path, path, hash, false));
            }

            foreach (StagedFile file in staged)
            {
                string path = layout.FileInFeed(owner, feed, file.Path);
                RefuseExistingContent(path, file.Path, replaceable: false);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                PatientFile.Move(file.Source, path, overwrite: false);
                moved.Add((path, file.Source));
                ops.Add(new AddOp(file.Path, file.Hashes.Hash, file.Hashes.Size, file.Kind, file.Hashes.PartSize));
                added.Add(new PublishedFile(file.Path, path, file.Hashes.Hash, file.Hashes.IsSequence));
            }

            foreach (string removal in removals)
            {
                ops.Add(new RemoveOp(removal));
            }

            DateTimeOffset now = clock.GetUtcNow();
            Batch batch = Batch.Create(feed.FeedId(owner), owner, signer, seq + 1, prev, now, null, ops);
            string batchPath = Path.Combine(batches, $"{batch.Seq.ToString(CultureInfo.InvariantCulture)}.json");
            WriteAtomically(batchPath, batch.StoredBytes.Span, replace: false);
            KeepOriginal(batch.StoredBytes.Span);
            created.Clear(); // from here on, a batch carries them
            moved.Clear();

            Head head = Head.Create(batch, lastSnapshot, AudienceHash(layout, owner, feed), now, signer);
            WriteAtomically(Path.Combine(chain, "head.json"), head.StoredBytes, replace: true);
            foreach (string removal in removals)
            {
                Trash(layout.FileInFeed(owner, feed, removal), feed, removal, now);
            }

            return new PublishedBatch(owner, feed, batch, head, batchPath, added);
        }
        finally
        {
            // A batch that failed before it was written leaves no orphan content behind: files this call wrote are
            // deleted, and files it moved in go back where they came from.
            foreach (string path in created)
            {
                PatientFile.Delete(path);
            }

            foreach ((string path, string source) in moved)
            {
                PatientFile.Move(path, source, overwrite: false);
            }
        }
    }

    /// <summary>
    /// The blob hashes of the files <paramref name="removals"/> take out of <paramref name="feed"/> that no own feed still
    /// uses afterwards, from the chains' add ops (no file is hashed). A chain that doesn't read gives nothing to release:
    /// the batch is written all the same.
    /// </summary>
    private static List<HashValue> Released(FolderLayout layout, FeedName feed, IReadOnlyList<string> removals)
    {
        if (removals.Count == 0)
        {
            return [];
        }

        try
        {
            FeedMergeResult merged = FeedChains.MergeOwn(layout, feed);
            List<HashValue> leaving = [.. removals.Where(merged.Files.ContainsKey).Select(p => merged.Files[p].Version.Hash).Distinct()];
            if (leaving.Count == 0)
            {
                return [];
            }

            // A file with the same bytes elsewhere (another post, another audience) keeps its blob.
            HashSet<string> gone = [.. removals];
            HashSet<HashValue> kept = [.. merged.Files.Where(f => !gone.Contains(f.Key)).Select(f => f.Value.Version.Hash)];
            foreach (FeedName other in FolderFeeds.Own(layout).Where(f => f != feed))
            {
                kept.UnionWith(FeedChains.MergeOwn(layout, other).Files.Values.Select(f => f.Version.Hash));
            }

            return [.. leaving.Where(h => !kept.Contains(h))];
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException)
        {
            return [];
        }
    }

    /// <summary>The hash of the feed's current <c>audience.json</c>, which heads carry (SPEC §8.2).</summary>
    private static HashValue? AudienceHash(FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        string audience = layout.FileInFeed(owner, feed, "audience.json");
        return File.Exists(audience) ? Hashing.Blake3(File.ReadAllBytes(audience)) : null;
    }

    private async Task NotifyAsync(PublishedBatch published, CancellationToken cancellationToken)
    {
        Func<PublishedBatch, CancellationToken, Task>[] observers;
        lock (_observersLock)
        {
            observers = [.. _observers];
        }

        foreach (Func<PublishedBatch, CancellationToken, Task> observer in observers)
        {
            await observer(published, cancellationToken).ConfigureAwait(false);
        }

        Settled?.Invoke(this, published);
    }

    /// <summary>
    /// Moves a removed file to <c>.local/trash/&lt;time&gt;/&lt;feed&gt;/&lt;path&gt;</c>: removed from the feed, not lost. A mirror's
    /// file is deleted at once: it's a ciphertext of a file that's in the trash itself, or replaced (SPEC §12.4).
    /// </summary>
    private void Trash(string path, FeedName feed, string feedPath, DateTimeOffset now)
    {
        if (feed.Kind == FeedKind.Mirror)
        {
            PatientFile.Delete(path);
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        string target = Path.Combine(folder, ".local", "trash", now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), feed.Name, feedPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        PatientFile.Move(path, File.Exists(target) ? target + "." + Guid.NewGuid().ToString("N")[..8] : target);
    }

    /// <summary>
    /// Whether the file on disk is the version <paramref name="op"/> added: always for a content path (never replaced), and
    /// for a state document only if no later version replaced it (they're small, so they're hashed).
    /// </summary>
    private static bool IsVersionOnDisk(string path, AddOp op)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        return FeedPaths.IsContentKind(op.Kind) || Hashing.Blake3(File.ReadAllBytes(path)) == op.Hash;
    }

    private static void RefuseExistingContent(string path, string feedPath, bool replaceable)
    {
        if (!replaceable && File.Exists(path))
        {
            throw new InvalidOperationException($"'{feedPath}' already exists, and content files are never replaced.");
        }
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

    /// <summary>Whether a file of this kind may be anything its author attached, and not one of BitBook's own.</summary>
    private static bool IsAnyFile(string kind)
    {
        return kind is not ("post" or "comment" or "reaction" or "edit" or "delete" or "chat" or "profile" or "event" or "thumb" or "state" or "cipher");
    }

    /// <summary>
    /// Writes to a temporary file in <c>.local/tmp/</c> (the same file system, never inside a feed), flushes it to
    /// disk, and moves it into place.
    /// </summary>
    private void WriteAtomically(string path, ReadOnlySpan<byte> content, bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = NewTemporaryPath();
        try
        {
            using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            PatientFile.Move(temporary, path, replace);
        }
        finally
        {
            PatientFile.Delete(temporary);
        }
    }
}
