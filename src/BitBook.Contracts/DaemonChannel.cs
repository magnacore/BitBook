// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Sockets;
using Grpc.Net.Client;

namespace BitBook.Contracts;

/// <summary>
/// A gRPC channel to a folder's daemon over its Unix socket (<c>daemon.proto</c> TRANSPORT): plain HTTP/2, because only
/// the user can open the socket. The CLI and the GUI use it alike.
/// </summary>
public static class DaemonChannel
{
    /// <summary>A channel to the daemon listening on <paramref name="socketPath"/>. Connecting happens on the first call.</summary>
    public static GrpcChannel Create(string socketPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        SocketsHttpHandler handler = new()
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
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
            },
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }

    /// <summary>A channel to the daemon of <paramref name="folder"/>, at its default socket (<see cref="DaemonEndpoint.SocketPath(string)"/>).</summary>
    public static GrpcChannel ForFolder(string folder)
    {
        return Create(DaemonEndpoint.SocketPath(folder));
    }
}
