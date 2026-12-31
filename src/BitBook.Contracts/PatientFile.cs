// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Contracts;

/// <summary>
/// Moves, replaces and deletes files, waiting a moment for whoever has them open (TODO 5.7d). Windows refuses while any
/// program does, even the daemon's own reader of a state document or a virus scanner looking at a new file; Linux and
/// macOS never do. The daemon and the plugin host use only these (a test checks it).
/// </summary>
/// <remarks>On Windows they block the calling thread for up to about two seconds before giving up.</remarks>
public static class PatientFile
{
    // Windows's "access denied" (replacing or deleting a file someone has open), "sharing violation" and "lock violation".
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    // "The directory is not empty": a file inside was deleted, but someone still has it open.
    private const int NotEmpty = unchecked((int)0x80070091);

    private const int Attempts = 16;
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(160);

    /// <summary><see cref="File.Move(string, string, bool)"/>, patiently.</summary>
    /// <param name="source">The file to move.</param>
    /// <param name="destination">Where to.</param>
    /// <param name="overwrite">Whether to replace a file already there; otherwise that's an <see cref="IOException"/> at once.</param>
    public static void Move(string source, string destination, bool overwrite = false)
    {
        Do(() => File.Move(source, destination, overwrite));
    }

    /// <summary><see cref="File.Delete(string)"/>, patiently: a file that isn't there is fine.</summary>
    /// <param name="path">The file to delete.</param>
    public static void Delete(string path)
    {
        Do(() => File.Delete(path));
    }

    /// <summary><see cref="Directory.Move(string, string)"/>, patiently: Windows refuses while any file inside is open.</summary>
    /// <param name="source">The folder to move.</param>
    /// <param name="destination">Where to; nothing may be there.</param>
    public static void MoveDirectory(string source, string destination)
    {
        Do(() => Directory.Move(source, destination));
    }

    /// <summary>
    /// <see cref="Directory.Delete(string, bool)"/> with everything inside, patiently: a folder that isn't there is fine. A
    /// program's files stay in use on Windows for a moment after it ended, so a removed plugin's folder needs this too.
    /// </summary>
    /// <param name="path">The folder to delete.</param>
    public static void DeleteDirectory(string path)
    {
        Do(() =>
        {
            // Each try deletes what it can, so a later one finds less, or nothing.
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        });
    }

    /// <summary>Does <paramref name="action"/>, trying again after longer and longer waits while a file is in use.</summary>
    /// <param name="action">One file system call, which can be made again if it failed.</param>
    /// <param name="wait">Waits this long.</param>
    internal static void Patiently(Action action, Action<TimeSpan> wait)
    {
        TimeSpan next = TimeSpan.FromMilliseconds(10);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (attempt < Attempts && IsInUse(e))
            {
                wait(next);
                next = next * 2 < LongestWait ? next * 2 : LongestWait;
            }
        }
    }

    /// <summary>Only Windows refuses because a file is in use: elsewhere a refusal is final, and is reported at once.</summary>
    private static void Do(Action action)
    {
        if (OperatingSystem.IsWindows())
        {
            Patiently(action, Thread.Sleep);
        }
        else
        {
            action();
        }
    }

    private static bool IsInUse(Exception e)
    {
        return e is IOException or UnauthorizedAccessException && e.HResult is AccessDenied or SharingViolation or LockViolation or NotEmpty;
    }
}
