// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.App.Services;

/// <summary>How the app stands with its daemon.</summary>
public enum ConnectionState
{
    /// <summary>Trying to reach it.</summary>
    Connecting,

    /// <summary>Connected, following its events.</summary>
    Connected,

    /// <summary>No daemon answers (and starting one didn't help).</summary>
    NoDaemon,
}

/// <summary>The app's link to its folder's daemon (TODO 4.3b): calls, the latest status, and its events.</summary>
public interface IDaemonConnection : IAsyncDisposable
{
    /// <summary>The API client (calls fail while not connected).</summary>
    public Daemon.DaemonClient Client { get; }

    /// <summary>How the connection stands.</summary>
    public ConnectionState State { get; }

    /// <summary>The daemon's latest status, once connected.</summary>
    public Status? Status { get; }

    /// <summary>A daemon event arrived (on a background thread).</summary>
    public event EventHandler<DaemonEvent>? EventReceived;

    /// <summary><see cref="State"/> or <see cref="Status"/> changed (on a background thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Starts connecting, and keeps the connection (reconnecting after a drop) until disposed.</summary>
    public void Start();
}

/// <summary>
/// The gRPC connection (TODO 4.3b): connects, follows <c>WatchEvents</c>, and reconnects with a growing pause after a
/// drop. When no daemon answers, it asks <paramref name="startDaemon"/> (the desktop head launches <c>bitbookd</c>) once
/// per outage.
/// </summary>
/// <param name="channel">The channel to the daemon's socket.</param>
/// <param name="startDaemon">Starts a daemon when none answers; returns whether it tried. May be <see langword="null"/>.</param>
public sealed class DaemonConnection(GrpcChannel channel, Func<CancellationToken, Task<bool>>? startDaemon) : IDaemonConnection
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    /// <summary>The daemon API version since which its events begin with the current status.</summary>
    private const uint StatusFirst = 8;

    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <inheritdoc />
    public Daemon.DaemonClient Client { get; } = new(channel);

    /// <inheritdoc />
    public ConnectionState State { get; private set; } = ConnectionState.Connecting;

    /// <inheritdoc />
    public Status? Status { get; private set; }

    /// <inheritdoc />
    public event EventHandler<DaemonEvent>? EventReceived;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public void Start()
    {
        _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        _stop.Dispose();
        channel.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        int failures = 0;
        bool started = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using AsyncServerStreamingCall<DaemonEvent> events = Client.WatchEvents(new WatchEventsRequest(), cancellationToken: cancellationToken);
                Status status = await Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancellationToken);
                bool follows = true;
                if (status.ApiVersion >= StatusFirst)
                {
                    // The daemon answers the two calls in any order. Only its first event proves that it keeps the events for
                    // this app: pages load after that, so whatever changes from then on reaches them (TODO 5.37).
                    follows = await events.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false);
                    status = follows ? events.ResponseStream.Current.StatusChanged ?? status : status;
                }

                Set(ConnectionState.Connected, status);
                failures = 0;
                started = false;
                while (follows && await events.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
                {
                    DaemonEvent item = events.ResponseStream.Current;
                    if (item.StatusChanged is { } changed)
                    {
                        Set(ConnectionState.Connected, changed);
                    }

                    EventReceived?.Invoke(this, item);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (RpcException)
            {
                // No daemon, or it stopped: start one once per outage, then keep trying.
                if (!started && startDaemon is not null)
                {
                    started = await startDaemon(cancellationToken).ConfigureAwait(false);
                }

                Set(failures >= 2 ? ConnectionState.NoDaemon : ConnectionState.Connecting, Status);
            }

            try
            {
                await Task.Delay(Pauses[Math.Min(failures++, Pauses.Length - 1)], cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Set(ConnectionState state, Status? status)
    {
        State = state;
        Status = status;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
