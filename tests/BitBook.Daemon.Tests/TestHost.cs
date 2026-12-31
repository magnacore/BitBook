// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Net;
using BitBook.Net.InMemory;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace BitBook.Daemon.Tests;

/// <summary>What the daemon tests share: scratch folders, the in-memory network factory, and a client on the socket.</summary>
internal static class TestHost
{
    /// <summary>
    /// A new scratch directory under the git-ignored <c>tests/.run/</c>, with a short path: a Unix socket path has at
    /// most ~104 bytes.
    /// </summary>
    public static string NewScratch()
    {
        return Path.Combine(RepoRoot(), "tests", ".run", Guid.NewGuid().ToString("N")[..6]);
    }

    /// <summary>The repository root (where <c>BitBook.slnx</c> is).</summary>
    public static string RepoRoot()
    {
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "BitBook.slnx")))
        {
            repo = repo.Parent;
        }

        return repo!.FullName;
    }

    /// <summary>
    /// The sidecar <c>./build.sh</c> builds before the .NET tests. A missing one stops the test here, with the reason:
    /// a daemon without its sidecar only says "Failed" (as on Windows, where the file ends in <c>.exe</c>).
    /// </summary>
    public static string SidecarBinary()
    {
        string binary = Path.Combine(RepoRoot(), "native", "bitbook-net", "target", "debug", OperatingSystem.IsWindows() ? "bitbook-net.exe" : "bitbook-net");
        return File.Exists(binary)
            ? binary
            : throw new InvalidOperationException($"The sidecar binary is missing at {binary}: run `cargo build --manifest-path native/bitbook-net/Cargo.toml --locked` (./build.sh dotnet does).");
    }
}

/// <summary>The in-memory network, with the endpoint the device key derives (as the sidecar would).</summary>
internal sealed class InMemoryNetworkFactory(InMemoryNetwork network, string folder) : INetworkFactory
{
    public INetworkTransport Create(ReadOnlySpan<byte> endpointSeed)
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(endpointSeed);
        return network.CreateTransport(folder, Path.Combine(folder, ".local", "staging"), new EndpointKey(endpoint.PublicKey));
    }
}

/// <summary>A started daemon and a client on its socket.</summary>
internal sealed class RunningDaemon : IAsyncDisposable
{
    private readonly GrpcChannel _channel;
    private bool _disposed;

    public RunningDaemon(WebApplication app)
    {
        App = app;
        Options = app.Services.GetRequiredService<DaemonOptions>();
        Core = app.Services.GetRequiredService<DaemonCore>();
        string socket = Options.SocketPath;
        SocketsHttpHandler handler = new()
        {
            ConnectCallback = (_, token) => Contracts.LocalSocket.ConnectAsync(socket, token),
        };
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
        Client = new Contracts.Daemon.V1.Daemon.DaemonClient(_channel);
    }

    public WebApplication App { get; }

    public DaemonOptions Options { get; }

    public DaemonCore Core { get; }

    public Contracts.Daemon.V1.Daemon.DaemonClient Client { get; }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _channel.Dispose();
        await App.StopAsync();
        // The container disposes the core (stopping the network) and the folder lock.
        await App.DisposeAsync();
    }
}
