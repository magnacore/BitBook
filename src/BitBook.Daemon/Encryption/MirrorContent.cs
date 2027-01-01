// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// What a feed's mirror should hold, and what it needn't hold any longer (SPEC §12.4, TODO 5.32), from the feed's own
/// chains: they name every file's hash, so no photo or video is read again to find out.
/// </summary>
/// <remarks>
/// <b>A file leaves a mirror only on proof, never because it's missing here.</b> An account that was just recovered holds
/// few of its files for a while, and its box may have the only other copies. Proof is a <c>remove</c> op that left no path
/// with those bytes, or a newer version held here.
/// <para>
/// <b>What was deleted leaves every epoch's mirror; what was replaced leaves only the current one's</b>, which holds the
/// newer version. An earlier epoch's mirror keeps the last head and state documents it got: a member who was away since
/// can read nothing in it without them.
/// </para>
/// </remarks>
/// <param name="Files">The files held here, by the hash the feed names them with: where each is.</param>
/// <param name="Deleted">Hashes the feed named once and has removed.</param>
/// <param name="Superseded">Versions of state documents (and <c>profile.md</c>) that the one held here replaced.</param>
/// <param name="Heads">Each chain's head held here: its <c>seq</c>.</param>
internal sealed record MirrorContent(
    IReadOnlyDictionary<HashValue, string> Files, IReadOnlySet<HashValue> Deleted, IReadOnlySet<HashValue> Superseded, IReadOnlyDictionary<SigningKey, long> Heads)
{
    /// <summary>Reads an own feed's chains and small files.</summary>
    /// <param name="layout">The folder.</param>
    /// <param name="feed">An audience feed.</param>
    public static MirrorContent Read(FolderLayout layout, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        Dictionary<SigningKey, List<HeldBatch>> chains = FeedChains.ReadHeld(layout.FeedDirectory(layout.Owner, feed));
        FeedMergeResult merged = FeedChains.Merge(layout.Owner, feed, chains);
        Dictionary<HashValue, string> files = [];
        HashSet<HashValue> kept = [.. merged.Conflicts.SelectMany(c => c.Versions).Select(v => v.Version.Hash)];
        foreach (MergedFile file in merged.Files.Values)
        {
            kept.Add(file.Version.Hash);
            string path = layout.FileInFeed(layout.Owner, feed, file.Path);
            if (File.Exists(path))
            {
                files.TryAdd(file.Version.Hash, path);
            }
        }

        // State documents and the profile: the version on disk is the current one (small files, so they're hashed). One that
        // isn't there, or was changed by hand, proves nothing about the others.
        foreach ((string name, IReadOnlyList<MergedFile> candidates) in merged.StateCandidates.Where(s => !IsKeys(s.Key)))
        {
            string path = layout.FileInFeed(layout.Owner, feed, name);
            HashValue? held = File.Exists(path) ? Hashing.Blake3(File.ReadAllBytes(path)) : null;
            if (held is HashValue current && candidates.Any(v => v.Version.Hash == current))
            {
                kept.Add(current);
                files.TryAdd(current, path);
            }
            else
            {
                kept.UnionWith(candidates.Select(v => v.Version.Hash));
            }
        }

        HashSet<HashValue> gone = [];
        HashSet<HashValue> versions = [.. merged.StateCandidates.Values.SelectMany(v => v).Select(v => v.Version.Hash)];
        Dictionary<SigningKey, long> heads = [];
        foreach ((SigningKey signer, List<HeldBatch> batches) in chains)
        {
            string chain = layout.ManifestDirectory(layout.Owner, feed, signer);
            foreach (HeldBatch held in batches)
            {
                files.TryAdd(held.Batch.Hash, Path.Combine(chain, "batches", $"{held.Batch.Seq}.json"));
                gone.UnionWith(held.Batch.Ops.OfType<AddOp>().Select(op => op.Hash));
                if (held.Manifest is SnapshotManifest manifest)
                {
                    files.TryAdd(manifest.Hash, Path.Combine(chain, "snapshots", $"{held.Batch.Seq}.json"));
                    gone.UnionWith(manifest.Files.Select(f => f.Hash));
                }
            }

            string headPath = Path.Combine(chain, "head.json");
            if (File.Exists(headPath) && File.ReadAllBytes(headPath) is byte[] stored && Head.TryParse(stored, out Head? head, out _))
            {
                files.TryAdd(Hashing.Blake3(stored), headPath);
                heads[signer] = head.Seq;
            }
        }

        gone.ExceptWith(kept);
        gone.ExceptWith(files.Keys);
        return new MirrorContent(files, gone.Where(h => !versions.Contains(h)).ToHashSet(), gone.Where(versions.Contains).ToHashSet(), heads);
    }

    /// <summary>Whether a stored head of this feed is an earlier one than the head held here, which replaced it.</summary>
    public bool Replaced(Head head)
    {
        ArgumentNullException.ThrowIfNull(head);
        return Heads.TryGetValue(head.Signer, out long current) && head.Seq < current;
    }

    /// <summary>Epoch keys go to readers by themselves, never into a mirror (SPEC §12.4).</summary>
    private static bool IsKeys(string path) => path.StartsWith("keys/", StringComparison.Ordinal);
}
