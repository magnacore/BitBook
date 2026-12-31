// SPDX-License-Identifier: GPL-3.0-or-later

namespace BitBook.Daemon;

/// <summary>
/// The daemon's long-running work (TODO 5.27): rounds that repeat, and events that are followed, until the device locks
/// or the daemon stops. One failure never ends them. Whatever a round throws (a file another program holds, the sidecar
/// restarting just then, a defect nobody foresaw) is logged, and the work goes on: a loop that died would leave a daemon
/// that looks fine and does nothing.
/// </summary>
internal static partial class LongRunning
{
    /// <summary>Runs <paramref name="round"/> again and again until <paramref name="cancellationToken"/> ends it.</summary>
    /// <param name="what">What it does, for the log.</param>
    /// <param name="round">One round. Returns how long to wait before the next.</param>
    /// <param name="afterFailure">How long to wait after a round that failed.</param>
    /// <param name="clock">The clock the waits go by.</param>
    /// <param name="logger">Where failures go.</param>
    /// <param name="cancellationToken">Ends the rounds; the returned task then completes normally.</param>
    public static async Task RepeatAsync(string what, Func<CancellationToken, Task<TimeSpan>> round, TimeSpan afterFailure, TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan wait = afterFailure;
            await TryAsync(what, async () => wait = await round(cancellationToken).ConfigureAwait(false), logger, cancellationToken).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested && wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, clock, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>
    /// Hands every one of <paramref name="items"/> to <paramref name="handle"/>, in order, until they end or
    /// <paramref name="cancellationToken"/> does.
    /// </summary>
    public static async Task FollowAsync<T>(string what, IAsyncEnumerable<T> items, Func<T, Task> handle, ILogger logger, CancellationToken cancellationToken)
    {
        await TryAsync(what, async () =>
        {
            await foreach (T item in items.ConfigureAwait(false))
            {
                await TryAsync(what, () => handle(item), logger, cancellationToken).ConfigureAwait(false);
            }
        }, logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs one <paramref name="step"/> whose failure must not stop the steps after it. Returns whether it succeeded;
    /// <see langword="false"/> too when <paramref name="cancellationToken"/> ended it.
    /// </summary>
    public static async Task<bool> TryAsync(string what, Func<Task> step, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await step().ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Locked or stopping: whatever broke off because of it is no failure.
            return false;
        }
        catch (Exception e)
        {
            // A cancellation nobody asked for (a call's own time limit) is a failure like any other.
            LogFailed(logger, what, e);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A failure in the daemon's work ({What}); it goes on.")]
    private static partial void LogFailed(ILogger logger, string what, Exception exception);
}
