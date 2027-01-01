// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace BitBook.Daemon;

/// <summary>
/// A gRPC API that only this user can open (SPEC §11.5): a Unix socket in a private directory, or on Windows a named pipe
/// for this user. The daemon and a box (TODO 5.10a) listen the same way.
/// </summary>
internal static class LocalApi
{
    /// <summary>
    /// Private directories (0700) and no stale socket. The socket lives in the program's own directory for its folder, and
    /// the caller holds the folder lock, so anything left there is a crashed run's leftover.
    /// </summary>
    /// <exception cref="InvalidOperationException">A directory is open to other users.</exception>
    public static void Prepare(string runtimeDirectory, string socketPath)
    {
        string own = Path.GetDirectoryName(socketPath)!;
        if (OperatingSystem.IsWindows())
        {
            // The API is a named pipe that grants only this user (Kestrel's CurrentUserOnly): the directories hold plugins'
            // pipes' names only, under the user's own profile (TODO 2.4b).
            Directory.CreateDirectory(own);
            return;
        }

        foreach (string directory in new[] { runtimeDirectory, own })
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(directory) & others) != 0)
            {
                throw new InvalidOperationException($"{directory} must be private to this user (mode 0700).");
            }
        }

        // File.Delete removes a leftover socket (or a link itself, never its target).
        PatientFile.Delete(socketPath);
    }

    /// <summary>A host that listens on <paramref name="socketPath"/>.</summary>
    public static WebApplicationBuilder CreateBuilder(string socketPath)
    {
        // No configuration file is watched: the daemon is configured by its options and bitbook.toml only, and a watched
        // appsettings.json would hold an inotify instance (a per-user limit of 128 on Linux) for nothing.
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = ["--hostBuilder:reloadConfigOnChange=false"],
        });

        // One question to the API is six lines of the web server's log: they'd bury what the daemon itself says.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        // The API's local endpoint (SPEC §11.5): a Unix socket, or on Windows a named pipe only this user can open.
        if (OperatingSystem.IsWindows())
        {
            builder.WebHost.UseNamedPipes(pipes => pipes.CurrentUserOnly = true);
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(LocalSocket.PipeName(socketPath), listen => listen.Protocols = HttpProtocols.Http2));
        }
        else
        {
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http2));
        }

        return builder;
    }

    /// <summary>Once it listens: the socket is this user's alone (0600).</summary>
    public static void MakePrivate(string socketPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
