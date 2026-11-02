// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Tests;
using BitBook.Net;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>Mutual-friend mesh (SPEC §11.3, TODO 2.12): friends who may both read a feed share it with each other.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class MeshFlowTests : IAsyncLifetime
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
    public async Task APostReachesAFriendThroughAMutualFriendWhileTheAuthorIsOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);

        // Carol holds Alice's feed with its audience (Bob and Carol), so she knows Bob may share it.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout carolLayout = new(carol.Options.Folder, IdentityKey.Parse(carolStatus.Identity));
        await World.EventuallyAsync(() => Task.FromResult(MeshRules.HeldAudience(carolLayout, aliceId, FeedName.Main)?.Members.Count == 2), ct);

        // Carol goes offline; Alice posts and Bob gets it; then Alice goes offline and Carol comes back.
        await carol.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Through Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await carol.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);

        await World.EventuallyAsync(async () => (await carol.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        Assert.True(FeedLoader.TryLoadDevices(carolLayout, aliceId, out DeviceList? devices, out _));
        LoadedFeed copy = await FeedLoader.LoadAsync(carolLayout, aliceId, FeedName.Main, devices, null, ct);
        Assert.Empty(copy.Problems); // everything Bob passed on is Alice's own, verified
        Assert.Empty(copy.Missing);
    }

    [Fact]
    public async Task AFriendsTopicIsJoinedThroughMutualFriendsToo()
    {
        // SPEC §9.4: the bootstrap peers are the feed owner's devices and the known mesh peers.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout carolLayout = new(carol.Options.Folder, IdentityKey.Parse(carolStatus.Identity));
        Net.InMemory.InMemoryTransport carolNet = (Net.InMemory.InMemoryTransport)carol.Core.Network!;
        await World.EventuallyAsync(() => Task.FromResult(MeshRules.HeldAudience(carolLayout, aliceId, FeedName.Main) is { Members.Count: 2 } audience
            && carolNet.BootstrapOf(GossipTopic.Id(FeedName.Main.FeedId(aliceId), audience.TopicKey)).Contains(EndpointKey.Parse(bobStatus.Endpoint))), ct);
        Assert.Contains(EndpointKey.Parse(aliceStatus.Endpoint), carolNet.BootstrapOf(GossipTopic.Id(FeedName.Main.FeedId(aliceId), MeshRules.HeldAudience(carolLayout, aliceId, FeedName.Main)!.TopicKey)));
    }

    [Fact]
    public async Task AntiEntropyAsksASecondReaderEvenWhenTheOwnerAnswers()
    {
        // SPEC §9.4: heads are asked of at least two people who may read the feed. Alice's laptop answers for her, but it
        // never got what her desktop posted to aud-close while it was away; Carol, also in the audience, has it.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, _, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(desktop, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await desktop.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "close", Members = { bobStatus.Identity, carolStatus.Identity }, Mesh = true }, cancellationToken: ct);
        _world.Network.DropGossip = true;

        await laptop.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        CreatePostResponse post = await desktop.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "While you were away" }, cancellationToken: ct);
        await carol.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await World.EventuallyAsync(async () => (await carol.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        await desktop.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await laptop.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await bob.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
    }

    [Fact]
    public async Task AFriendsStorageDeviceIsntToldAnyHeads()
    {
        // SPEC §11.2: a storage device, the owner's or a friend's, is served nothing but its owner's mirror feeds, not
        // even heads. Alice lists one; Bob holds her feeds, but answers it like nobody.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Hello" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        Assert.True(Core.Keys.RecoveryPhrase.TryParse(_world.PhraseOf("alice"), out byte[]? seed, out _));
        using Core.Crypto.Ed25519KeyPair identity = Core.Crypto.Ed25519KeyPair.FromSeed(seed);
        using Core.Crypto.Ed25519KeyPair endpoint = Core.Crypto.Ed25519KeyPair.Generate();
        using Core.Crypto.Ed25519KeyPair signing = Core.Crypto.Ed25519KeyPair.Generate();
        KemKey kem = new(Core.Crypto.X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        DeviceEntry storage = new("Storage box", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, Core.Devices.DeviceRole.Storage, DateTimeOffset.UtcNow,
            DeviceClaim.Create(aliceId, endpoint, signing, kem), null);
        Introduction held = World.Introduce(alice, aliceStatus);
        DeviceList withStorage = DeviceList.Create(identity, held.Devices.Seq + 1, held.Devices.Primary, held.Devices.FormerPrimaries, [.. held.Devices.Devices, storage]);
        new Daemon.Friends.ContactStore(bob.Options.Folder).Save(new Daemon.Friends.Contact(withStorage, [], null, Daemon.Friends.PendingDelivery.None));

        await using Net.InMemory.InMemoryTransport box = _world.Network.CreateTransport(Path.Combine(_world.Root, "box"), Path.Combine(_world.Root, "box-staging"), storage.Endpoint);
        await box.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await bob.Core.Network!.SetPeersAsync([new Peer(EndpointKey.Parse(aliceStatus.Endpoint), PeerKind.Peer), new Peer(storage.Endpoint, PeerKind.Peer)], ct);
        foreach (IdentityKey owner in new[] { aliceId, IdentityKey.Parse(bobStatus.Identity) })
        {
            byte[] reply = await box.RequestAsync(EndpointKey.Parse(bobStatus.Endpoint), new HeadsQuery(owner, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
            Assert.True(Message.TryParse(reply, out JsonObject? message, out string? type, out _));
            Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), (type, Message.ReadError(message).Code));
        }
    }

    [Fact]
    public async Task SomeoneOutsideTheAudienceGetsNothingThroughAMutualFriend()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon dave, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        await World.MakeFriendsAsync(bob, dave, daveStatus, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Not for Dave" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        // Dave is Bob's friend but not in Alice's audience: Bob answers with no feeds, and serves none of its blobs.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey bobEndpoint = EndpointKey.Parse(bobStatus.Endpoint);
        INetworkTransport daveNet = dave.Core.Network!;
        byte[] reply = await daveNet.RequestAsync(bobEndpoint, new HeadsQuery(aliceId, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out JsonObject? message, out _, out _));
        Assert.True(HeadsReply.TryRead(message, aliceId, out HeadsReply? heads, out string? error), error);
        Assert.Empty(heads.Feeds);

        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        Assert.True(FeedLoader.TryLoadDevices(bobLayout, aliceId, out DeviceList? devices, out _));
        FeedFile record = (await FeedLoader.LoadAsync(bobLayout, aliceId, FeedName.Main, devices, null, ct)).Files.Single(f => f.Path == post.Path);
        await Assert.ThrowsAsync<NetworkException>(() => daveNet.FetchBytesAsync(record.Hash, [bobEndpoint], 1024 * 1024, ct));
        Assert.DoesNotContain((await dave.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts, p => p.Id == post.Id);
    }
}
