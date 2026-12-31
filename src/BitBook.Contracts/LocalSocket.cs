// SPDX-License-Identifier: GPL-3.0-or-later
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
    /// <summary>The named pipe that stands for <paramref name="socketPath"/> on Windows: <c>bitbook-&lt;hash&gt;</c>.</summary>
    /// <remarks>A hash of the full path: the same path always gives the same pipe, and different folders different ones.</remarks>
    public static string PipeName(string socketPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        string full = Path.GetFullPath(socketPath);
        return "bitbook-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..24];
    }

    /// <summary>
    /// Whether a server listens at <paramref name="socketPath"/> yet: its socket file is there, or on Windows, where a
    /// pipe has no file, a connection to it opens within a moment.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">On Windows, the pipe belongs to another user.</exception>
    public static async ValueTask<bool> IsListeningAsync(string socketPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        if (!OperatingSystem.IsWindows())
        {
            return File.Exists(socketPath);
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
    }

    /// <summary>
    /// Connects to the endpoint at <paramref name="socketPath"/>: its Unix socket, or on Windows its named pipe, which
    /// must belong to the current user (so another user's program can't pose as BitBook's).
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        if (OperatingSystem.IsWindows())
        {
            NamedPipeClientStream pipe = new(".", PipeName(socketPath), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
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
}
