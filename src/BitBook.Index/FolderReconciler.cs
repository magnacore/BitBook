// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Index;

/// <summary>
/// Finds what changed in a feed's folder since it was indexed (analysis §7.11): after a crash, or when files were
/// edited or deleted by hand. It compares paths, sizes and times only; the daemon hashes the changed files before it
/// trusts them, and materializes a dirty feed again.
/// </summary>
public static class FolderReconciler
{
    /// <summary>
    /// Lists the files of one feed directory with feed-relative <c>/</c> paths. The daemon-only <c>.manifest/</c> is
    /// skipped, and so are symbolic links and other reparse points, which a feed never contains and which could point
    /// outside the folder.
    /// </summary>
    public static IReadOnlyList<FolderFile> Scan(string feedDirectory)
    {
        ArgumentNullException.ThrowIfNull(feedDirectory);
        DirectoryInfo root = new(feedDirectory);
        if (!root.Exists)
        {
            return [];
        }

        List<FolderFile> files = [];
        Stack<DirectoryInfo> pending = new([root]);
        while (pending.TryPop(out DirectoryInfo? directory))
        {
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                string relative = Path.GetRelativePath(root.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (entry is DirectoryInfo sub)
                {
                    if (relative != ".manifest")
                    {
                        pending.Push(sub);
                    }
                }
                else if (entry is FileInfo file)
                {
                    files.Add(new FolderFile(relative, file.Length, TruncateToMilliseconds(file.LastWriteTimeUtc)));
                }
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return files;
    }

    /// <summary>Compares what's indexed with what's on disk. Times are compared to the millisecond, as stored.</summary>
    public static FeedDrift Compare(IReadOnlyList<IndexedFile> indexed, IReadOnlyList<FolderFile> onDisk)
    {
        ArgumentNullException.ThrowIfNull(indexed);
        ArgumentNullException.ThrowIfNull(onDisk);
        Dictionary<string, IndexedFile> known = indexed.ToDictionary(f => f.Path, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<FolderFile> added = [];
        List<FolderFile> changed = [];
        foreach (FolderFile file in onDisk)
        {
            seen.Add(file.Path);
            if (!known.TryGetValue(file.Path, out IndexedFile? was))
            {
                added.Add(file);
            }
            else if (was.Size != file.Size || was.Modified.ToUnixTimeMilliseconds() != file.Modified.ToUnixTimeMilliseconds())
            {
                changed.Add(file);
            }
        }

        List<IndexedFile> removed = [.. indexed.Where(f => !seen.Contains(f.Path))];
        return new FeedDrift(added, removed, changed);
    }

    private static DateTimeOffset TruncateToMilliseconds(DateTime utc)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }
}
