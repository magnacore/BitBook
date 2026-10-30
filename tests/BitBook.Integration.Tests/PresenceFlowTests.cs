// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>Presence (SPEC §10.3, TODO 2.11): where each device can be reached, shared with friends only.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class PresenceFlowTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync()
    {
        return _world.InitializeAsync();
    }

    public ValueTask DisposeAsync()
    {
        return _world.DisposeAsync();
    }

    [Fact]
    public async Task AFriendLearnsWhereToReachTheDevice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        NetworkAddresses aliceAddresses = await alice.Core.Network!.GetAddressesAsync(ct);

        PresenceDocument? presence = null;
        await World.EventuallyAsync(() => Task.FromResult((presence = ReadPresence(bob, bobStatus, aliceStatus)) is not null), ct);
        Assert.Equal(aliceAddresses.Direct, presence!.Addresses);
        Assert.Equal(aliceEndpoint, presence.Endpoint);
        InMemoryTransport bobNet = (InMemoryTransport)bob.Core.Network!;
        await World.EventuallyAsync(() => Task.FromResult(bobNet.Hints.TryGetValue(aliceEndpoint, out AddressHints? hints) && hints.Direct.SequenceEqual(aliceAddresses.Direct)), ct);
    }

    [Fact]
    public async Task AMoveReachesFriendsWithItsRelay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        long first = OwnPresence(alice, aliceStatus).State.Seq;

        // Two moves in quick succession: one new document, carrying the second move, and its relay reaches Bob's network.
        InMemoryTransport aliceNet = (InMemoryTransport)alice.Core.Network!;
        aliceNet.ChangeAddresses(new NetworkAddresses(["198.51.100.7:41641"], null));
        aliceNet.ChangeAddresses(new NetworkAddresses(["198.51.100.8:41641"], new Uri("https://relay.example.org")));
        await World.EventuallyAsync(() => Task.FromResult(OwnPresence(alice, aliceStatus).Addresses.SequenceEqual(["198.51.100.8:41641"])), ct);
        Assert.Equal(first + 1, OwnPresence(alice, aliceStatus).State.Seq);
        Assert.Equal("https://relay.example.org", OwnPresence(alice, aliceStatus).Relay);

        InMemoryTransport bobNet = (InMemoryTransport)bob.Core.Network!;
        await World.EventuallyAsync(() => Task.FromResult(bobNet.Relays.Contains(new Uri("https://relay.example.org"))), ct);
        await World.EventuallyAsync(() => Task.FromResult(
            bobNet.Hints.TryGetValue(EndpointKey.Parse(aliceStatus.Endpoint), out AddressHints? hints) && hints.Direct.SequenceEqual(["198.51.100.8:41641"])), ct);

        // The same addresses again change nothing.
        aliceNet.ChangeAddresses(new NetworkAddresses(["198.51.100.8:41641"], new Uri("https://relay.example.org")));
        await Task.Delay(1500, ct);
        Assert.Equal(first + 1, OwnPresence(alice, aliceStatus).State.Seq);
    }

    [Fact]
    public async Task AMoveRightAfterPublishingWaitsForTheInterval()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice", timings: World.Fast with { PresenceInterval = TimeSpan.FromSeconds(3) });
        long started = OwnPresence(alice, status).State.Seq;

        // Published at unlock a moment ago: the move is held back until 3 s after that, then published once.
        ((InMemoryTransport)alice.Core.Network!).ChangeAddresses(new NetworkAddresses(["198.51.100.9:41641"], null));
        await Task.Delay(1000, ct);
        Assert.Equal(started, OwnPresence(alice, status).State.Seq);
        await World.EventuallyAsync(() => Task.FromResult(OwnPresence(alice, status).State.Seq == started + 1), ct);
        Assert.Equal(["198.51.100.9:41641"], OwnPresence(alice, status).Addresses);
    }

    [Fact]
    public async Task EveryStartPublishesWithANewInstance()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        PresenceDocument before = OwnPresence(alice, status);
        alice = await _world.RestartAsync(alice, "alice");
        PresenceDocument after = OwnPresence(alice, status);
        Assert.Equal(before.State.Seq + 1, after.State.Seq);
        Assert.NotEqual(before.Instance, after.Instance);
    }

    [Fact]
    public async Task APresenceThatDoesntBindToTheFriendsDevicesIsIgnored()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        await World.EventuallyAsync(() => Task.FromResult(ReadPresence(bob, bobStatus, aliceStatus) is not null), ct);

        // A document claiming one of Alice's devices, signed by a key that isn't that device's, dropped into Bob's copy.
        using Ed25519KeyPair mallory = Ed25519KeyPair.Generate();
        using Ed25519KeyPair fakeDevice = Ed25519KeyPair.Generate();
        EndpointKey fake = new(fakeDevice.PublicKey);
        PresenceDocument forged = PresenceDocument.Create(IdentityKey.Parse(aliceStatus.Identity), fake, 1, DateTimeOffset.UtcNow, ["203.0.113.66:4000"], "https://evil.example", new byte[16], mallory);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string path = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, Core.Layout.FeedName.Main, $"presence/{fake}.json");
        await File.WriteAllBytesAsync(path, forged.State.StoredBytes, ct);

        // Another post makes Bob's device read Alice's feed (and her presence) again.
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "ping" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        await Task.Delay(500, ct);
        InMemoryTransport bobNet = (InMemoryTransport)bob.Core.Network!;
        Assert.False(bobNet.Hints.ContainsKey(fake));
        Assert.DoesNotContain(new Uri("https://evil.example"), bobNet.Relays);
    }

    [Fact]
    public async Task FriendsBootstrapTheDhtFromTheDeviceTheyHoldPresenceFor()
    {
        // E10: Alice's presence carries her DHT node (IPv4 only: the node listens there), and Bob's daemon hands it to the
        // network as a bootstrap node when it starts (SPEC §10.1).
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        ((InMemoryTransport)alice.Core.Network!).ChangeAddresses(new NetworkAddresses(["198.51.100.7:41641", "[2001:db8::7]:41641"], null) { DhtPort = 6881 });
        await World.EventuallyAsync(() => Task.FromResult(ReadPresence(bob, bobStatus, aliceStatus)?.DhtAddresses.SequenceEqual(["198.51.100.7:6881"]) == true), ct);

        bob = await _world.RestartAsync(bob, "bob");
        Assert.Contains("198.51.100.7:6881", ((InMemoryTransport)bob.Core.Network!).DhtBootstrap);
        Assert.DoesNotContain(((InMemoryTransport)bob.Core.Network!).DhtBootstrap, n => n.StartsWith('['));
    }

    private static PresenceDocument OwnPresence(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        string path = new FolderLayout(daemon.Options.Folder, identity).FileInFeed(identity, Core.Layout.FeedName.Main, $"presence/{status.Endpoint}.json");
        Assert.True(PresenceDocument.TryParse(File.ReadAllBytes(path), out PresenceDocument? presence, out string? error), error);
        return presence;
    }

    private static PresenceDocument? ReadPresence(RunningDaemon reader, Status readerStatus, Status owner)
    {
        IdentityKey ownerId = IdentityKey.Parse(owner.Identity);
        string path = new FolderLayout(reader.Options.Folder, IdentityKey.Parse(readerStatus.Identity)).FileInFeed(ownerId, Core.Layout.FeedName.Main, $"presence/{owner.Endpoint}.json");
        return File.Exists(path) && PresenceDocument.TryParse(File.ReadAllBytes(path), out PresenceDocument? presence, out _) ? presence : null;
    }
}
