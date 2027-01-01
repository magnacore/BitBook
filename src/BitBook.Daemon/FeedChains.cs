// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BitBook.Core;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Daemon;

/// <summary>A batch held in a chain, with its manifest when it's a snapshot batch (SPEC §8.1).</summary>
/// <param name="Batch">The batch.</param>
/// <param name="Manifest">Its snapshot manifest, from <c>snapshots/&lt;seq&gt;.json</c>; <see langword="null"/> for a normal batch.</param>
public sealed record HeldBatch(Batch Batch, SnapshotManifest? Manifest);

/// <summary>The batches of a feed's chains as held in its <c>.manifest/</c>, and the merged view they give.</summary>
public static class FeedChains
{
    /// <summary>
    /// The batches held for each chain of a feed directory, in <c>seq</c> order: parsed and named right, not yet linked or
    /// checked against the owner's devices (callers offer them to a <see cref="ChainState"/> or a merge that does). A
    /// snapshot batch comes with its manifest, matched to its reference; one whose manifest is missing or wrong is left
    /// out, as it can't be merged.
    /// </summary>
    public static Dictionary<SigningKey, List<HeldBatch>> ReadHeld(string directory)
    {
        Dictionary<SigningKey, List<HeldBatch>> held = [];
        string manifests = Path.Combine(directory, ".manifest");
        foreach (string chain in Directory.Exists(manifests) ? Directory.EnumerateDirectories(manifests) : [])
        {
            if (!SigningKey.TryParse(Path.GetFileName(chain), out SigningKey signer))
            {
                continue;
            }

            List<HeldBatch> batches = [];
            string folder = Path.Combine(chain, "batches");
            foreach (string file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json") : [])
            {
                if (!Batch.TryParse(File.ReadAllBytes(file), out Batch? batch, out _) || batch.Signer != signer
                    || Path.GetFileNameWithoutExtension(file) != batch.Seq.ToString(CultureInfo.InvariantCulture))
                {
                    continue;
                }

                SnapshotManifest? manifest = null;
                if (batch.Snapshot is SnapshotRef snapshot
                    && (!TryReadManifest(Path.Combine(chain, "snapshots", Path.GetFileName(file)), out manifest) || manifest.Reference != snapshot))
                {
                    continue;
                }

                batches.Add(new HeldBatch(batch, manifest));
            }

            held[signer] = [.. batches.OrderBy(b => b.Batch.Seq)];
        }

        return held;
    }

    /// <summary>Every hash the held batches of a feed name: their own, their files' and their snapshots'.</summary>
    public static HashSet<HashValue> NamedHashes(string directory)
    {
        HashSet<HashValue> named = [];
        foreach (HeldBatch held in ReadHeld(directory).Values.SelectMany(chain => chain))
        {
            named.Add(held.Batch.Hash);
            named.UnionWith(held.Batch.Ops.OfType<AddOp>().Select(op => op.Hash));
            if (held.Manifest is SnapshotManifest manifest)
            {
                named.Add(manifest.Hash);
                named.UnionWith(manifest.Files.Select(f => f.Hash));
            }
        }

        return named;
    }

    /// <summary>
    /// What the batches (and snapshots) of an own feed carry, merged (paths, versions with their origins, tombstones),
    /// reading only its <c>.manifest/</c>: cheap enough to decide what to add next.
    /// </summary>
    public static FeedMergeResult MergeOwn(FolderLayout layout, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        return Merge(layout.Owner, feed, ReadHeld(layout.FeedDirectory(layout.Owner, feed)));
    }

    /// <summary>The merged view of an own feed's chains as <see cref="ReadHeld"/> gave them.</summary>
    public static FeedMergeResult Merge(IdentityKey owner, FeedName feed, IReadOnlyDictionary<SigningKey, List<HeldBatch>> chains)
    {
        ArgumentNullException.ThrowIfNull(chains);
        FeedMerge merge = new(owner, feed);
        foreach (List<HeldBatch> chain in chains.Values)
        {
            foreach (HeldBatch held in chain)
            {
                merge.Add(held.Batch, held.Manifest);
            }
        }

        return merge.Build(_ => true);
    }

    private static bool TryReadManifest(string path, [NotNullWhen(true)] out SnapshotManifest? manifest)
    {
        manifest = null;
        return File.Exists(path) && new FileInfo(path).Length <= Limits.SnapshotManifestBytes && SnapshotManifest.TryParse(File.ReadAllBytes(path), out manifest, out _);
    }
}
