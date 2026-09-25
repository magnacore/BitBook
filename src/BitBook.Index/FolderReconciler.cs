// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Feeds;

namespace BitBook.Index;

/// <summary>
/// Finds what changed in a feed's folder since it was indexed (analysis §7.11): after a crash, or when files were
/// edited or deleted by hand. It compares paths, sizes and times only; a dirty feed is loaded again with
/// <see cref="FeedLoader"/>, which verifies every hash.
/// </summary>
public static class FolderReconciler
{
    /// <summary>Lists a feed directory (<see cref="FeedFiles.Scan"/>: no <c>.manifest/</c>, no symbolic links).</summary>
    public static IReadOnlyList<FolderFile> Scan(string feedDirectory)
    {
        return FeedFiles.Scan(feedDirectory);
    }

    /// <summary>Compares what's indexed with what's on disk. Times are compared to the millisecond, as stored.</summary>
    public static FeedDrift Compare(IReadOnlyList<FeedFile> indexed, IReadOnlyList<FolderFile> onDisk)
    {
        ArgumentNullException.ThrowIfNull(indexed);
        ArgumentNullException.ThrowIfNull(onDisk);
        Dictionary<string, FeedFile> known = indexed.ToDictionary(f => f.Path, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<FolderFile> added = [];
        List<FolderFile> changed = [];
        foreach (FolderFile file in onDisk)
        {
            seen.Add(file.Path);
            if (!known.TryGetValue(file.Path, out FeedFile? was))
            {
                added.Add(file);
            }
            else if (was.Size != file.Size || was.Modified.ToUnixTimeMilliseconds() != file.Modified.ToUnixTimeMilliseconds())
            {
                changed.Add(file);
            }
        }

        List<FeedFile> removed = [.. indexed.Where(f => !seen.Contains(f.Path))];
        return new FeedDrift(added, removed, changed);
    }
}
