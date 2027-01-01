// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;

namespace BitBook.Daemon.Box;

/// <summary>Builds the box (<c>bitbookd --box</c>, TODO 5.10a): the folder's lock, its settings and places, the supervisor, and the API.</summary>
public static class BoxHost
{
    /// <summary>Builds the host. Tests replace services through <paramref name="configure"/>.</summary>
    /// <exception cref="InvalidOperationException">Another box runs for this folder, or the runtime directory isn't private.</exception>
    public static WebApplication Build(BoxOptions options, Action<IServiceCollection>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Directory.Exists(Path.Combine(options.Folder, "feeds")) || Directory.Exists(Path.Combine(options.Folder, "identity")))
        {
            throw new InvalidOperationException($"{options.Folder} is a BitBook folder. A box needs a folder of its own, which holds one for each device.");
        }

        FolderLock folderLock = FolderLock.Acquire(options.Folder);
        try
        {
            LocalApi.Prepare(options.RuntimeDirectory, options.SocketPath);
            WebApplicationBuilder builder = LocalApi.CreateBuilder(options.SocketPath);

            // Its host reads this log (`docker compose logs`, `journalctl`): a line each, with whose daemon says it.
            builder.Logging.AddSimpleConsole(console => console.SingleLine = true);
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(BoxTimings.Default);
            builder.Services.AddSingleton(sp => new BoxFolder(options.Folder, sp.GetRequiredService<TimeProvider>()));
            builder.Services.AddSingleton<IPlaceLauncher, PlaceLauncher>();
            builder.Services.AddSingleton<BoxSupervisor>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<BoxSupervisor>());
            builder.Services.AddGrpc();

            // The box waits for its places, which may take BoxTimings.Patience each, all at once.
            builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = BoxTimings.Default.Patience + TimeSpan.FromSeconds(10));
            configure?.Invoke(builder.Services);

            WebApplication app = builder.Build();
            app.Services.GetRequiredService<BoxFolder>().Prepare();
            app.MapGrpcService<BoxGrpcService>();
            app.Lifetime.ApplicationStarted.Register(() => LocalApi.MakePrivate(options.SocketPath));
            app.Lifetime.ApplicationStopped.Register(() =>
            {
                PatientFile.Delete(options.SocketPath);
                folderLock.Dispose();
            });
            return app;
        }
        catch
        {
            folderLock.Dispose();
            throw;
        }
    }
}
