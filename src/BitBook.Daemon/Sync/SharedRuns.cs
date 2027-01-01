// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Sync;

/// <summary>
/// Work many may ask for at once, named by a key (asking one friend for news): it runs once at a time, and whoever asks
/// while it runs shares the next run, which starts when this one ends. So everyone who asked gets a run that began after
/// they asked, and a flood of reasons to run (a friend who connects again and again, THREAT_MODEL A7) makes two runs at most.
/// Thread-safe.
/// </summary>
internal sealed class SharedRuns
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Task<bool> Now, Task<bool>? Next)> _runs = new(StringComparer.Ordinal);

    /// <summary>Runs <paramref name="work"/>, or joins the run that's next. Returns what that run returns.</summary>
    /// <param name="key">What the work is.</param>
    /// <param name="work">The work. It handles its own failures and ends itself when it's no longer wanted.</param>
    public Task<bool> RunAsync(string key, Func<Task<bool>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_lock)
        {
            if (!_runs.TryGetValue(key, out (Task<bool> Now, Task<bool>? Next) runs))
            {
                Task<bool> now = Task.Run(() => WorkAsync(key, null, work));
                _runs[key] = (now, null);
                return now;
            }

            if (runs.Next is { } next)
            {
                return next;
            }

            next = Task.Run(() => WorkAsync(key, runs.Now, work));
            _runs[key] = (runs.Now, next);
            return next;
        }
    }

    /// <summary>Waits for what runs now, or is next, of the work whose key starts with <paramref name="prefix"/>.</summary>
    public Task WhenDoneAsync(string prefix)
    {
        lock (_lock)
        {
            return Task.WhenAll([.. _runs.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(r => r.Value.Next ?? r.Value.Now)]);
        }
    }

    /// <summary>Waits until nothing runs any more. Nobody may ask for new work meanwhile.</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_lock)
            {
                running = [.. _runs.Values.Select(r => r.Next ?? r.Now)];
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<bool> WorkAsync(string key, Task<bool>? before, Func<Task<bool>> work)
    {
        if (before is not null)
        {
            await ((Task)before).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (_runs[key].Next is { } next)
                {
                    _runs[key] = (next, null);
                }
                else
                {
                    _runs.Remove(key);
                }
            }
        }
    }
}
