// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;

namespace BitBook.Daemon.Box;

/// <summary>How a box keeps its places running.</summary>
/// <param name="FirstWait">The wait before a daemon that ended is started again.</param>
/// <param name="LongestWait">The most it waits, after several in a row.</param>
/// <param name="Steady">A daemon that ran this long counts as well again: the next wait is the first one.</param>
/// <param name="Patience">How long a daemon may take to stop before it's ended.</param>
internal sealed record BoxTimings(TimeSpan FirstWait, TimeSpan LongestWait, TimeSpan Steady, TimeSpan Patience)
{
    /// <summary>The defaults.</summary>
    public static BoxTimings Default { get; } = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(20));
}

/// <summary>
/// Keeps one place's daemon running until stopped: started again when it ends, sooner after a long run and later when it
/// keeps ending, so one broken place costs the others nothing.
/// </summary>
internal sealed partial class PlaceKeeper : IAsyncDisposable
{
    private readonly string _name;
    private readonly string _folder;
    private readonly IPlaceLauncher _launcher;
    private readonly BoxTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _running;
    private int _restarts;

    /// <summary>Starts keeping the place <paramref name="name"/> in <paramref name="folder"/>.</summary>
    public PlaceKeeper(string name, string folder, IPlaceLauncher launcher, BoxTimings timings, TimeProvider clock, ILogger logger)
    {
        (_name, _folder, _launcher, _timings, _clock, _logger) = (name, folder, launcher, timings, clock, logger);
        _loop = Task.Run(KeepAsync);
    }

    /// <summary>Whether its daemon runs now.</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>How many times it was started again.</summary>
    public int Restarts => Volatile.Read(ref _restarts);

    /// <summary>Stops the daemon, and waits until it has ended.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stop.Dispose();
    }

    private async Task KeepAsync()
    {
        CancellationToken stop = _stop.Token;
        TimeSpan wait = _timings.FirstWait;
        while (!stop.IsCancellationRequested)
        {
            long started = _clock.GetTimestamp();
            try
            {
                using IPlaceProcess process = _launcher.Start(_folder, line => LogLine(_logger, _name, line));
                Volatile.Write(ref _running, 1);
                LogStarted(_logger, _name, process.Id);
                await process.Exited.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (stop.IsCancellationRequested)
                {
                    await process.StopAsync(_timings.Patience).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
            {
                LogNotStarted(_logger, _name, e);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }

            wait = _clock.GetElapsedTime(started) >= _timings.Steady ? _timings.FirstWait : wait;
            LogEnded(_logger, _name, wait.TotalSeconds);
            await Task.Delay(wait, _clock, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, _timings.LongestWait.Ticks));
            Interlocked.Increment(ref _restarts);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[{Place}] {Line}")]
    private static partial void LogLine(ILogger logger, string place, string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "The daemon of {Place} runs as process {Id}.")]
    private static partial void LogStarted(ILogger logger, string place, int id);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daemon of {Place} couldn't be started.")]
    private static partial void LogNotStarted(ILogger logger, string place, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The daemon of {Place} ended. It's started again in {Seconds} s.")]
    private static partial void LogEnded(ILogger logger, string place, double seconds);
}
