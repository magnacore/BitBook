// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BitBook.Contracts;

/// <summary>
/// The local endpoints of BitBook's processes (SPEC §11.5): a Unix domain socket in a private directory on Linux and
/// macOS, and on Windows a named pipe only the current user can use (TODO 2.2b, 2.4b). Every endpoint keeps one
/// address, its socket path: on Windows the pipe is named after it (<see cref="PipeName"/>), so the daemon, the CLI,
/// the GUI, the sidecar and plugins agree without knowing the platform.
/// </summary>
public static class LocalSocket
{
    /// <summary>
    /// How long a connection waits for a pipe on Windows: long enough for a busy server to offer its next one, and short
    /// enough to say soon that nothing listens.
    /// </summary>
    private static readonly TimeSpan PipePatience = TimeSpan.FromSeconds(2);

    /// <summary>The longest pause between two tries at a pipe that isn't there yet.</summary>
    private static readonly TimeSpan LongestPause = TimeSpan.FromMilliseconds(50);

    /// <summary>The named pipe that stands for <paramref name="socketPath"/> on Windows: <c>bitbook-&lt;hash&gt;</c>.</summary>
    /// <remarks>A hash of the full path: the same path always gives the same pipe, and different folders different ones.</remarks>
    public static string PipeName(string socketPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        string full = Path.GetFullPath(socketPath);
        return "bitbook-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..24];
    }

    /// <summary>
    /// Whether a server listens at <paramref name="socketPath"/> yet: a connection to it opens within a moment. The socket
    /// file alone doesn't say so: it's there a moment before the server accepts, and after one that crashed.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">On Windows, the pipe belongs to another user.</exception>
    public static async ValueTask<bool> IsListeningAsync(string socketPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        if (!OperatingSystem.IsWindows() && !File.Exists(socketPath))
        {
            return false;
        }

        using CancellationTokenSource soon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        soon.CancelAfter(TimeSpan.FromMilliseconds(200));
        try
        {
            await using Stream probe = await ConnectAsync(socketPath, soon.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Connects to the endpoint at <paramref name="socketPath"/>: its Unix socket, or on Windows its named pipe, which
    /// must belong to the current user (so another user's program can't pose as BitBook's).
    /// </summary>
    /// <exception cref="SocketException">Nothing listens there (on Windows too, after <see cref="PipePatience"/>).</exception>
    public static async ValueTask<Stream> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        if (OperatingSystem.IsWindows())
        {
            return await ConnectPipeAsync(PipeName(socketPath), PipePatience, cancellationToken).ConfigureAwait(false);
        }

        Socket unix = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await unix.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(unix, ownsSocket: true);
        }
        catch
        {
            unix.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects to the named pipe <paramref name="name"/>. One that isn't there within <paramref name="patience"/> is
    /// refused as a missing Unix socket is, so callers needn't know the platform: .NET alone would wait for ever, and hold
    /// a thread of the pool meanwhile. Here each try is over at once, and the pauses between them hold none (TODO 5.31).
    /// </summary>
    internal static async ValueTask<Stream> ConnectPipeAsync(string name, TimeSpan patience, CancellationToken cancellationToken)
    {
        NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            Stopwatch waited = Stopwatch.StartNew();
            TimeSpan pause = TimeSpan.FromMilliseconds(5);
            while (true)
            {
                try
                {
                    await pipe.ConnectAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                    return pipe;
                }
                catch (TimeoutException) when (waited.Elapsed < patience)
                {
                    await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
                    pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
                }
                catch (TimeoutException)
                {
                    throw new SocketException((int)SocketError.ConnectionRefused);
                }
            }
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
