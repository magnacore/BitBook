// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>Work that many ask for at once (TODO 5.43): once at a time, and never more than one run waiting.</summary>
public sealed class SharedRunsTests
{
    [Fact]
    public async Task AFloodOfReasonsMakesTwoRunsAndEveryoneGetsOneThatBeganAfterTheyAsked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedRuns runs = new();
        TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int began = 0;
        async Task<bool> WorkAsync()
        {
            Interlocked.Increment(ref began);
            first.TrySetResult();
            await open.Task;
            return true;
        }

        Task<bool> running = runs.RunAsync("friend", WorkAsync);
        await first.Task.WaitAsync(ct);
        Task<bool>[] flood = [.. Enumerable.Range(0, 1000).Select(_ => runs.RunAsync("friend", WorkAsync))];
        Task<bool> other = runs.RunAsync("another", () => Task.FromResult(true));
        Assert.True(await other.WaitAsync(TimeSpan.FromSeconds(10), ct), "other work doesn't wait");
        Assert.Equal(1, began);
        Assert.DoesNotContain(running, flood);

        open.SetResult();
        await Task.WhenAll(flood).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(2, began);
        await runs.IdleAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(await runs.RunAsync("friend", WorkAsync).WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(3, began);
    }

    [Fact]
    public async Task AFailedRunDoesntStopTheNext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedRuns runs = new();
        TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> failing = runs.RunAsync("friend", async () =>
        {
            await open.Task;
            throw new InvalidOperationException("broken");
        });
        Task<bool> next = runs.RunAsync("friend", () => Task.FromResult(true));
        Task done = runs.WhenDoneAsync("fri");
        open.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10), ct));
        await done.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task AGateLetsOneThroughPerKeyAndEmptiesAfterAStop()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Gates<string> gates = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IDisposable alice = await gates.EnterAsync("alice", stop.Token);
        using (await gates.EnterAsync("bob", stop.Token).WaitAsync(TimeSpan.FromSeconds(10), ct))
        {
        }

        Task<IDisposable> second = gates.EnterAsync("alice", stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gates.EnterAsync("bob", stop.Token));
        Task empty = gates.EmptyAsync();
        Assert.False(empty.IsCompleted);
        alice.Dispose();
        alice.Dispose(); // opens the gate once, however often it's called
        await empty.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }
}
