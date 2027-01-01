// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon;

/// <summary>
/// Folders only the user can look into: what friends wrote for them isn't for the computer's other users (TODO 5.43). On
/// Windows, a folder in the user's profile is theirs anyway.
/// </summary>
internal static class PrivateDirectory
{
    /// <summary>Makes <paramref name="path"/> (and what's missing above it) for the user alone. One that's there stays as it is: its owner set it so.</summary>
    public static void Create(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else if (!Directory.Exists(path))
        {
            // One by one: .NET would make those above it for everybody.
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } above)
            {
                Create(above);
            }

            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
