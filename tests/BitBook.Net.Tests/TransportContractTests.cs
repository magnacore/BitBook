// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Records;

namespace BitBook.Net.Tests;

/// <summary>A device under test: its transport and its folder.</summary>
/// <param name="Transport">The transport.</param>
/// <param name="Folder">Its BitBook folder.</param>
public sealed record TestNode(INetworkTransport Transport, string Folder);

/// <summary>
/// The rules every <see cref="INetworkTransport"/> must follow, run against the real sidecar and the in-memory fake
/// alike, so the fake the sync tests rely on can't drift from the real thing.
/// </summary>
public abstract class TransportContractTests : IAsyncLifetime
{
    private readonly List<TestNode> _nodes = [];

    /// <summary>A scratch directory for this test, under the test output (never /tmp).</summary>
    protected string Directory { get; } = Scratch.New();

    public ValueTask InitializeAsync()
    {
        System.IO.Directory.CreateDirectory(Directory);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (TestNode node in _nodes)
        {
            await node.Transport.DisposeAsync();
        }

        await DisposeExtraAsync();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // A sidecar may still be releasing a file; the next build cleans the output folder anyway.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task FriendsExchangeMessagesAndStrangersAreMarked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TestNode alice = await NodeAsync("a");
        TestNode bob = await NodeAsync("b");
        TestNode carol = await NodeAsync("c");
        await BefriendAsync(alice, bob);
        ConcurrentQueue<IncomingRequest> seen = new();
        bob.Transport.SetRequestHandler((request, _) =>
        {
            seen.Enqueue(request);
            return Task.FromResult<byte[]?>("{\"type\":\"OK\"}"u8.ToArray());
        });

        byte[] reply = await alice.Transport.RequestAsync(bob.Transport.LocalEndpoint, "{\"type\":\"HEADS_QUERY\"}"u8.ToArray(), null, TimeSpan.FromSeconds(20), ct);
        Assert.Equal("{\"type\":\"OK\"}"u8.ToArray(), reply);
        Assert.True(seen.TryDequeue(out IncomingRequest? fromAlice));
        Assert.Equal((alice.Transport.LocalEndpoint, false), (fromAlice.From, fromAlice.FromStranger));

        // Carol isn't Bob's friend: her message arrives marked, with the hints she'd get from an invite.
        NetworkAddresses bobAddresses = await bob.Transport.GetAddressesAsync(ct);
        await carol.Transport.RequestAsync(bob.Transport.LocalEndpoint, "{\"type\":\"FRIEND_REQUEST\"}"u8.ToArray(), new AddressHints(bobAddresses.Direct, bobAddresses.Relay), TimeSpan.FromSeconds(20), ct);
        Assert.True(seen.TryDequeue(out IncomingRequest? fromCarol));
        Assert.True(fromCarol.FromStranger);

        // A handler that gives no reply closes the stream: the caller sees the peer as unavailable.
        bob.Transport.SetRequestHandler((_, _) => Task.FromResult<byte[]?>(null));
        NetworkException closed = await Assert.ThrowsAsync<NetworkException>(() => alice.Transport.RequestAsync(bob.Transport.LocalEndpoint, "{}"u8.ToArray(), null, TimeSpan.FromSeconds(20), ct));
        Assert.Equal(NetworkErrorKind.Unavailable, closed.Kind);
    }

    [Fact]
    public async Task BlobsFlowOnlyThroughFeedGrantsAndArePlacedSafely()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TestNode alice = await NodeAsync("a");
        TestNode bob = await NodeAsync("b");
        await BefriendAsync(alice, bob);
        byte[] content = [.. Enumerable.Range(0, 50_000).Select(i => (byte)(i % 251))];
        string original = Path.Combine(alice.Folder, "feeds", "main", "media", "photo.jpg");
        await File.WriteAllBytesAsync(original, content, ct);
        Key32 feed = new(Enumerable.Repeat((byte)42, 32).ToArray());

        AddedBlob added = await alice.Transport.AddFileAsync(original, feed, ct);
        Assert.Equal(Hashing.Blake3(content), added.Hash);
        Assert.Equal(added.Hash, added.FileHash);
        Assert.Equal(content.Length, added.Size);

        string target = Path.Combine(bob.Folder, "feeds", "main", "media", "photo.jpg");
        FetchRequest fetch = new(added.Hash, BlobKind.Raw, [alice.Transport.LocalEndpoint], target, content.Length);
        NetworkException denied = await Assert.ThrowsAsync<NetworkException>(() => bob.Transport.FetchAsync(fetch, null, ct));
        Assert.Equal(NetworkErrorKind.NotFound, denied.Kind);
        Assert.False(File.Exists(target));

        // Control: once the feed is granted, the same fetch succeeds.
        await alice.Transport.SetFeedAccessAsync(feed, [bob.Transport.LocalEndpoint], ct);
        FetchResult done = await bob.Transport.FetchAsync(fetch, null, ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(target, ct));
        Assert.Equal(content.Length, done.Size);

        Assert.Equal(NetworkErrorKind.AlreadyExists, (await Assert.ThrowsAsync<NetworkException>(() => bob.Transport.FetchAsync(fetch, null, ct))).Kind);
        string outside = Path.Combine(Directory, "outside.jpg");
        Assert.Equal(NetworkErrorKind.InvalidArgument, (await Assert.ThrowsAsync<NetworkException>(() => bob.Transport.FetchAsync(fetch with { Destination = outside }, null, ct))).Kind);
        Assert.False(File.Exists(outside));

        // The file's directory must exist: the transport makes no directories in the folder (the daemon does).
        string unmade = Path.Combine(bob.Folder, "feeds", "main", "media", "2026", "photo.jpg");
        Assert.Equal(NetworkErrorKind.InvalidArgument, (await Assert.ThrowsAsync<NetworkException>(() => bob.Transport.FetchAsync(fetch with { Destination = unmade }, null, ct))).Kind);
        Assert.False(System.IO.Directory.Exists(Path.GetDirectoryName(unmade)));
        Assert.Equal(NetworkErrorKind.TooLarge, (await Assert.ThrowsAsync<NetworkException>(() => bob.Transport.FetchBytesAsync(added.Hash, [alice.Transport.LocalEndpoint], 100, ct))).Kind);
        Assert.Equal(content, await bob.Transport.FetchBytesAsync(added.Hash, [alice.Transport.LocalEndpoint], content.Length, ct));

        // Both keep it, and say so, until they're told to drop it. The files stay.
        Assert.Equal([added.Hash], await alice.Transport.ListBlobsAsync(ct));
        Assert.Equal([added.Hash], await bob.Transport.ListBlobsAsync(ct));
        await bob.Transport.DropAsync([added.Hash], ct);
        Assert.Empty(await bob.Transport.ListBlobsAsync(ct));
        Assert.Equal(content, await File.ReadAllBytesAsync(fetch.Destination, ct));
    }

    [Fact]
    public async Task GossipReachesFriendsButNotStrangers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TestNode alice = await NodeAsync("a");
        TestNode bob = await NodeAsync("b");
        TestNode carol = await NodeAsync("c");
        await BefriendAsync(alice, bob);
        await carol.Transport.AddAddressHintsAsync(alice.Transport.LocalEndpoint, await HintsAsync(alice, ct), ct);
        using EventLog aliceEvents = new(alice.Transport);
        using EventLog bobEvents = new(bob.Transport);
        using EventLog carolEvents = new(carol.Transport);

        Key32 topic = new(Enumerable.Repeat((byte)9, 32).ToArray());
        await bob.Transport.JoinTopicAsync(topic, [alice.Transport.LocalEndpoint], ct);
        await carol.Transport.JoinTopicAsync(topic, [alice.Transport.LocalEndpoint], ct);
        await alice.Transport.JoinTopicAsync(topic, [bob.Transport.LocalEndpoint], ct);
        Assert.Equal(NetworkErrorKind.TooLarge, (await Assert.ThrowsAsync<NetworkException>(() => alice.Transport.BroadcastAsync(topic, new byte[4097], ct))).Kind);

        byte[] announce = "{\"type\":\"HEAD_ANNOUNCE\"}"u8.ToArray();
        bool received = await RepeatUntilAsync(() => alice.Transport.BroadcastAsync(topic, announce, ct), () => bobEvents.Any<GossipReceived>(g => g.TopicId == topic && g.Message.Span.SequenceEqual(announce)), ct);
        Assert.True(received, "bob, a friend, receives the announcement");
        Assert.True(bobEvents.Any<PeerConnected>(p => p.Endpoint == alice.Transport.LocalEndpoint));
        Assert.False(carolEvents.Any<GossipReceived>(_ => true), "carol isn't a friend: gossip never reaches her");

        // Each side hears of the other as its neighbour in the topic: only then does an announcement reach it (TODO 5.46).
        Assert.True(await WaitAsync(() => bobEvents.Any<GossipNeighbor>(n => n.Up && n.TopicId == topic && n.Endpoint == alice.Transport.LocalEndpoint), ct));
        Assert.True(await WaitAsync(() => aliceEvents.Any<GossipNeighbor>(n => n.Up && n.TopicId == topic && n.Endpoint == bob.Transport.LocalEndpoint), ct));
        Assert.False(carolEvents.Any<GossipNeighbor>(_ => true));
    }

    [Fact]
    public async Task UnfriendingClosesOpenConnections()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TestNode alice = await NodeAsync("a");
        TestNode bob = await NodeAsync("b");
        await BefriendAsync(alice, bob);
        bob.Transport.SetRequestHandler((_, _) => Task.FromResult<byte[]?>("{}"u8.ToArray()));
        using EventLog aliceEvents = new(alice.Transport);
        await alice.Transport.RequestAsync(bob.Transport.LocalEndpoint, "{}"u8.ToArray(), null, TimeSpan.FromSeconds(20), ct);
        Assert.True(await WaitAsync(() => aliceEvents.Any<PeerConnected>(p => p.Endpoint == bob.Transport.LocalEndpoint), ct));

        await alice.Transport.SetPeersAsync([], ct);
        Assert.True(await WaitAsync(() => aliceEvents.Any<PeerDisconnected>(p => p.Endpoint == bob.Transport.LocalEndpoint), ct));
    }

    [Fact]
    public async Task DirectAddressesAreIpAndPort()
    {
        TestNode node = await NodeAsync("a");
        NetworkAddresses addresses = await node.Transport.GetAddressesAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(addresses.Direct);
        Assert.All(addresses.Direct, a => Assert.True(System.Net.IPEndPoint.TryParse(a, out System.Net.IPEndPoint? ip) && ip.Port != 0 && ip.ToString() == a, a));
    }

    [Fact]
    public async Task ADisposedTransportRefusesCalls()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TestNode node = await NodeAsync("a");
        await node.Transport.DisposeAsync();
        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => node.Transport.GetAddressesAsync(ct));
        Assert.Equal(NetworkErrorKind.NotRunning, error.Kind);
    }

    /// <summary>Creates and starts a device.</summary>
    protected abstract Task<TestNode> CreateNodeAsync(string name, CancellationToken cancellationToken);

    /// <summary>Releases what <see cref="CreateNodeAsync"/> made besides the transports.</summary>
    protected virtual ValueTask DisposeExtraAsync()
    {
        return ValueTask.CompletedTask;
    }

    /// <summary>A started device whose folder has <c>feeds/main/media/</c>.</summary>
    protected async Task<TestNode> NodeAsync(string name)
    {
        TestNode node = await CreateNodeAsync(name, TestContext.Current.CancellationToken);
        System.IO.Directory.CreateDirectory(Path.Combine(node.Folder, "feeds", "main", "media"));
        _nodes.Add(node);
        return node;
    }

    /// <summary>Makes two devices friends: each knows the other's addresses and lists it as a peer.</summary>
    protected static async Task BefriendAsync(TestNode a, TestNode b)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await a.Transport.AddAddressHintsAsync(b.Transport.LocalEndpoint, await HintsAsync(b, ct), ct);
        await b.Transport.AddAddressHintsAsync(a.Transport.LocalEndpoint, await HintsAsync(a, ct), ct);
        await a.Transport.SetPeersAsync([new Peer(b.Transport.LocalEndpoint, PeerKind.Peer)], ct);
        await b.Transport.SetPeersAsync([new Peer(a.Transport.LocalEndpoint, PeerKind.Peer)], ct);
    }

    private static async Task<AddressHints> HintsAsync(TestNode node, CancellationToken ct)
    {
        NetworkAddresses addresses = await node.Transport.GetAddressesAsync(ct);
        return new AddressHints(addresses.Direct, addresses.Relay);
    }

    private static async Task<bool> RepeatUntilAsync(Func<Task> action, Func<bool> done, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            // Gossip is best effort: repeat until it arrives (anti-entropy covers real losses, SPEC §9.4).
            await action();
            if (await WaitAsync(done, ct, TimeSpan.FromMilliseconds(500)))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> WaitAsync(Func<bool> done, CancellationToken ct, TimeSpan? within = null)
    {
        DateTime deadline = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(10));
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(25, ct);
        }

        return true;
    }
}

/// <summary>Collects a transport's events in the background.</summary>
public sealed class EventLog : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<NetworkEvent> _events = new();

    public EventLog(INetworkTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        IAsyncEnumerable<NetworkEvent> subscription = transport.SubscribeAsync(_stop.Token);
        Task.Run(async () =>
        {
            try
            {
                await foreach (NetworkEvent item in subscription)
                {
                    _events.Enqueue(item);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        });
    }

    public bool Any<T>(Func<T, bool> match)
        where T : NetworkEvent
    {
        return _events.OfType<T>().Any(match);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
