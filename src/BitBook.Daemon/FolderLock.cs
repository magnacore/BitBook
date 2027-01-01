// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon;

/// <summary>
/// One daemon per folder: an exclusive OS lock on <c>.local/daemon.lock</c>, held for the daemon's lifetime. The OS
/// releases it when the process ends, however it ends, so a crashed daemon never blocks the next one. Two
/// daemons on one folder would be two writers (invariant 1).
/// </summary>
public sealed class FolderLock : IDisposable
{
    private readonly FileStream _file;

    private FolderLock(FileStream file)
    {
        _file = file;
    }

    /// <summary>Takes the lock for <paramref name="folder"/>.</summary>
    /// <exception cref="InvalidOperationException">Another daemon holds it.</exception>
    public static FolderLock Acquire(string folder)
    {
        string local = Path.Combine(folder, ".local");
        PrivateDirectory.Create(folder);
        PrivateDirectory.Create(local);
        string path = Path.Combine(local, "daemon.lock");
        try
        {
            FileStream file = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            file.SetLength(0);
            byte[] pid = System.Text.Encoding.ASCII.GetBytes($"{Environment.ProcessId}\n");
            file.Write(pid);
            file.Flush();
            return new FolderLock(file);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"Another BitBook daemon is already running for {folder}.", e);
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose()
    {
        _file.Dispose();
    }
}
