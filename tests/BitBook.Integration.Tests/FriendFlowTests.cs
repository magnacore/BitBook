// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using DeviceRole = BitBook.Core.Devices.DeviceRole;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The friend flow (SPEC §9.3, TODO 2.6) between real daemons on one in-memory network: the folders they write are
/// read back with the same verifying loader a receiver uses.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class FriendFlowTests : IAsyncLifetime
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
    public async Task TwoPeopleBecomeFriendsFaceToFace()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = alice.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed

        // Alice shows her invite; Bob scans it and both compare the code.
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        Assert.True(Core.Invites.Invite.TryParseUri(invite.Uri, out Core.Invites.Invite? parsed, out _));
        Assert.Equal("Alice", parsed.Name); // the profile name, when the invite doesn't give one
        SendFriendRequestResponse sent = await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.Equal((aliceStatus.Identity, "Alice"), (sent.Identity, sent.Name));
        Assert.Matches("^[0-9]{6}$", sent.Code);

        FriendList atAlice = await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct);
        ReceivedFriendRequest pending = Assert.Single(atAlice.PendingIn);
        Assert.Equal((bobStatus.Identity, "Bob", sent.Code), (pending.Identity, pending.Name, pending.Code));
        Assert.Equal(aliceStatus.Identity, Assert.Single((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingOut).Identity);
        Assert.Empty(await alice.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct) is { } open ? open.Invites : []);

        // Alice approves; the accept reaches Bob at once.
        Assert.True((await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        Friend bobAtAlice = Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends);
        Friend aliceAtBob = Assert.Single((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends);
        Assert.Equal((bobStatus.Identity, "Bob", false), (bobAtAlice.Identity, bobAtAlice.Name, bobAtAlice.AwaitingDelivery));
        Assert.Equal((aliceStatus.Identity, "Alice"), (aliceAtBob.Identity, aliceAtBob.Name));
        Assert.Equal(["main"], bobAtAlice.Audiences);
        Assert.Empty((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingOut);

        // Each main audience now lists the other, and both folders verify like received feeds.
        Assert.Equal([IdentityKey.Parse(bobStatus.Identity)], (await World.MainAudienceAsync(alice, aliceStatus, ct)).Members);
        Assert.Equal([IdentityKey.Parse(aliceStatus.Identity)], (await World.MainAudienceAsync(bob, bobStatus, ct)).Members);
        Assert.True(File.Exists(Path.Combine(alice.Options.Folder, ".local", "friends.json")));

        // The events told Alice's GUI what happened.
        List<FriendState> seen = [];
        await foreach (DaemonEvent item in events.ResponseStream.ReadAllAsync(watching.Token))
        {
            if (item.Friend is not null)
            {
                seen.Add(item.Friend.State);
                if (item.Friend.State == FriendState.Accepted)
                {
                    break;
                }
            }
        }

        Assert.Equal([FriendState.PendingIn, FriendState.Accepted], seen);
        await watching.CancelAsync();

        // The friendship is in the self feed: it survives a restart.
        alice = await _world.RestartAsync(alice, "alice");
        Assert.Equal(bobStatus.Identity, Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends).Identity);
    }

    [Fact]
    public async Task AnInviteWorksOnceAndARejectionReachesTheInvitee()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        (RunningDaemon carol, _) = await _world.PersonAsync("carol", "Carol");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);

        RpcException used = await Assert.ThrowsAsync<RpcException>(async () => await carol.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, used.StatusCode);
        Assert.Contains("already used", used.Status.Detail, StringComparison.Ordinal);
        Assert.Empty((await carol.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingOut);

        Assert.True((await alice.Client.RejectFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        FriendList atBob = await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct);
        Assert.Empty(atBob.PendingOut);
        Assert.Empty(atBob.Friends);
        Assert.Empty((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingIn);
        Assert.Empty((await World.MainAudienceAsync(alice, await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct), ct)).Members);
    }

    [Fact]
    public async Task AnAcceptWaitsForAnOfflineInviteeAndIsRetried()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice", retry: TimeSpan.FromMilliseconds(100));
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct);

        Assert.False((await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        Assert.True(Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends).AwaitingDelivery);

        await bob.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Count == 1, ct, World.RepeatedAnswer);
        await World.EventuallyAsync(async () => !(await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends[0].AwaitingDelivery, ct, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RemovingAFriendRotatesTheTopicAndTellsThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        AudienceDocument before = await World.MainAudienceAsync(alice, aliceStatus, ct);

        Assert.True((await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        AudienceDocument after = await World.MainAudienceAsync(alice, aliceStatus, ct);
        Assert.Empty(after.Members);
        Assert.Equal(before.Epoch + 1, after.Epoch);
        Assert.NotEqual(before.TopicKey, after.TopicKey);

        // Friendship is mutual: Bob's side ended too, and his audience no longer lists Alice.
        Assert.Empty((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends);
        Assert.Empty((await World.MainAudienceAsync(bob, bobStatus, ct)).Members);
        RpcException again = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, again.StatusCode);
    }

    [Fact]
    public async Task ABlockedIdentityCantAskAndAnUnblockLiftsIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        await alice.Client.BlockIdentityAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        Assert.Equal([bobStatus.Identity], (await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Blocked);

        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("not_allowed", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Single((await alice.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct)).Invites); // not used up

        await alice.Client.UnblockIdentityAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        Assert.Empty((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Blocked);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingIn);

        RpcException self = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.BlockIdentityAsync(new FriendActionRequest { Identity = aliceStatus.Identity }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, self.StatusCode);
    }

    [Fact]
    public async Task ARequestWhoseDevicesAreInSomeoneElsesListIsRefused()
    {
        // SPEC §3.2 key uniqueness: one device's keys claimed by Carol (Alice has her contact) and by Mallory, who asks.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        using Core.Crypto.Ed25519KeyPair carolKey = Core.Crypto.Ed25519KeyPair.Generate();
        using Core.Crypto.Ed25519KeyPair malloryKey = Core.Crypto.Ed25519KeyPair.Generate();
        using Core.Crypto.Ed25519KeyPair endpoint = Core.Crypto.Ed25519KeyPair.Generate();
        using Core.Crypto.Ed25519KeyPair signing = Core.Crypto.Ed25519KeyPair.Generate();
        KemKey kem = new(Core.Crypto.X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        EndpointKey box = new(endpoint.PublicKey);
        DeviceEntry Entry(Core.Crypto.Ed25519KeyPair owner) => new("Box", box, new SigningKey(signing.PublicKey), kem, DeviceRole.Full, DateTimeOffset.FromUnixTimeSeconds(1),
            DeviceClaim.Create(new IdentityKey(owner.PublicKey), endpoint, signing, kem), null);
        new Daemon.Friends.ContactStore(alice.Options.Folder).Save(new Daemon.Friends.Contact(DeviceList.Create(carolKey, 1, box, [], [Entry(carolKey)]), [], null, Daemon.Friends.PendingDelivery.None));

        IdentityKey mallory = new(malloryKey.PublicKey);
        byte[] profile = Core.Records.RecordWriter.Profile(new Core.Records.RecordHeader(Ulid.New(DateTimeOffset.UtcNow), mallory, DateTimeOffset.UtcNow), 1, "Mallory", null, "", signing);
        Assert.True(Core.Records.RecordReader.TryRead(profile, out Core.Records.Record? record, out string? error), error);
        Introduction introduction = new(DeviceList.Create(malloryKey, 1, box, [], [Entry(malloryKey)]), (Core.Records.ProfileRecord)record);
        await using InMemoryTransport transport = _world.Network.CreateTransport(Path.Combine(_world.Root, "box"), Path.Combine(_world.Root, "box-staging"), box);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, ct);

        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed),
            await AskAsync(transport, EndpointKey.Parse(aliceStatus.Endpoint), new FriendRequest(Base64Url.Decode(invite.Token), introduction, null, []).ToBytes(), ct));
        Assert.Empty((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingIn);
    }

    [Fact]
    public async Task OnlyTheInvitersDevicesCanAnswerARequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);

        // Mallory copied Alice's public devices.json and profile, but can't send from Alice's endpoint.
        Introduction aliceIntroduction = World.Introduce(alice, aliceStatus);
        await using InMemoryTransport mallory = _world.Network.CreateTransport(Path.Combine(_world.Root, "mallory"), Path.Combine(_world.Root, "mallory-staging"));
        await mallory.StartAsync(NetworkOptions.LoopbackOnly, ct);
        EndpointKey bobEndpoint = EndpointKey.Parse(bobStatus.Endpoint);
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), await AskAsync(mallory, bobEndpoint, new FriendAccept(aliceIntroduction, ["main"], null).ToBytes(), ct));
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), await AskAsync(mallory, bobEndpoint, new FriendReject(aliceIntroduction.Devices).ToBytes(), ct));
        Assert.Equal(aliceStatus.Identity, Assert.Single((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingOut).Identity);

        // Nor can Mallory ask in Bob's name with a valid token: the request must come from a device it lists.
        InviteInfo second = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        byte[] token = Base64Url.Decode(second.Token);
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), await AskAsync(mallory, EndpointKey.Parse(aliceStatus.Endpoint), new FriendRequest(token, World.Introduce(bob, bobStatus), null, []).ToBytes(), ct));
        Assert.Equal(second.Token, Assert.Single((await alice.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct)).Invites).Token); // not used up
        Assert.Equal(bobStatus.Identity, Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingIn).Identity); // only Bob's own request

        // A stranger gets nothing but the friend messages: anything else closes the stream unanswered.
        await using InMemoryTransport stranger = _world.Network.CreateTransport(Path.Combine(_world.Root, "s"), Path.Combine(_world.Root, "s-staging"));
        await stranger.StartAsync(NetworkOptions.LoopbackOnly, ct);
        NetworkException closed = await Assert.ThrowsAsync<NetworkException>(() => stranger.RequestAsync(bobEndpoint, Message.Write(MessageTypes.Unfriend), null, TimeSpan.FromSeconds(5), ct));
        Assert.Contains("without a reply", closed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFriendRequestNeedsANameAndAReachableInviter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, _) = await _world.PersonAsync("bob", name: null);
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);

        RpcException nameless = await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct));
        Assert.Contains("Set your name", nameless.Status.Detail, StringComparison.Ordinal);
        await bob.Client.SetProfileAsync(new SetProfileRequest { Name = "Bob", Bio = "Hi" }, cancellationToken: ct);
        await bob.Client.SetProfileAsync(new SetProfileRequest { Name = "Robert" }, cancellationToken: ct);

        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        RpcException offline = await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct));
        Assert.Equal(StatusCode.Unavailable, offline.StatusCode);
        Assert.Empty((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingOut);

        await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.Equal("Robert", Assert.Single((await alice.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).PendingIn).Name);

        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.SetProfileAsync(new SetProfileRequest { Name = "" }, cancellationToken: ct))).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = "bitbook:nope" }, cancellationToken: ct))).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = "bb1nope" }, cancellationToken: ct))).StatusCode);
    }

    [Fact]
    public async Task InitPublishesAFeedThatVerifies()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice", deviceName: "Alice's laptop");
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(alice.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        DeviceEntry device = Assert.Single(devices.Devices);
        Assert.Equal(("Alice's laptop", DeviceRole.Full, EndpointKey.Parse(status.Endpoint)), (device.Name, device.Role, devices.Primary));

        LoadedFeed main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        Assert.Empty(main.Problems);
        Assert.Equal("Alice", main.Profile?.Name);
        LoadedFeed self = await FeedLoader.LoadAsync(layout, identity, FeedName.Self, devices, null, ct);
        Assert.Empty(self.Problems);
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Self, "audience.json"), ct), out AudienceDocument? audience, out _));
        Assert.False(audience.Mesh);
    }

    [Fact]
    public async Task AnInterruptedInitsFeedsAreSetAsideNotDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string folder = Path.Combine(_world.Root, "dana");
        Directory.CreateDirectory(Path.Combine(folder, "feeds", "main"));
        await File.WriteAllTextAsync(Path.Combine(folder, "feeds", "main", "devices.json"), "left over", ct);

        (RunningDaemon dana, _) = await _world.PersonAsync("dana", "Dana");
        string aside = Assert.Single(Directory.GetDirectories(Path.Combine(dana.Options.Folder, ".local", "quarantine"), "feeds-without-keys-*"));
        Assert.Equal("left over", await File.ReadAllTextAsync(Path.Combine(aside, "main", "devices.json"), ct));
    }

    private static async Task<(string Type, string Code)> AskAsync(InMemoryTransport from, EndpointKey to, byte[] message, CancellationToken ct)
    {
        byte[] reply = await from.RequestAsync(to, message, null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out JsonObject? parsed, out string? type, out _));
        return (type, Message.ReadError(parsed).Code);
    }

}
