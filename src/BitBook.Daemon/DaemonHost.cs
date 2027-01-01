// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;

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
            LocalApi.Prepare(options.RuntimeDirectory, options.SocketPath);
            WebApplicationBuilder builder = LocalApi.CreateBuilder(options.SocketPath);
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
            builder.Services.AddSingleton<Encryption.MirrorTakeover>();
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
            builder.Services.AddSingleton<Sync.BlobSweep>();
            builder.Services.AddSingleton<Publishing.AuthorSnapshots>();
            builder.Services.AddSingleton<Media.IDiskSpace, Media.DriveSpace>();
            builder.Services.AddSingleton<Sync.Transfers>();
            builder.Services.AddSingleton<Sync.FeedSync>();
            builder.Services.AddSingleton<Sync.SeenAddresses>();
            builder.Services.AddSingleton<Sync.OwnSightings>();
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

            // Plugins (TODO 4.14): confined by the OS (bubblewrap on Linux where it's installed, AppContainer on Windows),
            // else run with the user's rights after an extra confirmation; each one's socket sits next to the API's, in
            // the daemon's private directory.
            builder.Services.AddSingleton<Plugins.DaemonPluginBackend>();
            builder.Services.AddSingleton(_ => BitBook.Plugins.Host.Confinement.ForThisMachine());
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
                LocalApi.MakePrivate(options.SocketPath);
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
}
