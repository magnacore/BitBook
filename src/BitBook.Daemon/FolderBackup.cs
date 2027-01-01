// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon;

/// <summary>What a backup wrote.</summary>
/// <param name="Files">Files copied.</param>
/// <param name="Bytes">Their total size.</param>
public sealed record BackupResult(long Files, long Bytes);

/// <summary>
/// A backup of the folder (TODO 4.1): every feed, <c>bitbook.toml</c> and the contacts (friends' public device lists and
/// addresses, <c>.local/contacts/</c>, so a restored device reaches them at once), copied to a new directory. It holds
/// nothing of <c>identity/</c> and the rest of <c>.local/</c> (caches, the lock, the trash): a restore takes it with the
/// recovery phrase and makes new device keys (SPEC §3.6), because a device's keys never run on two machines (invariant
/// 4). Files are only read; symbolic links are skipped. Files written meanwhile may be missing from it; after a restore,
/// friends supply them. The folders it makes are for the user alone (<see cref="PrivateDirectory"/>).
/// </summary>
public static class FolderBackup
{
    /// <summary>Copies the folder to <paramref name="destination"/>.</summary>
    /// <exception cref="ArgumentException">The destination isn't absolute, is inside the folder, or isn't a new or empty directory.</exception>
    public static async Task<BackupResult> ExportAsync(string folder, string destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(destination);
        if (!Path.IsPathFullyQualified(destination))
        {
            throw new ArgumentException("The backup's destination must be an absolute path.", nameof(destination));
        }

        string root = Path.GetFullPath(folder);
        string target = Path.GetFullPath(destination);
        if (IsInside(target, root) || IsInside(root, target))
        {
            throw new ArgumentException("The backup can't go inside the folder, nor the folder inside the backup.", nameof(destination));
        }

        if (File.Exists(target) || (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()))
        {
            throw new ArgumentException("The backup goes to a new or empty directory.", nameof(destination));
        }

        long files = 0;
        long bytes = 0;
        PrivateDirectory.Create(target);
        foreach (string source in Included(new DirectoryInfo(root), root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string copy = Path.Combine(target, Path.GetRelativePath(root, source));
            PrivateDirectory.Create(Path.GetDirectoryName(copy)!);
            await using (FileStream from = new(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            await using (FileStream to = new(copy, FileMode.CreateNew, FileAccess.Write))
            {
                await from.CopyToAsync(to, cancellationToken).ConfigureAwait(false);
                bytes += to.Length;
            }

            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(source));
            files++;
        }

        return new BackupResult(files, bytes);
    }

    private static IEnumerable<string> Included(DirectoryInfo directory, string root)
    {
        foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
        {
            string relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
            bool kept = relative is not "identity" && (!relative.StartsWith(".local", StringComparison.Ordinal) || relative is ".local" or ".local/contacts" || relative.StartsWith(".local/contacts/", StringComparison.Ordinal));
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || !kept)
            {
                continue;
            }

            if (entry is DirectoryInfo sub)
            {
                foreach (string file in Included(sub, root))
                {
                    yield return file;
                }
            }
            else
            {
                yield return entry.FullName;
            }
        }
    }

    private static bool IsInside(string path, string directory)
    {
        string prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        return path == directory || path.StartsWith(prefix, StringComparison.Ordinal);
    }
}
