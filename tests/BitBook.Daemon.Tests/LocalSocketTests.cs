// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using BitBook.Contracts;

namespace BitBook.Daemon.Tests;

/// <summary>The local endpoints of BitBook's processes: a Unix socket, or on Windows a named pipe (TODO 2.2b, 2.4b).</summary>
public sealed class LocalSocketTests
{
    [Fact]
    public async Task AnEndpointListensOnlyOnceItsServerDoes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string folder = TestHost.NewScratch();
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "x.sock");
        try
        {
            Assert.False(await LocalSocket.IsListeningAsync(path, ct));
            using IDisposable server = Listen(path);
            Assert.True(await LocalSocket.IsListeningAsync(path, ct));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A server's socket file is there from its bind, and it accepts only from its listen (TODO 5.30): on a busy machine the
    /// first call to the sidecar could fall in between and be refused, and the unlock failed with it.
    /// </summary>
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task ASocketThatDoesntAcceptYetIsntListening()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Pipes have no such moment.");
        CancellationToken ct = TestContext.Current.CancellationToken;
        string folder = TestHost.NewScratch();
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "x.sock");
        try
        {
            using Socket server = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(path));
            Assert.True(File.Exists(path));
            Assert.False(await LocalSocket.IsListeningAsync(path, ct));
            server.Listen();
            Assert.True(await LocalSocket.IsListeningAsync(path, ct));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ConnectingWhereNothingListensIsRefusedSoon()
    {
        // The CLI and the app tell "no daemon runs" from the refusal: a connection that waited for ever would hang them.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(TestHost.NewScratch(), "nobody.sock");
        await Assert.ThrowsAnyAsync<SocketException>(async () => await LocalSocket.ConnectAsync(path, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct));
    }

    [Fact]
    public async Task APipeThatDoesntExistIsRefusedAsAMissingSocketIs()
    {
        // The Windows half, on every platform: .NET waits for ever for a pipe unless it's given a limit.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = LocalSocket.PipeName(Path.Combine(TestHost.NewScratch(), "nobody.sock"));
        SocketException refused = await Assert.ThrowsAsync<SocketException>(async () =>
            await LocalSocket.ConnectPipeAsync(name, TimeSpan.FromMilliseconds(100), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), ct));
        Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
    }

    [Fact]
    public async Task GivingUpOnAPipeIsACancellationNotARefusal()
    {
        using CancellationTokenSource gaveUp = new(TimeSpan.FromMilliseconds(100));
        string name = LocalSocket.PipeName(Path.Combine(TestHost.NewScratch(), "nobody.sock"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await LocalSocket.ConnectPipeAsync(name, TimeSpan.FromSeconds(20), gaveUp.Token));
    }

    /// <summary>
    /// Waiting for a pipe leaves the threads to others (TODO 5.31): .NET's own wait holds one of the pool's for as long as it
    /// lasts, and a few of those at once kept everything else in the process waiting for seconds on a small machine.
    /// </summary>
    [Fact]
    public async Task WaitingForAPipeHoldsNoThread()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = LocalSocket.PipeName(Path.Combine(TestHost.NewScratch(), "nobody.sock"));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<Task> waiting = [.. Enumerable.Range(0, 200).Select(i => LocalSocket.ConnectPipeAsync($"{name}-{i}", TimeSpan.FromSeconds(30), stop.Token).AsTask())];

        // Waits that hold threads keep most of the others queued behind them until the pool has grown to 200.
        Stopwatch since = Stopwatch.StartNew();
        while (ThreadPool.PendingWorkItemCount >= 100 && since.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(20, ct);
        }

        long queued = ThreadPool.PendingWorkItemCount;
        Assert.DoesNotContain(waiting, w => w.IsCompleted);
        await stop.CancelAsync();
        await Task.WhenAll(waiting).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Assert.True(queued < 100, $"{queued} things wait for a thread");
    }

    /// <summary>A server on this platform's kind of endpoint.</summary>
    private static IDisposable Listen(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new NamedPipeServerStream(LocalSocket.PipeName(path), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen();
        return socket;
    }
}
