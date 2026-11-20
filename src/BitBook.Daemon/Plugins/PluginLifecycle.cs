// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Plugins.Host;

namespace BitBook.Daemon.Plugins;

/// <summary>
/// Runs plugins only while the daemon runs (TODO 4.14): starts every enabled plugin when it's unlocked and the network
/// is up, and stops them all when it locks, fails or stops. It also passes the daemon's events to the plugins (through
/// <see cref="DaemonPluginBackend"/>) and the host's changes to the daemon's watchers (<c>plugin</c> events).
/// </summary>
/// <param name="core">The daemon.</param>
/// <param name="backend">What plugins hear of.</param>
/// <param name="plugins">The plugin host.</param>
public sealed class PluginLifecycle(DaemonCore core, DaemonPluginBackend backend, PluginManager plugins) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        plugins.Changed += OnChanged;

        // Subscribed now, before anything can unlock (a headless node unlocks once the host started).
        IAsyncEnumerable<DaemonEvent> events = core.WatchAsync(_stop.Token);
        _loop = Task.Run(() => FollowAsync(events), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        plugins.Changed -= OnChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        await plugins.StopAllAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _stop.Dispose();

    private void OnChanged(object? sender, string id) => core.Announce(new DaemonEvent { Plugin = new PluginChange { Id = id } });

    private async Task FollowAsync(IAsyncEnumerable<DaemonEvent> events)
    {
        bool running = false;
        try
        {
            await foreach (DaemonEvent item in events.ConfigureAwait(false))
            {
                if (item.StatusChanged is { } status && (status.State == DaemonState.Running) != running)
                {
                    running = !running;
                    if (running)
                    {
                        await plugins.StartAllAsync(_stop.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await plugins.StopAllAsync().ConfigureAwait(false);
                    }
                }

                backend.Observe(item);
            }
        }
        catch (OperationCanceledException)
        {
            // The daemon stops.
        }
    }
}
