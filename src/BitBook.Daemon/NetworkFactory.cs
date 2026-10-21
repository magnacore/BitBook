// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Net;
using BitBook.Net.Sidecar;

namespace BitBook.Daemon;

/// <summary>Creates the network for an unlocked device (strategy: the real sidecar, or an in-memory network in tests).</summary>
public interface INetworkFactory
{
    /// <summary>A network for the device whose endpoint seed this is. The caller starts and disposes it.</summary>
    public INetworkTransport Create(ReadOnlySpan<byte> endpointSeed);
}

/// <summary>The real network: the supervised <c>bitbook-net</c> sidecar (TODO 2.3).</summary>
/// <param name="options">Where the folder, runtime directory and sidecar binary are.</param>
/// <param name="loggers">Logging.</param>
public sealed class SidecarNetworkFactory(DaemonOptions options, ILoggerFactory loggers) : INetworkFactory
{
    /// <inheritdoc />
    public INetworkTransport Create(ReadOnlySpan<byte> endpointSeed)
    {
        string local = Path.Combine(options.Folder, ".local");
        SidecarLaunchOptions launch = new(options.SidecarBinary, Path.GetDirectoryName(options.SocketPath)!, Path.Combine(local, "blobs"), Path.Combine(local, "staging"), options.Folder);
        ProcessSidecarLauncher launcher = new(launch, endpointSeed.ToArray());
        return new SidecarTransport(launcher, loggers.CreateLogger<SidecarTransport>(), ownsLauncher: true);
    }
}
