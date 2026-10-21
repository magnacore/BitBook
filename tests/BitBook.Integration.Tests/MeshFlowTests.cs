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
