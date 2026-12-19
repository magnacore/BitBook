// SPDX-License-Identifier: GPL-3.0-or-later
using Grpc.Net.Client;

namespace BitBook.Contracts;

/// <summary>
/// A gRPC channel to a folder's daemon over its local endpoint (<c>daemon.proto</c> TRANSPORT, <see cref="LocalSocket"/>: a
/// Unix socket, or a named pipe on Windows): plain HTTP/2, because only the user can open it. The CLI, the GUI and
/// plugins use it alike.
/// </summary>
public static class DaemonChannel
{
    /// <summary>A channel to the daemon listening on <paramref name="socketPath"/>. Connecting happens on the first call.</summary>
    public static GrpcChannel Create(string socketPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        SocketsHttpHandler handler = new()
        {
            ConnectCallback = (_, cancellationToken) => LocalSocket.ConnectAsync(socketPath, cancellationToken),
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }

    /// <summary>A channel to the daemon of <paramref name="folder"/>, at its default socket (<see cref="DaemonEndpoint.SocketPath(string)"/>).</summary>
    public static GrpcChannel ForFolder(string folder)
    {
        return Create(DaemonEndpoint.SocketPath(folder));
    }
}
