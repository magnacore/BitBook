// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Net.InMemory;
using BitBook.Net.Sidecar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Net.Tests;

/// <summary>
/// Scratch folders under the git-ignored <c>tests/.run/</c>, with short paths: a sidecar's socket lives in one, and a Unix
/// socket path has at most 103 bytes, which a folder under the test output can pass on a machine with a longer checkout
/// path (GitHub's runners: <c>/home/runner/work/BitBook/BitBook</c>).
/// </summary>
internal static class Scratch
{
    /// <summary>A new scratch folder's path (not created yet).</summary>
    public static string New()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BitBook.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? AppContext.BaseDirectory, "tests", ".run", Guid.NewGuid().ToString("N")[..8]);
    }
}

/// <summary>The transport contract against the in-memory fake.</summary>
public sealed class InMemoryTransportContractTests : TransportContractTests
{
    private readonly InMemoryNetwork _network = new();

    protected override async Task<TestNode> CreateNodeAsync(string name, CancellationToken cancellationToken)
    {
        string root = Path.Combine(Directory, name);
        InMemoryTransport transport = _network.CreateTransport(Path.Combine(root, "BitBook"), Path.Combine(root, "staging"));
        await transport.StartAsync(NetworkOptions.LoopbackOnly, cancellationToken);
        return new TestNode(transport, Path.Combine(root, "BitBook"));
    }
}

/// <summary>The transport contract against the real <c>bitbook-net</c> binary, supervised.</summary>
public sealed class SidecarTransportContractTests : TransportContractTests
{
    private readonly List<ProcessSidecarLauncher> _launchers = [];

    protected override async Task<TestNode> CreateNodeAsync(string name, CancellationToken cancellationToken)
    {
        (SidecarTransport transport, string folder, ProcessSidecarLauncher launcher) = await SidecarBinary.StartAsync(Directory, name, cancellationToken);
        _launchers.Add(launcher);
        return new TestNode(transport, folder);
    }

    protected override ValueTask DisposeExtraAsync()
    {
        foreach (ProcessSidecarLauncher launcher in _launchers)
        {
            launcher.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Finds and starts the sidecar built by <c>cargo build</c> (<c>./build.sh dotnet</c> builds it first).</summary>
internal static class SidecarBinary
{
    public static string Path
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("BITBOOK_NET_BIN");
            if (!string.IsNullOrEmpty(env))
            {
                return env;
            }

            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(System.IO.Path.Combine(dir.FullName, "BitBook.slnx")))
            {
                dir = dir.Parent;
            }

            string binary = System.IO.Path.Combine(dir?.FullName ?? ".", "native", "bitbook-net", "target", "debug", OperatingSystem.IsWindows() ? "bitbook-net.exe" : "bitbook-net");
            return File.Exists(binary)
                ? binary
                : throw new InvalidOperationException($"The sidecar binary is missing at {binary}: run `cargo build --manifest-path native/bitbook-net/Cargo.toml --locked` (./build.sh dotnet does).");
        }
    }

    public static async Task<(SidecarTransport Transport, string Folder, ProcessSidecarLauncher Launcher)> StartAsync(
        string directory, string name, CancellationToken cancellationToken, SupervisorOptions? supervisor = null, ILogger<SidecarTransport>? logger = null)
    {
        string root = System.IO.Path.Combine(directory, name);
        string folder = System.IO.Path.Combine(root, "BitBook");
        System.IO.Directory.CreateDirectory(folder);
        SidecarLaunchOptions options = new(Path, System.IO.Path.Combine(root, "r"), System.IO.Path.Combine(root, "blobs"), System.IO.Path.Combine(root, "staging"), folder);
        ProcessSidecarLauncher launcher = new(options, RandomNumberGenerator.GetBytes(32));
        SidecarTransport transport = new(launcher, logger ?? NullLogger<SidecarTransport>.Instance, supervisor);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, cancellationToken);
        return (transport, folder, launcher);
    }
}
