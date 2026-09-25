// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Core.Feeds;

/// <summary>A verified file of a feed: its hash was checked against the merged feed (SPEC §8.4 step 5).</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Hash">Its BLAKE3 hash.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">Its last-write time when it was verified, to the millisecond.</param>
public sealed record FeedFile(string Path, HashValue Hash, long Size, DateTimeOffset Modified);

/// <summary>A file as it is on disk now, not yet verified.</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">Its last-write time, to the millisecond.</param>
public sealed record FolderFile(string Path, long Size, DateTimeOffset Modified);

/// <summary>Listing a feed directory.</summary>
public static class FeedFiles
{
    /// <summary>
    /// Lists the files of one feed directory with feed-relative <c>/</c> paths, sorted. The daemon-only
    /// <c>.manifest/</c> is skipped, and so are symbolic links and other reparse points, which a feed never contains
    /// and which could point outside the folder.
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
                    files.Add(new FolderFile(relative, file.Length, ToMilliseconds(file.LastWriteTimeUtc)));
                }
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return files;
    }

    /// <summary>A UTC file time truncated to the millisecond, as the index stores it.</summary>
    public static DateTimeOffset ToMilliseconds(DateTime utc)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
    }
}
