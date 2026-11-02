// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Media;

/// <summary>Free space where the folder lives (TODO 3.5: downloads never fill the disk).</summary>
public interface IDiskSpace
{
    /// <summary>The bytes free to this user on the file system holding <paramref name="path"/>.</summary>
    public long FreeBytes(string path);
}

/// <summary>The file system's own count (<see cref="DriveInfo"/> on the folder's path, so the right mount on Linux).</summary>
public sealed class DriveSpace : IDiskSpace
{
    /// <inheritdoc />
    public long FreeBytes(string path)
    {
        return new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace;
    }
}
