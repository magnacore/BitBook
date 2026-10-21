// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Daemon;

/// <summary>The batches of a feed's chains as held in its <c>.manifest/</c>, and the merged view they give.</summary>
public static class FeedChains
{
    /// <summary>
    /// The batches held for each chain of a feed directory, in <c>seq</c> order: parsed and named right, not yet linked or
    /// checked against the owner's devices (callers offer them to a <see cref="ChainState"/> or a merge that does).
    /// </summary>
    public static Dictionary<SigningKey, List<Batch>> ReadHeld(string directory)
    {
        Dictionary<SigningKey, List<Batch>> held = [];
        string manifests = Path.Combine(directory, ".manifest");
        foreach (string chain in Directory.Exists(manifests) ? Directory.EnumerateDirectories(manifests) : [])
        {
            if (!SigningKey.TryParse(Path.GetFileName(chain), out SigningKey signer))
            {
                continue;
            }

            List<Batch> batches = [];
            string folder = Path.Combine(chain, "batches");
            foreach (string file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json") : [])
            {
                if (Batch.TryParse(File.ReadAllBytes(file), out Batch? batch, out _) && batch.Signer == signer
                    && Path.GetFileNameWithoutExtension(file) == batch.Seq.ToString(CultureInfo.InvariantCulture))
                {
                    batches.Add(batch);
                }
            }

            held[signer] = [.. batches.OrderBy(b => b.Seq)];
        }

        return held;
    }

    /// <summary>
    /// What the batches of an own feed carry, merged (paths, versions with their origins, tombstones), without reading
    /// any file: cheap enough to decide what to add next.
    /// </summary>
    public static FeedMergeResult MergeOwn(FolderLayout layout, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        FeedMerge merge = new(layout.Owner, feed);
        foreach (List<Batch> chain in ReadHeld(layout.FeedDirectory(layout.Owner, feed)).Values)
        {
            foreach (Batch batch in chain)
            {
                merge.Add(batch);
            }
        }

        return merge.Build(_ => true);
    }
}
