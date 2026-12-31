// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.App.Services;
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Net.Client;

namespace BitBook.Integration.Tests;

/// <summary>The app's connection to a real daemon (TODO 4.3b, 5.37).</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class AppConnectionTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task OnceConnectedNothingIsMissedHoweverLateTheWatchingBegins()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon ann, _) = await _world.PersonAsync("ann", "Ann");
        GrpcChannel channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new LateWatching(new SocketsHttpHandler { ConnectCallback = (_, token) => LocalSocket.ConnectAsync(ann.Options.SocketPath, token) }),
            DisposeHttpClient = true,
        });
        await using DaemonConnection app = new(channel, startDaemon: null);
        ConcurrentQueue<DaemonEvent> events = [];
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        app.EventReceived += (_, item) => events.Enqueue(item);
        app.Changed += (_, _) =>
        {
            if (app.State == ConnectionState.Connected)
            {
                connected.TrySetResult();
            }
        };

        app.Start();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(DaemonState.Running, app.Status?.State);

        // At once, as when something changes while the app opens on a busy computer.
        await ann.Client.SetSettingAsync(new SetSettingRequest { Key = "ui.theme", Value = new SettingValue { Text = "dark" } }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(events.Any(e => e.Settings?.Keys.Contains("ui.theme") == true)), ct);
        await ann.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(app.Status?.State == DaemonState.Locked), ct);
    }

    /// <summary>Holds back the call that follows events, so every other call is answered first.</summary>
    private sealed class LateWatching(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/WatchEvents", StringComparison.Ordinal) == true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
