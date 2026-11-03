// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;

namespace BitBook.Core.Feeds;

/// <summary>Something in a feed's folder that couldn't be trusted, and why. The daemon quarantines or re-fetches it.</summary>
/// <param name="Path">The path inside the feed directory (<c>.manifest/…</c> for batches).</param>
/// <param name="Reason">Why.</param>
public sealed record LoadProblem(string Path, string Reason);

/// <summary>A feed rebuilt from its folder: everything in it was verified again.</summary>
/// <param name="Owner">The feed owner.</param>
/// <param name="Feed">The feed.</param>
/// <param name="Merge">The merged chains.</param>
/// <param name="Records">The valid records with edits and deletes applied.</param>
/// <param name="Files">Every file whose hash matches the merged feed.</param>
/// <param name="Profile">The current <c>profile.md</c> (main feeds only).</param>
/// <param name="AuthorDevices">The verified <c>authors/</c> device lists (main feeds only), for copied comments in other feeds.</param>
/// <param name="Missing">Merged files that aren't in the folder (not fetched yet, or pruned).</param>
/// <param name="Problems">Everything refused.</param>
public sealed record LoadedFeed(
    IdentityKey Owner, FeedName Feed, FeedMergeResult Merge, FeedRecords Records, IReadOnlyList<FeedFile> Files, ProfileRecord? Profile,
    IReadOnlyDictionary<IdentityKey, DeviceList> AuthorDevices, IReadOnlyList<string> Missing, IReadOnlyList<LoadProblem> Problems);

/// <summary>
/// Rebuilds a feed from its folder (analysis §7.11: a lost index, or reconciliation after a crash), verifying
/// everything again as if it had just arrived (SPEC §8.4, invariant 5): every batch and snapshot is parsed, chained and
/// checked against the owner's devices; every file's hash is checked against the merged feed; every record is
/// validated and its signature checked against a <c>full</c> device of its author. Nothing is trusted because it's
/// on disk, and nothing is written: problems are returned for the daemon to act on.
/// </summary>
public static class FeedLoader
{
    /// <summary>
    /// Reads the owner's <c>devices.json</c> from their main feed. It's signed by the identity key, so it only has to
    /// verify and belong to <paramref name="owner"/>.
    /// </summary>
    public static bool TryLoadDevices(FolderLayout layout, IdentityKey owner, [NotNullWhen(true)] out DeviceList? devices, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(layout);
        devices = null;
        string path = layout.FileInFeed(owner, FeedName.Main, "devices.json");
        if (!TryReadSmall(path, Limits.MessageBytes, out byte[]? bytes, out error))
        {
            return false;
        }

        if (!DeviceList.TryParse(bytes, out devices, out error))
        {
            return false;
        }

        if (devices.Identity != owner)
        {
            devices = null;
            error = "devices.json belongs to another identity";
            return false;
        }

        return true;
    }

    /// <summary>Loads and verifies one feed.</summary>
    /// <param name="layout">The folder.</param>
    /// <param name="owner">The feed owner.</param>
    /// <param name="feed">The feed.</param>
    /// <param name="ownerDevices">The owner's device list (from <see cref="TryLoadDevices"/>).</param>
    /// <param name="authorDevices">
    /// Device lists of other authors, for copied comments (SPEC §6.4): the <see cref="LoadedFeed.AuthorDevices"/> of the
    /// owner's main feed, merged by the caller with friends' own lists. Ignored for the main feed, which carries them.
    /// </param>
    /// <param name="cancellationToken">Cancels the load.</param>
    public static async Task<LoadedFeed> LoadAsync(
        FolderLayout layout, IdentityKey owner, FeedName feed, DeviceList ownerDevices, IReadOnlyDictionary<IdentityKey, DeviceList>? authorDevices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(ownerDevices);
        string directory = layout.FeedDirectory(owner, feed);
        ConcurrentBag<LoadProblem> problems = [];
        FeedMerge merge = new(owner, feed);
        LoadChains(directory, owner, feed, ownerDevices, merge, problems);

        // Pass 1 finds the state candidates, so the authors/ device lists can be read; pass 2 checks every origin,
        // including copied comments', against the right device list (SPEC §3.2, §6.4).
        FeedMergeResult first = merge.Build(o => o.Feed is null && ownerDevices.IsChainSeqValid(o.Signer, feed.FeedId(owner), o.Seq));
        Dictionary<IdentityKey, DeviceList> authors = feed.Kind == FeedKind.Main
            ? await LoadAuthorsAsync(layout, owner, first, problems, cancellationToken).ConfigureAwait(false)
            : new Dictionary<IdentityKey, DeviceList>(authorDevices ?? (feed.Kind == FeedKind.Audience ? HeldAuthors(layout, owner) : new Dictionary<IdentityKey, DeviceList>()));
        AddHeldOwnLists(layout, owner, authors);
        FeedMergeResult merged = merge.Build(o => IsOriginValid(o, owner, feed, ownerDevices, authors));

        // Every merged path is checked on disk, in parallel (hashing is the bulk of the work). A state path has several
        // versions but one file: the file must be one of them.
        List<IReadOnlyList<MergedFile>> wanted = [.. merged.Files.Values.Select(f => (IReadOnlyList<MergedFile>)[f]), .. merged.StateCandidates.Values];
        ConcurrentBag<(MergedFile File, FeedFile Verified)> verified = [];
        ConcurrentBag<string> missing = [];
        await Parallel.ForEachAsync(wanted, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, async (versions, ct) =>
        {
            (MergedFile? match, FeedFile? file) = await VerifyPathAsync(layout, owner, feed, versions, problems, ct).ConfigureAwait(false);
            if (match is not null && file is not null)
            {
                verified.Add((match, file));
            }
            else if (!File.Exists(layout.FileInFeed(owner, feed, versions[0].Path)))
            {
                missing.Add(versions[0].Path);
            }
        }).ConfigureAwait(false);

        // A file on disk that no valid chain carries is never trusted.
        HashSet<string> known = [.. wanted.Select(v => v[0].Path)];
        foreach (FolderFile stray in FeedFiles.Scan(directory).Where(f => !known.Contains(f.Path)))
        {
            problems.Add(new LoadProblem(stray.Path, "no valid chain carries this file"));
        }

        // Content records: parsed, validated in this feed, and signature-checked, in parallel (CPU-bound).
        List<(MergedFile File, FeedFile Verified)> content = [.. verified.Where(v => merged.Files.ContainsKey(v.File.Path) && IsRecordKind(v.File.Version.Kind))];
        ConcurrentBag<Record> records = [];
        Parallel.ForEach(content, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, item =>
        {
            Record? record = ReadRecord(layout, owner, feed, item.File, ownerDevices, authors, problems, merged);
            if (record is not null)
            {
                records.Add(record);
            }
        });

        ProfileRecord? profile = feed.Kind == FeedKind.Main ? ResolveProfile(layout, owner, feed, merged, verified, ownerDevices, problems) : null;
        FeedRecords view = FeedRecords.Build(records);
        foreach (Record duplicate in view.Duplicates)
        {
            problems.Add(new LoadProblem(RecordValidator.ExpectedPath(duplicate.Kind, duplicate.Id) ?? duplicate.Id.ToString(), "another record has the same author and ULID"));
        }

        return new LoadedFeed(
            owner, feed, merged, view, [.. verified.Select(v => v.Verified).OrderBy(f => f.Path, StringComparer.Ordinal)], profile,
            feed.Kind == FeedKind.Main ? authors : new Dictionary<IdentityKey, DeviceList>(),
            [.. missing.Order(StringComparer.Ordinal)], [.. problems.OrderBy(p => p.Path, StringComparer.Ordinal).ThenBy(p => p.Reason, StringComparer.Ordinal)]);
    }

    private static void LoadChains(string directory, IdentityKey owner, FeedName feed, DeviceList ownerDevices, FeedMerge merge, ConcurrentBag<LoadProblem> problems)
    {
        DirectoryInfo manifests = new(Path.Combine(directory, ".manifest"));
        if (!manifests.Exists)
        {
            return;
        }

        foreach (DirectoryInfo chainDirectory in manifests.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            string where = $".manifest/{chainDirectory.Name}";
            if (!SigningKey.TryParse(chainDirectory.Name, out SigningKey signer))
            {
                problems.Add(new LoadProblem(where, "not a signing key"));
                continue;
            }

            // Nothing above a refused batch counts, not even a snapshot: it may skip pruned history, never a refusal.
            List<(Batch Batch, SnapshotManifest? Manifest)> batches = [];
            long refusedAt = long.MaxValue;
            DirectoryInfo batchDirectory = new(Path.Combine(chainDirectory.FullName, "batches"));
            foreach (FileInfo file in batchDirectory.Exists ? batchDirectory.EnumerateFiles() : [])
            {
                string at = $"{where}/batches/{file.Name}";
                if (!TryReadBatch(file, chainDirectory, signer, out Batch? batch, out SnapshotManifest? manifest, out string? error))
                {
                    problems.Add(new LoadProblem(at, error));
                    continue;
                }

                string? denied = BatchRules.Check(batch, feed, ownerDevices, manifest);
                if (denied is not null)
                {
                    refusedAt = Math.Min(refusedAt, batch.Seq);
                    problems.Add(new LoadProblem(at, denied));
                    continue;
                }

                batches.Add((batch, manifest));
            }

            // Chain them, retrying gaps until nothing moves: a pruned chain starts at its snapshot and links backwards.
            ChainState chain = new(feed.FeedId(owner), owner, signer);
            List<(Batch Batch, SnapshotManifest? Manifest)> pending = [.. batches.OrderBy(b => b.Batch.Seq)];
            bool progress = true;
            while (pending.Count != 0 && progress)
            {
                progress = false;
                List<(Batch, SnapshotManifest?)> retry = [];
                foreach ((Batch batch, SnapshotManifest? manifest) in pending)
                {
                    if (batch.Seq > refusedAt)
                    {
                        problems.Add(new LoadProblem($"{where}/batches/{batch.Seq}.json", $"follows the refused batch {refusedAt}"));
                        continue;
                    }

                    ChainResult result = chain.Offer(batch);
                    switch (result.Outcome)
                    {
                        case ChainOutcome.Appended:
                            progress = true;
                            merge.Add(batch, manifest);
                            break;
                        case ChainOutcome.Gap:
                            retry.Add((batch, manifest));
                            break;
                        case ChainOutcome.Duplicate:
                            break;
                        default:
                            progress = true;
                            refusedAt = Math.Min(refusedAt, batch.Seq);
                            problems.Add(new LoadProblem($"{where}/batches/{batch.Seq}.json", result.Reason ?? result.Outcome.ToString()));
                            break;
                    }
                }

                pending = retry;
            }

            foreach ((Batch batch, SnapshotManifest? _) in pending)
            {
                problems.Add(new LoadProblem($"{where}/batches/{batch.Seq}.json", "doesn't link to the rest of the chain"));
            }

            CheckHead(chainDirectory, where, chain, problems);
        }
    }

    private static bool TryReadBatch(FileInfo file, DirectoryInfo chainDirectory, SigningKey signer, [NotNullWhen(true)] out Batch? batch, out SnapshotManifest? manifest, [NotNullWhen(false)] out string? error)
    {
        batch = null;
        manifest = null;
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        if (file.Extension != ".json" || !long.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out long seq) || seq < 1 || stem != seq.ToString(CultureInfo.InvariantCulture))
        {
            error = "not a batch file name (<seq>.json)";
            return false;
        }

        if (!TryReadSmall(file.FullName, Limits.BatchBytes, out byte[]? bytes, out error) || !Batch.TryParse(bytes, out batch, out error))
        {
            return false;
        }

        if (batch.Seq != seq || batch.Signer != signer)
        {
            batch = null;
            error = "the batch's seq or signer doesn't match where it's stored";
            return false;
        }

        if (batch.Snapshot is not null)
        {
            string manifestPath = Path.Combine(chainDirectory.FullName, "snapshots", $"{seq}.json");
            if (!TryReadSmall(manifestPath, Limits.SnapshotManifestBytes, out byte[]? manifestBytes, out error) || !SnapshotManifest.TryParse(manifestBytes, out manifest, out error))
            {
                batch = null;
                error = $"snapshot manifest: {error}";
                return false;
            }
        }

        return true;
    }

    private static void CheckHead(DirectoryInfo chainDirectory, string where, ChainState chain, ConcurrentBag<LoadProblem> problems)
    {
        string path = Path.Combine(chainDirectory.FullName, "head.json");
        if (!File.Exists(path))
        {
            return;
        }

        if (!TryReadSmall(path, Limits.MessageBytes, out byte[]? bytes, out string? error) || !Head.TryParse(bytes, out Head? head, out error))
        {
            problems.Add(new LoadProblem($"{where}/head.json", error));
            return;
        }

        HeadOutcome outcome = chain.Check(head, out string? reason);
        if (outcome is HeadOutcome.Fork or HeadOutcome.Invalid)
        {
            problems.Add(new LoadProblem($"{where}/head.json", reason ?? outcome.ToString()));
        }
        else if (outcome == HeadOutcome.Behind)
        {
            problems.Add(new LoadProblem($"{where}/head.json", $"the head is at {head.Seq}, past the verified chain (tip {chain.Tip}): fetch the missing batches"));
        }
    }

    private static async Task<Dictionary<IdentityKey, DeviceList>> LoadAuthorsAsync(FolderLayout layout, IdentityKey owner, FeedMergeResult merge, ConcurrentBag<LoadProblem> problems, CancellationToken cancellationToken)
    {
        Dictionary<IdentityKey, DeviceList> authors = [];
        foreach ((string path, IReadOnlyList<MergedFile> versions) in merge.StateCandidates.Where(c => c.Key.StartsWith("authors/", StringComparison.Ordinal)))
        {
            if (!IdentityKey.TryParse(path["authors/".Length..^".json".Length], out IdentityKey author))
            {
                continue;
            }

            // Problems are reported once, by the main verification pass; here the file is only read if it verifies.
            (MergedFile? match, FeedFile? _) = await VerifyPathAsync(layout, owner, FeedName.Main, versions, [], cancellationToken).ConfigureAwait(false);
            if (match is not null && TryReadSmall(layout.FileInFeed(owner, FeedName.Main, path), Limits.MessageBytes, out byte[]? bytes, out _)
                && DeviceList.TryParse(bytes, out DeviceList? list, out _) && list.Identity == author)
            {
                authors[author] = list;
            }
        }

        return authors;
    }

    /// <summary>
    /// The <c>authors/</c> device lists held in the owner's <c>main</c> (SPEC §6.4): an <c>aud-*</c> feed's copied comments
    /// are verified against them. Each is checked again here: signed by its identity, and stored under that identity.
    /// </summary>
    private static Dictionary<IdentityKey, DeviceList> HeldAuthors(FolderLayout layout, IdentityKey owner)
    {
        Dictionary<IdentityKey, DeviceList> authors = [];
        string directory = Path.Combine(layout.FeedDirectory(owner, FeedName.Main), "authors");
        if (!Directory.Exists(directory))
        {
            return authors;
        }

        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                if (IdentityKey.TryParse(Path.GetFileNameWithoutExtension(file), out IdentityKey author)
                    && DeviceList.TryParse(File.ReadAllBytes(file), out DeviceList? list, out _) && list.Identity == author)
                {
                    authors[author] = list;
                }
            }
            catch (IOException)
            {
                // Replaced while read: the next load reads the new version.
            }
        }

        return authors;
    }

    /// <summary>
    /// The device lists copied comments in <paramref name="owner"/>'s feeds are checked against before anything is written
    /// (SPEC §6.4): the <c>authors/</c> copies held in their <c>main</c>, each replaced by the author's own list held here
    /// when that one is newer.
    /// </summary>
    public static Dictionary<IdentityKey, DeviceList> KnownAuthors(FolderLayout layout, IdentityKey owner)
    {
        ArgumentNullException.ThrowIfNull(layout);
        Dictionary<IdentityKey, DeviceList> authors = HeldAuthors(layout, owner);
        AddHeldOwnLists(layout, owner, authors);
        return authors;
    }

    /// <summary>Every verified <c>devices.json</c> held in this folder: the folder owner's and each held friend's.</summary>
    public static IReadOnlyList<DeviceList> HeldLists(FolderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string peers = Path.Combine(layout.Root, "feeds", "peers");
        IEnumerable<IdentityKey> held = Directory.Exists(peers)
            ? Directory.EnumerateDirectories(peers).Select(d => IdentityKey.TryParse(Path.GetFileName(d), out IdentityKey i) ? i : (IdentityKey?)null).OfType<IdentityKey>()
            : [];
        List<DeviceList> lists = [];
        foreach (IdentityKey identity in held.Prepend(layout.Owner).Distinct())
        {
            if (TryLoadDevices(layout, identity, out DeviceList? list, out _))
            {
                lists.Add(list);
            }
        }

        return lists;
    }

    /// <summary>
    /// Takes the newest of each author's lists (SPEC §6.4: "its own friend copy or the copied file"): the receiver's own
    /// list and every friend's list held in this folder replace an <c>authors/</c> copy they validly succeed, and stand in
    /// for an author with no copy.
    /// </summary>
    private static void AddHeldOwnLists(FolderLayout layout, IdentityKey owner, Dictionary<IdentityKey, DeviceList> authors)
    {
        string peers = Path.Combine(layout.Root, "feeds", "peers");
        IEnumerable<IdentityKey> held = Directory.Exists(peers)
            ? Directory.EnumerateDirectories(peers).Select(d => IdentityKey.TryParse(Path.GetFileName(d), out IdentityKey i) ? i : (IdentityKey?)null).OfType<IdentityKey>()
            : [];
        foreach (IdentityKey author in held.Append(layout.Owner).Where(a => a != owner).Distinct())
        {
            if (TryLoadDevices(layout, author, out DeviceList? list, out _)
                && (!authors.TryGetValue(author, out DeviceList? copy) || DeviceListRules.Replaces(copy, list)))
            {
                authors[author] = list;
            }
        }
    }

    private static bool IsOriginValid(Origin origin, IdentityKey owner, FeedName feed, DeviceList ownerDevices, Dictionary<IdentityKey, DeviceList> authors)
    {
        if (origin.Feed is not Key32 outbox)
        {
            return ownerDevices.IsChainSeqValid(origin.Signer, feed.FeedId(owner), origin.Seq);
        }

        // A copied record came from its author's outbox to the owner (SPEC §6.4): find that author by the outbox ID.
        foreach ((IdentityKey author, DeviceList devices) in authors)
        {
            if (FeedName.ChatTo(owner).FeedId(author) == outbox)
            {
                return devices.IsChainSeqValid(origin.Signer, outbox, origin.Seq);
            }
        }

        return false;
    }

    /// <summary>Checks the one file at a path against the path's merged versions: its size, then its streamed hash.</summary>
    private static async Task<(MergedFile? Match, FeedFile? File)> VerifyPathAsync(
        FolderLayout layout, IdentityKey owner, FeedName feed, IReadOnlyList<MergedFile> versions, ConcurrentBag<LoadProblem> problems, CancellationToken cancellationToken)
    {
        string relative = versions[0].Path;
        string path = layout.FileInFeed(owner, feed, relative);
        FileInfo info = new(path);
        if (!info.Exists)
        {
            return (null, null);
        }

        if (info.LinkTarget is not null)
        {
            problems.Add(new LoadProblem(relative, "a symbolic link, never followed"));
            return (null, null);
        }

        List<MergedFile> sameSize = [.. versions.Where(v => v.Version.Size == info.Length)];
        if (sameSize.Count == 0)
        {
            problems.Add(new LoadProblem(relative, $"size {info.Length} matches no version the feed carries"));
            return (null, null);
        }

        // A hash sequence's op carries the sequence hash, so such a file is hashed in parts too (SPEC §6.8).
        BlobHasher hasher = new(sameSize.Any(v => v.Version.PartSize is not null));
        BlobHashes hashes;
        using (hasher)
        {
            try
            {
                hashes = await HashAsync(path, hasher, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Gone while the feed was read (a write or a hand change in progress): reported as missing.
                return (null, null);
            }
        }

        HashValue hash = hashes.FileHash;
        MergedFile? match = sameSize.FirstOrDefault(v => v.Version.Hash == (v.Version.PartSize is null ? hashes.FileHash : hashes.Hash));
        if (match is null)
        {
            problems.Add(new LoadProblem(relative, "hash matches no version the feed carries"));
            return (null, null);
        }

        return (match, new FeedFile(relative, hash, info.Length, FeedFiles.ToMilliseconds(info.LastWriteTimeUtc)));
    }

    private static async Task<BlobHashes> HashAsync(string path, BlobHasher hasher, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1024 * 1024];
        await using FileStream stream = new(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.Asynchronous | FileOptions.SequentialScan });
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.Update(buffer.AsSpan(0, read));
        }

        return hasher.Finish();
    }

    private static Record? ReadRecord(
        FolderLayout layout, IdentityKey owner, FeedName feed, MergedFile file, DeviceList ownerDevices, Dictionary<IdentityKey, DeviceList> authors, ConcurrentBag<LoadProblem> problems,
        FeedMergeResult? merged = null)
    {
        string path = file.Path;
        if (!TryReadSmall(layout.FileInFeed(owner, feed, path), Limits.RecordFileBytes, out byte[]? bytes, out string? error) || !RecordReader.TryRead(bytes, out Record? record, out error))
        {
            problems.Add(new LoadProblem(path, error!));
            return null;
        }

        DeviceList? devices = record.Author == owner ? ownerDevices : authors.GetValueOrDefault(record.Author);
        error = RecordValidator.Validate(record, new RecordContext(owner, feed.Name, path))
            ?? (merged is null ? null : CheckCopiedTarget(record, owner, merged))
            ?? (devices is null ? "no device list for the author (SPEC §6.4)" : CheckSigner(record.Signer, () => record.Source.Verify(record.Signer.Key), devices, file.Origins));
        if (error is not null)
        {
            problems.Add(new LoadProblem(path, error));
            return null;
        }

        return record;
    }

    /// <summary>
    /// A record by someone other than the owner, copied into their feed (SPEC §6.4, §6.7), must belong there: a comment or
    /// reaction on a post this feed carries, an edit or delete of a comment or reaction this feed carries (either may be
    /// removed since: a tombstone counts). Checked against the merged batches, not the files fetched, so every node agrees.
    /// </summary>
    public static string? CheckCopiedTarget(Record record, IdentityKey owner, FeedMergeResult merged)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(merged);
        if (record.Author == owner)
        {
            return null;
        }

        bool Carries(RecordKind kind, Ulid id) => RecordValidator.ExpectedPath(kind, id) is string p && (merged.Files.ContainsKey(p) || merged.Tombstones.Contains(p));
        return record switch
        {
            CommentRecord c => Carries(RecordKind.Post, c.Target.Id) ? null : "a copied comment's post isn't in this feed (SPEC §6.7)",
            ReactionRecord r => Carries(RecordKind.Post, r.Target.Id) ? null : "a copied reaction's post isn't in this feed (SPEC §6.7)",
            EditRecord e => Carries(RecordKind.Comment, e.Target.Id) || Carries(RecordKind.Reaction, e.Target.Id) ? null : "a copied edit must change a copied comment of its author (SPEC §6.7)",
            DeleteRecord d => Carries(RecordKind.Comment, d.Target.Id) || Carries(RecordKind.Reaction, d.Target.Id) ? null : "a copied delete must remove a copied comment of its author (SPEC §6.7)",
            _ => null,
        };
    }

    /// <summary>
    /// Whether a record or self event may stand (SPEC §3.2, §6.7): signed by a <c>full</c> device of its author, with a
    /// valid signature, and, if that device is revoked, carried in from that device's own chain (its <paramref name="origins"/>
    /// are already limited to what revocation allows).
    /// </summary>
    /// <param name="signer">The signing key.</param>
    /// <param name="verify">Checks the signature with that key (called last).</param>
    /// <param name="devices">The author's device list.</param>
    /// <param name="origins">Where the merged feed got the item from.</param>
    public static string? CheckSigner(SigningKey signer, Func<bool> verify, DeviceList devices, IReadOnlyList<Origin> origins)
    {
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(origins);
        DeviceEntry? device = devices.FindBySigning(signer);
        if (device is not { Role: DeviceRole.Full })
        {
            return "the signer isn't a full device of the author (SPEC §6.7)";
        }

        if (device.IsRevoked && !origins.Any(o => o.Signer == signer))
        {
            return "signed by a revoked device, and not carried in its own chain (SPEC §3.2)";
        }

        return verify() ? null : "bad signature";
    }

    private static ProfileRecord? ResolveProfile(
        FolderLayout layout, IdentityKey owner, FeedName feed, FeedMergeResult merged, ConcurrentBag<(MergedFile File, FeedFile Verified)> verified, DeviceList ownerDevices, ConcurrentBag<LoadProblem> problems)
    {
        List<StateVersion<ProfileRecord>> versions = [];
        foreach ((MergedFile file, FeedFile _) in verified.Where(v => v.File.Path == "profile.md"))
        {
            // Only the version on disk can be read; the others wait until they're fetched.
            Record? record = ReadRecord(layout, owner, feed, file, ownerDevices, [], problems);
            if (record is ProfileRecord profile)
            {
                versions.Add(StateResolver.Version(profile, file));
            }
        }

        merged.StateRemovedUpTo.TryGetValue("profile.md", out long removed);
        return StateResolver.Resolve(versions, removed == 0 ? null : removed, ResolutionRule.SingleWriter, ownerDevices).Current?.Document;
    }

    private static bool IsRecordKind(string kind)
    {
        return kind is "post" or "comment" or "reaction" or "edit" or "delete" or "chat";
    }

    private static bool TryReadSmall(string path, long limit, [NotNullWhen(true)] out byte[]? bytes, [NotNullWhen(false)] out string? error)
    {
        bytes = null;
        FileInfo info = new(path);
        if (!info.Exists)
        {
            error = "missing";
            return false;
        }

        if (info.LinkTarget is not null)
        {
            error = "a symbolic link, never followed";
            return false;
        }

        if (info.Length > limit)
        {
            error = $"larger than {limit} bytes";
            return false;
        }

        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Gone while the feed was read: a feed may be loaded while the daemon writes it.
            error = "missing";
            return false;
        }

        error = null;
        return true;
    }
}
