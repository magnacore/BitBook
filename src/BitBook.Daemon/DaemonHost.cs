// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace BitBook.Daemon;

/// <summary>
/// Builds the daemon: the folder lock first (so a second daemon can never touch the first one's socket), then
/// the private runtime directory, the gRPC API on the folder's Unix socket (SPEC §11.5), and the core.
/// </summary>
public static class DaemonHost
{
    /// <summary>Builds the host. Tests replace <see cref="INetworkFactory"/> through <paramref name="configure"/>.</summary>
    /// <exception cref="InvalidOperationException">Another daemon runs for this folder, or the runtime directory isn't private.</exception>
    public static WebApplication Build(DaemonOptions options, Action<IServiceCollection>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        FolderLock folderLock = FolderLock.Acquire(options.Folder);
        try
        {
            PrepareSocket(options);
            // No configuration file is watched: the daemon is configured by its options and bitbook.toml only, and a watched
            // appsettings.json would hold an inotify instance (a per-user limit of 128 on Linux) for nothing.
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                Args = ["--hostBuilder:reloadConfigOnChange=false"],
            });
            // The API's local endpoint (SPEC §11.5): a Unix socket, or on Windows a named pipe only this user can open.
            if (OperatingSystem.IsWindows())
            {
                builder.WebHost.UseNamedPipes(pipes => pipes.CurrentUserOnly = true);
                builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(LocalSocket.PipeName(options.SocketPath), listen => listen.Protocols = HttpProtocols.Http2));
            }
            else
            {
                builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(options.SocketPath, listen => listen.Protocols = HttpProtocols.Http2));
            }

            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(folderLock);
            builder.Services.AddSingleton<IKeyring, SecretToolKeyring>();
            builder.Services.AddSingleton<KeyStore>();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(DaemonTimings.Default);
            builder.Services.AddSingleton(sp => new Invites.InviteStore(options.Folder, sp.GetRequiredService<TimeProvider>()));
            builder.Services.AddSingleton(sp => new Publishing.FeedWriter(options.Folder, sp.GetRequiredService<TimeProvider>()));
            builder.Services.AddSingleton(new Friends.ContactStore(options.Folder));
            builder.Services.AddSingleton<Encryption.EpochKeys>();
            builder.Services.AddSingleton<Encryption.Mirrors>();
            builder.Services.AddSingleton<Encryption.StorageNode>();
            builder.Services.AddSingleton<Friends.FriendService>();
            builder.Services.AddSingleton<Media.IThumbnails, Media.FfmpegThumbnails>();
            builder.Services.AddSingleton<Media.IVideoDownscaler, Media.FfmpegDownscaler>();
            builder.Services.AddSingleton<Publishing.Publisher>();
            builder.Services.AddSingleton(new Watching.PurgeList(options.Folder));
            builder.Services.AddSingleton<Watching.FolderWatcher>();
            builder.Services.AddSingleton<Messaging.RequestRouter>();
            builder.Services.AddSingleton<Sync.FeedIndexer>();
            builder.Services.AddSingleton<Sync.AccessControl>();
            builder.Services.AddSingleton<Sync.SyncQuarantine>();
            builder.Services.AddSingleton<Sync.SeedingWindow>();
            builder.Services.AddSingleton<Sync.FriendQuotas>();
            builder.Services.AddSingleton<Sync.Retention>();
            builder.Services.AddSingleton<Publishing.AuthorSnapshots>();
            builder.Services.AddSingleton<Media.IDiskSpace, Media.DriveSpace>();
            builder.Services.AddSingleton<Sync.Transfers>();
            builder.Services.AddSingleton<Sync.FeedSync>();
            builder.Services.AddSingleton<Sync.SeenAddresses>();
            builder.Services.AddSingleton<Sync.Introductions>();
            builder.Services.AddSingleton<Sync.SyncService>();
            builder.Services.AddSingleton<Networking.RelayRegistry>();
            builder.Services.AddSingleton<Presence.PresenceService>();
            builder.Services.AddSingleton<Publishing.CommentCopier>();
            builder.Services.AddSingleton<Devices.OwnDevices>();
            builder.Services.AddSingleton<Devices.DeviceAdder>();
            builder.Services.AddSingleton<Devices.DeviceRevoker>();
            builder.Services.AddSingleton<Devices.RecoverySources>();
            builder.Services.AddSingleton<Friends.DeviceRequests>();
            builder.Services.AddSingleton<INetworkFactory, SidecarNetworkFactory>();
            builder.Services.AddSingleton<DaemonCore>();

            // Plugins (TODO 4.14): confined by bubblewrap where it's installed (Linux), else run with the user's rights
            // after an extra confirmation; each one's socket sits next to the API's, in the daemon's private directory.
            builder.Services.AddSingleton<Plugins.DaemonPluginBackend>();
            builder.Services.AddSingleton<BitBook.Plugins.Host.IConfinement>(_ =>
                BitBook.Plugins.Host.BubblewrapConfinement.Find() is { } bwrap ? new BitBook.Plugins.Host.BubblewrapConfinement(bwrap) : new BitBook.Plugins.Host.NoConfinement());
            builder.Services.AddSingleton(sp => new BitBook.Plugins.Host.PluginManager(
                options.Folder,
                Path.GetDirectoryName(options.SocketPath)!,
                sp.GetRequiredService<Plugins.DaemonPluginBackend>(),
                sp.GetRequiredService<BitBook.Plugins.Host.IConfinement>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<BitBook.Plugins.Host.PluginManager>>(),
                sp.GetService<BitBook.Plugins.Host.PluginTimings>()));
            builder.Services.AddHostedService<Plugins.PluginLifecycle>();
            builder.Services.AddGrpc();
            configure?.Invoke(builder.Services);

            WebApplication app = builder.Build();

            // Create the core now: it reads the folder's state, and owns (and finally releases) the folder lock.
            app.Services.GetRequiredService<DaemonCore>();
            app.MapGrpcService<DaemonGrpcService>();
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(options.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                if (options.Headless)
                {
                    // A headless node unlocks itself, if its key allows (TODO 4.10); the API answers meanwhile.
                    _ = app.Services.GetRequiredService<DaemonCore>().UnlockUnattendedAsync(app.Lifetime.ApplicationStopping);
                }
            });
            app.Lifetime.ApplicationStopped.Register(() => PatientFile.Delete(options.SocketPath));
            return app;
        }
        catch
        {
            folderLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Private directories (0700) and no stale socket. The socket lives in the daemon's own directory for this
    /// folder, and this process holds the folder lock, so anything left there is a crashed run's leftover.
    /// </summary>
    private static void PrepareSocket(DaemonOptions options)
    {
        string own = Path.GetDirectoryName(options.SocketPath)!;
        if (OperatingSystem.IsWindows())
        {
            // The API is a named pipe that grants only this user (Kestrel's CurrentUserOnly): the directories hold plugins'
            // pipes' names only, under the user's own profile (TODO 2.4b).
            Directory.CreateDirectory(own);
            return;
        }

        foreach (string directory in new[] { options.RuntimeDirectory, own })
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(directory) & others) != 0)
            {
                throw new InvalidOperationException($"{directory} must be private to this user (mode 0700).");
            }
        }

        // File.Delete removes a leftover socket (or a link itself, never its target).
        PatientFile.Delete(options.SocketPath);
    }
}
