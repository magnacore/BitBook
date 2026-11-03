// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Core.Feeds;

/// <summary>One version of a file in the merged feed, with every chain and batch that carried it.</summary>
/// <param name="Version">The add op, without an origin.</param>
/// <param name="Origins">The valid origins, sorted: <see cref="Origin"/> is the first.</param>
public sealed record MergedFile(AddOp Version, IReadOnlyList<Origin> Origins)
{
    /// <summary>The path.</summary>
    public string Path => Version.Path;

    /// <summary>The origin a snapshot lists: the lowest (feed, signer, seq), so every node picks the same one.</summary>
    public Origin Origin => Origins[0];

    /// <summary>The add op with its origin, as a snapshot manifest lists it.</summary>
    public AddOp ToManifestEntry()
    {
        return Version with { Origin = Origin };
    }
}

/// <summary>Content paths that can't be kept: different versions of one path, or paths differing only in ASCII case.</summary>
/// <param name="Paths">The paths involved.</param>
/// <param name="Versions">Every version involved, all quarantined (SPEC §8.3, §4.1).</param>
/// <param name="Reason">Why.</param>
public sealed record MergeConflict(IReadOnlyList<string> Paths, IReadOnlyList<MergedFile> Versions, string Reason);

/// <summary>
/// The merged state of one feed (SPEC §8.3): its content files, the candidate versions of its state documents (which
/// <see cref="StateResolver"/> picks from once their blobs are parsed), and everything removed or refused.
/// </summary>
public sealed class FeedMergeResult
{
    internal FeedMergeResult(
        FeedName feed,
        SortedDictionary<string, MergedFile> files,
        SortedDictionary<string, IReadOnlyList<MergedFile>> stateCandidates,
        SortedDictionary<string, long> stateRemovedUpTo,
        SortedSet<string> tombstones,
        IReadOnlyList<MergeConflict> conflicts,
        IReadOnlyList<(string Path, Origin Origin)> rejectedOrigins)
    {
        Feed = feed;
        Files = files;
        StateCandidates = stateCandidates;
        StateRemovedUpTo = stateRemovedUpTo;
        Tombstones = tombstones;
        Conflicts = conflicts;
        RejectedOrigins = rejectedOrigins;
    }

    /// <summary>The feed.</summary>
    public FeedName Feed { get; }

    /// <summary>The present content files, by path.</summary>
    public IReadOnlyDictionary<string, MergedFile> Files { get; }

    /// <summary>Every carried version of each state document and <c>profile.md</c>, by path.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<MergedFile>> StateCandidates { get; }

    /// <summary>For state documents: versions with this <c>seq</c> or lower are removed (SPEC §8.3).</summary>
    public IReadOnlyDictionary<string, long> StateRemovedUpTo { get; }

    /// <summary>The tombstoned content paths: removed for good in this feed (SPEC §8.3).</summary>
    public IReadOnlySet<string> Tombstones { get; }

    /// <summary>Content that can't be kept. Quarantine every version and warn the user.</summary>
    public IReadOnlyList<MergeConflict> Conflicts { get; }

    /// <summary>Versions carried only by origins that revocation doesn't allow (SPEC §3.2), ignored.</summary>
    public IReadOnlyList<(string Path, Origin Origin)> RejectedOrigins { get; }

    /// <summary>
    /// The snapshot manifest of this state (SPEC §8.1): every content file and the chosen version of each state
    /// document, each with its origin, and every tombstone and state removal.
    /// </summary>
    /// <remarks>
    /// A path can't be in both lists (SPEC §8.1), so a state removal is left out when that path's current version is
    /// listed. Nothing is lost: the listed version has a higher <c>seq</c>, so it beats every removed one under each
    /// <see cref="ResolutionRule"/>.
    /// </remarks>
    /// <param name="currentState">The current version of each state document, from <see cref="StateResolver"/>.</param>
    public SnapshotManifest ToSnapshot(IEnumerable<MergedFile> currentState)
    {
        ArgumentNullException.ThrowIfNull(currentState);
        List<MergedFile> state = [.. currentState];
        HashSet<string> listed = [.. state.Select(f => f.Path)];
        IEnumerable<AddOp> files = Files.Values.Concat(state).Select(f => f.ToManifestEntry());
        IEnumerable<Removal> removed = Tombstones.Select(p => new Removal(p))
            .Concat(StateRemovedUpTo.Where(r => !listed.Contains(r.Key)).Select(r => new Removal(r.Key, r.Value)));
        return SnapshotManifest.Create(files, removed);
    }
}

/// <summary>
/// Merges the chains of one feed (SPEC §8.3). Add every verified batch (and snapshot, with its manifest) that
/// <see cref="BatchRules"/> accepted, in any order; <see cref="Build"/> depends only on the set added, never on the
/// order. Batches the daemon hasn't verified must never be added.
/// </summary>
/// <remarks>Not thread-safe. Merging is cheap; the daemon rebuilds it when a feed or its device list changes.</remarks>
/// <param name="owner">The feed owner.</param>
/// <param name="feed">The feed.</param>
public sealed class FeedMerge(IdentityKey owner, FeedName feed)
{
    private readonly Dictionary<string, Dictionary<AddOp, HashSet<Origin>>> _adds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tombstones = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _stateRemovals = new(StringComparer.Ordinal);
    private readonly Key32 _feedId = (feed ?? throw new ArgumentNullException(nameof(feed))).FeedId(owner);

    /// <summary>Adds a normal batch. An op's origin is the op's own (copied records) or this batch.</summary>
    /// <exception cref="ArgumentException">It's a snapshot batch, or belongs to another feed.</exception>
    public void Add(Batch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        CheckFeed(batch);
        if (batch.Snapshot is not null)
        {
            throw new ArgumentException("Add a snapshot batch together with its manifest.", nameof(batch));
        }

        Origin own = new(batch.Signer, batch.Seq);
        foreach (BatchOp op in batch.Ops)
        {
            switch (op)
            {
                case AddOp add:
                    Carry(add, add.Origin ?? own);
                    break;
                case RemoveOp { Seq: long seq } remove:
                    RemoveState(remove.Path, seq);
                    break;
                case RemoveOp remove:
                    _tombstones.Add(remove.Path);
                    break;
            }
        }
    }

    /// <summary>
    /// Adds a snapshot batch and its manifest (already matched by <see cref="BatchRules.Check"/>), or a normal batch
    /// when <paramref name="manifest"/> is <see langword="null"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The manifest isn't the batch's, or a snapshot batch comes without one.</exception>
    public void Add(Batch snapshotBatch, SnapshotManifest? manifest)
    {
        ArgumentNullException.ThrowIfNull(snapshotBatch);
        if (manifest is null)
        {
            Add(snapshotBatch);
            return;
        }

        CheckFeed(snapshotBatch);
        if (snapshotBatch.Snapshot?.Manifest != manifest.Hash)
        {
            throw new ArgumentException("The manifest isn't this snapshot batch's.", nameof(manifest));
        }

        foreach (AddOp file in manifest.Files)
        {
            Carry(file, file.Origin!);
        }

        foreach (Removal removal in manifest.Removed)
        {
            if (removal.Seq is long seq)
            {
                RemoveState(removal.Path, seq);
            }
            else
            {
                _tombstones.Add(removal.Path);
            }
        }
    }

    /// <summary>
    /// Builds the merged state. Revocation is checked per origin (SPEC §3.2): <paramref name="originIsValid"/> says
    /// whether an origin's chain was allowed to write at that <c>seq</c>, against the owner's device list, or for
    /// copied records (<see cref="Origin.Feed"/> set) the commenter's (SPEC §6.4).
    /// </summary>
    public FeedMergeResult Build(Func<Origin, bool> originIsValid)
    {
        ArgumentNullException.ThrowIfNull(originIsValid);
        SortedDictionary<string, MergedFile> files = new(StringComparer.Ordinal);
        SortedDictionary<string, IReadOnlyList<MergedFile>> state = new(StringComparer.Ordinal);
        List<MergeConflict> conflicts = [];
        List<(string, Origin)> rejected = [];

        foreach ((string path, Dictionary<AddOp, HashSet<Origin>> versions) in _adds.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            List<MergedFile> valid = [];
            foreach ((AddOp version, HashSet<Origin> origins) in versions)
            {
                List<Origin> allowed = [.. origins.Where(originIsValid).Order(OriginOrder.Instance)];
                rejected.AddRange(origins.Where(o => !originIsValid(o)).Select(o => (path, o)));
                if (allowed.Count != 0)
                {
                    valid.Add(new MergedFile(version, allowed));
                }
            }

            valid.Sort((a, b) => string.CompareOrdinal(a.Version.Hash.ToString(), b.Version.Hash.ToString()));
            if (valid.Count == 0)
            {
                continue;
            }

            if (!FeedPaths.IsContentKind(valid[0].Version.Kind))
            {
                state[path] = valid;
            }
            else if (_tombstones.Contains(path))
            {
                // A tombstone wins over every add, whichever chain or snapshot carried it (SPEC §8.3).
            }
            else if (valid.Count == 1)
            {
                files[path] = valid[0];
            }
            else
            {
                conflicts.Add(new MergeConflict([path], valid, "two versions of one content path (SPEC §8.3)"));
            }
        }

        // Paths that differ only in ASCII case can't both exist on macOS or Windows (SPEC §4.1): keep neither.
        foreach (IGrouping<string, MergedFile> clash in files.Values.GroupBy(f => FeedPaths.UniquenessKey(f.Path), StringComparer.Ordinal).Where(g => g.Count() > 1).ToList())
        {
            conflicts.Add(new MergeConflict([.. clash.Select(f => f.Path)], [.. clash], "paths that differ only in ASCII case (SPEC §4.1)"));
            foreach (MergedFile f in clash)
            {
                files.Remove(f.Path);
            }
        }

        rejected.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1) is int c && c != 0 ? c : OriginOrder.Instance.Compare(a.Item2, b.Item2));
        return new FeedMergeResult(
            feed,
            files,
            state,
            new SortedDictionary<string, long>(_stateRemovals, StringComparer.Ordinal),
            new SortedSet<string>(_tombstones, StringComparer.Ordinal),
            conflicts,
            rejected);
    }

    private void CheckFeed(Batch batch)
    {
        if (batch.Feed != _feedId || batch.Owner != owner)
        {
            throw new ArgumentException("The batch belongs to another feed.", nameof(batch));
        }
    }

    private void Carry(AddOp add, Origin origin)
    {
        AddOp version = add with { Origin = null };
        if (!_adds.TryGetValue(add.Path, out Dictionary<AddOp, HashSet<Origin>>? versions))
        {
            versions = [];
            _adds[add.Path] = versions;
        }

        if (!versions.TryGetValue(version, out HashSet<Origin>? origins))
        {
            origins = [];
            versions[version] = origins;
        }

        origins.Add(origin);
    }

    private void RemoveState(string path, long seq)
    {
        _stateRemovals[path] = Math.Max(seq, _stateRemovals.GetValueOrDefault(path));
    }

    /// <summary>Origins ordered by (feed, signer, seq); this feed's own origins (no feed) first.</summary>
    private sealed class OriginOrder : IComparer<Origin>
    {
        public static OriginOrder Instance { get; } = new();

        public int Compare(Origin? x, Origin? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            int byFeed = string.CompareOrdinal(x.Feed?.ToHex() ?? string.Empty, y.Feed?.ToHex() ?? string.Empty);
            if (byFeed != 0)
            {
                return byFeed;
            }

            int bySigner = string.CompareOrdinal(x.Signer.ToString(), y.Signer.ToString());
            return bySigner != 0 ? bySigner : x.Seq.CompareTo(y.Seq);
        }
    }
}
