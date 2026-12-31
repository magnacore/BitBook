// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>The daemon's rounds and event streams go on after a failure, and end quietly when told to (TODO 5.27).</summary>
public sealed class LongRunningTests
{
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task RoundsGoOnAfterAnyFailureAndEndWhenCancelled()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int round = 0;
        await LongRunning.RepeatAsync("a test", async _ =>
        {
            await Task.Yield();
            round++;
            if (round == 6)
            {
                await stop.CancelAsync();
            }

            return round switch
            {
                1 => throw new IOException("held by another program"),
                2 => throw new OperationCanceledException("a call's own time limit"),
                3 => throw new TimeoutException(),
                4 => throw new FormatException("nobody foresaw this"),
                6 => throw new OperationCanceledException(stop.Token),
                _ => Moment,
            };
        }, Moment, TimeProvider.System, NullLogger.Instance, stop.Token);
        Assert.Equal(6, round);
    }

    [Fact]
    public async Task AFailedRoundWaitsItsOwnTime()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        DateTime failed = default;
        TimeSpan waited = default;
        await LongRunning.RepeatAsync("a test", async _ =>
        {
            if (failed == default)
            {
                failed = DateTime.UtcNow;
                throw new IOException();
            }

            waited = DateTime.UtcNow - failed;
            await stop.CancelAsync();
            return Moment;
        }, TimeSpan.FromMilliseconds(200), TimeProvider.System, NullLogger.Instance, stop.Token);
        Assert.InRange(waited.TotalMilliseconds, 150, 10_000);
    }

    [Fact]
    public async Task ALongWaitEndsAtOnceWhenCancelled()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        TaskCompletionSource waiting = new();
        Task rounds = LongRunning.RepeatAsync("a test", _ =>
        {
            waiting.SetResult();
            return Task.FromResult(TimeSpan.FromHours(1));
        }, Moment, TimeProvider.System, NullLogger.Instance, stop.Token);
        await waiting.Task;
        await stop.CancelAsync();
        await rounds.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EventsAreFollowedPastTheOneThatFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Channel<int> events = Channel.CreateUnbounded<int>();
        List<int> handled = [];
        for (int i = 1; i <= 4; i++)
        {
            await events.Writer.WriteAsync(i, ct);
        }

        events.Writer.Complete();
        await LongRunning.FollowAsync("a test", events.Reader.ReadAllAsync(ct), item =>
        {
            if (item % 2 == 0)
            {
                throw new InvalidOperationException();
            }

            handled.Add(item);
            return Task.CompletedTask;
        }, NullLogger.Instance, ct);
        Assert.Equal([1, 3], handled);
    }

    [Fact]
    public async Task AStepSaysWhetherItSucceeded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.True(await LongRunning.TryAsync("a test", () => Task.CompletedTask, NullLogger.Instance, ct));
        Assert.False(await LongRunning.TryAsync("a test", () => throw new IOException(), NullLogger.Instance, ct));
        Assert.False(await LongRunning.TryAsync("a test", () => throw new OperationCanceledException(), NullLogger.Instance, new CancellationToken(canceled: true)));
    }
}
