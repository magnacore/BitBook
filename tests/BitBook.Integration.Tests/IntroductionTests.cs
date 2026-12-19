// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Direct connections without a relay (SPEC 1.3 §9.5, TODO 5.15), on the in-memory network's model of home routers
/// (<see cref="InMemoryNetwork.PutBehindNat"/>): a device behind one learns from friends where it's seen and tells its
/// friends, and two friends behind routers, who can't reach each other, are introduced by a mutual friend's device.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class IntroductionTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ADeviceBehindARouterLearnsItsPublicAddressFromAFriendAndTellsItsFriends()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        EndpointKey a = EndpointKey.Parse(aliceStatus.Endpoint);
        _world.Network.PutBehindNat(a);
        string publicAddress = _world.Network.PublicAddress(a);

        // Bob's answers say where he sees Alice; she advertises it, and her presence carries it to Bob (friends only).
        await World.EventuallyAsync(
            async () =>
            {
                await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return (await alice.Core.Network!.GetAddressesAsync(ct)).Direct.Contains(publicAddress);
            },
            ct,
            TimeSpan.FromSeconds(60));
        await World.EventuallyAsync(() => Task.FromResult(HeldPresence(bob, bobStatus, aliceStatus)?.Addresses.Contains(publicAddress) == true), ct, TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task TwoFriendsBehindRoutersMeetThroughAMutualFriend()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey a = EndpointKey.Parse(aliceStatus.Endpoint);
        EndpointKey b = EndpointKey.Parse(bobStatus.Endpoint);
        EndpointKey c = EndpointKey.Parse(carolStatus.Endpoint);

        // Bob knows from Alice's audience that Carol is a friend of both: she can introduce them.
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        await World.EventuallyAsync(
            () => Task.FromResult(AudienceDocument.TryParse(ReadOrEmpty(bobs.FileInFeed(aliceId, FeedName.Main, "audience.json")), out AudienceDocument? audience, out _)
                && audience.Members.Contains(IdentityKey.Parse(carolStatus.Identity))),
            ct,
            TimeSpan.FromSeconds(60));

        // Alice and Bob each sit behind a home router, and sync rarely by themselves, so nothing opens a way between them
        // by chance. Alice keeps her connection to Carol (as gossip neighbours do). Bob is away when she writes to him.
        DaemonTimings rarely = World.Fast with { AntiEntropy = TimeSpan.FromMinutes(10) };
        _world.SetTimings("alice", rarely);
        _world.SetTimings("bob", rarely);
        await _world.StopAsync(bob);
        alice = await _world.RestartAsync(alice, "alice");
        _world.Network.NatPinhole = TimeSpan.FromSeconds(1);
        _world.Network.PutBehindNat(a);
        _world.Network.PutBehindNat(b);
        await World.EventuallyAsync(async () => (await alice.Core.Network!.GetConnectionsAsync(ct)).Any(p => p.Endpoint == c), ct, TimeSpan.FromSeconds(60));

        // No gossip either: Bob's announcements, passed on by Carol, would make Alice dial him the moment he tries her, a
        // lucky simultaneous open. The test wants the deliberate one.
        _world.Network.DropGossip = true;
        await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Behind two routers" }, cancellationToken: ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        // Bob comes back: Alice's router lets nothing of his in, until Carol introduces them and both dial at once. A chat
        // travels only from its writer's devices (never through friends), so it arriving means they reached each other.
        bob = await _world.StartAgainAsync("bob");
        await World.EventuallyAsync(
            async () =>
            {
                await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return (await bob.Client.ChatAsync(new ChatRequest { Friend = aliceStatus.Identity }, cancellationToken: ct)).Messages.Any(m => m.Body == "Behind two routers");
            },
            ct,
            TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task IntroductionsGoOnlyBetweenFriendsAndAreRateLimited()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, _, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        (RunningDaemon dave, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        EndpointKey a = EndpointKey.Parse(aliceStatus.Endpoint);
        EndpointKey b = EndpointKey.Parse(bobStatus.Endpoint);
        EndpointKey c = EndpointKey.Parse(carolStatus.Endpoint);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey bobId = IdentityKey.Parse(bobStatus.Identity);
        IdentityKey daveId = IdentityKey.Parse(daveStatus.Identity);

        // The introducer introduces only two of its own friends to each other: Carol doesn't know Bob, nor Alice to herself.
        Assert.Equal(ErrorCodes.NotAllowed, ErrorOf(await alice.Core.Network!.RequestAsync(c, new IntroduceRequest(bobId).ToBytes(), null, TimeSpan.FromSeconds(10), ct)));
        Assert.Equal(ErrorCodes.NotAllowed, ErrorOf(await alice.Core.Network!.RequestAsync(c, new IntroduceRequest(aliceId).ToBytes(), null, TimeSpan.FromSeconds(10), ct)));

        // A stranger gets no answer at all (SPEC §9.3).
        await Assert.ThrowsAsync<NetworkException>(() => dave.Core.Network!.RequestAsync(c, new IntroduceRequest(aliceId).ToBytes(), null, TimeSpan.FromSeconds(10), ct));

        // The one introduced dials only a friend's own reading device: not a stranger, not someone else's device.
        Assert.Equal(ErrorCodes.NotAllowed, ErrorOf(await carol.Core.Network!.RequestAsync(a, new IntroductionNotice(daveId, b, "203.0.113.7:4000").ToBytes(), null, TimeSpan.FromSeconds(10), ct)));
        Assert.Equal(ErrorCodes.NotAllowed, ErrorOf(await carol.Core.Network!.RequestAsync(a, new IntroductionNotice(bobId, c, "203.0.113.7:4000").ToBytes(), null, TimeSpan.FromSeconds(10), ct)));

        // A friend's introductions to a friend's device are accepted, six a minute.
        byte[] introduction = new IntroductionNotice(bobId, b, "203.0.113.7:4000").ToBytes();
        for (int i = 0; i < Daemon.Sync.Introductions.PerMinute; i++)
        {
            byte[] accepted = await carol.Core.Network!.RequestAsync(a, introduction, null, TimeSpan.FromSeconds(10), ct);
            Assert.True(Message.TryParse(accepted, out _, out string? type, out _));
            Assert.Equal(MessageTypes.Ok, type);
        }

        Assert.Equal(ErrorCodes.RateLimited, ErrorOf(await carol.Core.Network!.RequestAsync(a, introduction, null, TimeSpan.FromSeconds(10), ct)));
    }

    private static string ErrorOf(byte[] reply)
    {
        Assert.True(Message.TryParse(reply, out JsonObject? message, out string? type, out _));
        Assert.Equal(MessageTypes.Error, type);
        return Message.ReadError(message).Code;
    }

    private static byte[] ReadOrEmpty(string path) => File.Exists(path) ? File.ReadAllBytes(path) : [];

    private static PresenceDocument? HeldPresence(RunningDaemon reader, Status readerStatus, Status owner)
    {
        IdentityKey ownerId = IdentityKey.Parse(owner.Identity);
        string path = new FolderLayout(reader.Options.Folder, IdentityKey.Parse(readerStatus.Identity)).FileInFeed(ownerId, FeedName.Main, $"presence/{owner.Endpoint}.json");
        return File.Exists(path) && PresenceDocument.TryParse(File.ReadAllBytes(path), out PresenceDocument? presence, out _) ? presence : null;
    }
}
