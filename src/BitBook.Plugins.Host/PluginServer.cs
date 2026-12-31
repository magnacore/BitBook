// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using BitBook.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BitBook.Plugins.Host;

/// <summary>
/// One plugin's API server (docs/design/plugin-api.md §5): every <c>plugin.proto</c> service on that plugin's own Unix
/// socket (0600), behind its token check. Nothing else listens on it, and no other plugin knows its token.
/// </summary>
public static class PluginServer
{
    /// <summary>The largest message a plugin may send (a media chunk, a UI tree).</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Starts serving <paramref name="session"/> on <paramref name="socket"/> (replacing a leftover socket file).
    /// <paramref name="identity"/> is who the plugin is to the OS, where that isn't the user
    /// (<see cref="IConfinement.Identity"/>): its pipe admits that identity too.
    /// </summary>
    public static async Task<WebApplication> StartAsync(PluginSession session, string socket, string? identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrEmpty(socket);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(socket))!);
        PatientFile.Delete(socket);
        // No configuration file is watched (as in the daemon): a watcher holds an inotify instance, a per-user limit of
        // 128 on Linux, and one per running plugin would use them up.
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = ["--hostBuilder:reloadConfigOnChange=false"],
        });
        builder.Logging.ClearProviders();
        // The plugin's own endpoint (SPEC §11.5): a Unix socket, or on Windows a named pipe only this user, and the
        // plugin's own identity if it has one, can open.
        if (OperatingSystem.IsWindows())
        {
            PipeSecurity? access = identity is null ? null : Access(identity);
            builder.WebHost.UseNamedPipes(pipes =>
            {
                pipes.CurrentUserOnly = access is null;
                pipes.PipeSecurity = access;
            });
            builder.WebHost.ConfigureKestrel(k => k.ListenNamedPipe(LocalSocket.PipeName(socket), o => o.Protocols = HttpProtocols.Http2));
        }
        else
        {
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socket, o => o.Protocols = HttpProtocols.Http2));
        }
        builder.Services.AddSingleton(session);
        builder.Services.AddSingleton<PluginTokenInterceptor>();
        builder.Services.AddTransient<PublishingService>();
        builder.Services.AddGrpc(o =>
        {
            o.Interceptors.Add<PluginTokenInterceptor>();
            o.MaxReceiveMessageSize = MaxMessageBytes;
        });
        WebApplication app = builder.Build();
        app.MapGrpcService<SessionService>();
        app.MapGrpcService<TimelineService>();
        app.MapGrpcService<PublishingService>();
        app.MapGrpcService<ChatsService>();
        app.MapGrpcService<FriendsService>();
        app.MapGrpcService<EventsService>();
        app.MapGrpcService<NotificationsService>();
        app.MapGrpcService<UiService>();
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The pipe of a plugin in an AppContainer: this user as with <c>CurrentUserOnly</c>, and the plugin, which may use the
    /// pipe but not make another of the same name, and so never pose as BitBook.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static PipeSecurity Access(string identity)
    {
        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = current.Owner ?? throw new InvalidOperationException("This Windows account has no identity.");
        PipeSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(identity), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>The longest a stop waits for open calls before it cuts them.</summary>
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Stops and disposes a plugin's server, waiting at most <see cref="StopGrace"/> for open calls: a plugin's broken
    /// or never-ending stream must not hold up a lock, a restart or a removal.
    /// </summary>
    public static async Task StopAsync(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        using CancellationTokenSource grace = new(StopGrace);
        try
        {
            await app.StopAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The grace ran out: the open connections were cut.
        }

        await app.DisposeAsync().ConfigureAwait(false);
    }
}
