// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Records;
using BitBook.Net.Sidecar;
using Microsoft.Extensions.Logging;

namespace BitBook.Net.Tests;

/// <summary>The supervisor with the real binary: a killed sidecar comes back with its peers and grants (ADR-0014).</summary>
public sealed class RealRestartTests : IAsyncLifetime
{
    private readonly string _directory = Scratch.New();
    private readonly List<IAsyncDisposable> _cleanup = [];
    private readonly List<ProcessSidecarLauncher> _launchers = [];

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IAsyncDisposable item in _cleanup)
        {
            await item.DisposeAsync();
        }

        foreach (ProcessSidecarLauncher launcher in _launchers)
        {
            launcher.Dispose();
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A sidecar may still be releasing a file; the next build cleans the output folder anyway.
        }
    }

    [Fact]
    public async Task AKilledSidecarComesBackWithItsPeersAndGrants()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SupervisorOptions quick = SupervisorOptions.Default with { InitialBackoff = TimeSpan.FromMilliseconds(100) };
        Said said = new();
        (SidecarTransport alice, string aliceFolder) = await StartAsync("a", quick, ct, said);
        (SidecarTransport bob, string bobFolder) = await StartAsync("b", null, ct);
        await BefriendAsync(alice, bob, ct);

        Directory.CreateDirectory(Path.Combine(aliceFolder, "media"));
        Directory.CreateDirectory(Path.Combine(bobFolder, "media"));
        string photo = Path.Combine(aliceFolder, "media", "p.jpg");
        await File.WriteAllBytesAsync(photo, [1, 2, 3, 4, 5], ct);
        Key32 feed = new(Enumerable.Repeat((byte)4, 32).ToArray());
        AddedBlob added = await alice.AddFileAsync(photo, feed, ct);
        await alice.SetFeedAccessAsync(feed, [bob.LocalEndpoint], ct);
        EndpointKey before = alice.LocalEndpoint;
        NetworkAddresses where = await alice.GetAddressesAsync(ct);

        using EventLog events = new(alice);
        alice.CurrentInstance!.Kill();
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!events.Any<NetworkRestarted>(_ => true) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, ct);
        }

        Assert.True(events.Any<NetworkRestarted>(_ => true), $"the killed sidecar wasn't restarted: {said}");
        Assert.Equal(before, alice.LocalEndpoint);

        // She's where Bob knew her: the new process listens at the same port (TODO 5.34). Her grants and peers came back by
        // replay.
        Assert.NotEqual(0, where.Port);
        NetworkAddresses now = await alice.GetAddressesAsync(ct);
        Assert.Equal(where.Port, now.Port);
        Assert.Equal(where.Direct, now.Direct);
        string target = Path.Combine(bobFolder, "media", "p.jpg");
        // One attempt, no retries: the blob must have survived the kill (the store commits before AddFile returns).
        await bob.FetchAsync(new FetchRequest(added.Hash, BlobKind.Raw, [alice.LocalEndpoint], target, 5), null, ct);
        Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(target, ct));
    }

    /// <summary>What the supervisor logged and when, for the message of a failure.</summary>
    private sealed class Said : ILogger<SidecarTransport>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _lines.Enqueue($"{DateTime.UtcNow:HH:mm:ss.f} {formatter(state, exception)}");
        }

        public override string ToString() => string.Join("; ", _lines);
    }

    private async Task<(SidecarTransport Transport, string Folder)> StartAsync(string name, SupervisorOptions? supervisor, CancellationToken ct, ILogger<SidecarTransport>? logger = null)
    {
        (SidecarTransport transport, string folder, ProcessSidecarLauncher launcher) = await SidecarBinary.StartAsync(_directory, name, ct, supervisor, logger);
        _cleanup.Add(transport);
        _launchers.Add(launcher);
        return (transport, folder);
    }

    private static async Task BefriendAsync(SidecarTransport a, SidecarTransport b, CancellationToken ct)
    {
        await a.AddAddressHintsAsync(b.LocalEndpoint, ToHints(await b.GetAddressesAsync(ct)), ct);
        await b.AddAddressHintsAsync(a.LocalEndpoint, ToHints(await a.GetAddressesAsync(ct)), ct);
        await a.SetPeersAsync([new Peer(b.LocalEndpoint, PeerKind.Peer)], ct);
        await b.SetPeersAsync([new Peer(a.LocalEndpoint, PeerKind.Peer)], ct);
    }

    private static AddressHints ToHints(NetworkAddresses addresses)
    {
        return new AddressHints(addresses.Direct, addresses.Relay);
    }
}
