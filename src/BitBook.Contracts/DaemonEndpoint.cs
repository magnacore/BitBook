// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace BitBook.Contracts;

/// <summary>
/// Where the daemon of a BitBook folder listens (<c>daemon.proto</c> TRANSPORT, SPEC §11.5): a socket in the user's
/// private runtime directory, named after the folder, so the daemon, CLI and GUI agree without configuration and
/// several folders can run side by side.
/// </summary>
public static class DaemonEndpoint
{
    /// <summary>The user's runtime directory for BitBook's sockets.</summary>
    /// <remarks>
    /// Linux: <c>$XDG_RUNTIME_DIR/bitbook</c> (a per-user tmpfs), else <c>~/.cache/bitbook/run</c>. macOS: the
    /// per-user <c>$TMPDIR/bitbook</c>. It must be private to the user (mode 0700); the daemon creates and checks it.
    /// </remarks>
    public static string RuntimeDirectory()
    {
        string? xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(xdg) && Path.IsPathFullyQualified(xdg))
        {
            return Path.Combine(xdg, "bitbook");
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(Path.GetTempPath(), "bitbook");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "bitbook", "run");
    }

    /// <summary>
    /// The daemon's own directory for <paramref name="folder"/>: <c>&lt;runtime&gt;/d-&lt;hash&gt;</c> (short: socket paths max out near
    /// 104 bytes). Only the daemon
    /// of that folder creates it, so what's inside is always its own (a leftover of a crashed run at worst).
    /// </summary>
    /// <remarks>The name is a hash of the folder's full path (a name only, not a security measure).</remarks>
    public static string DaemonDirectory(string folder, string runtimeDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(runtimeDirectory);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..12];
        return Path.Combine(runtimeDirectory, $"d-{name}");
    }

    /// <summary>The daemon's API socket for <paramref name="folder"/>.</summary>
    public static string SocketPath(string folder, string runtimeDirectory)
    {
        return Path.Combine(DaemonDirectory(folder, runtimeDirectory), "api.sock");
    }

    /// <summary>The daemon's socket for <paramref name="folder"/> in the default runtime directory.</summary>
    public static string SocketPath(string folder)
    {
        return SocketPath(folder, RuntimeDirectory());
    }

    /// <summary>The default BitBook folder: <c>~/BitBook</c>.</summary>
    public static string DefaultFolder()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "BitBook");
    }

    /// <summary>The default folder of a box (<c>bitbookd --box</c>, TODO 5.10a): <c>~/BitBookBox</c>.</summary>
    public static string DefaultBoxFolder()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "BitBookBox");
    }
}
