// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Pipes;
using System.Net.Sockets;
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
