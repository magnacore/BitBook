// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Tests;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// TODO 2.17's scenarios that the feature tests don't already cover: anti-entropy alone spreading every head (V8),
/// unfriending on a device that isn't the primary, undoing a stolen device's requests, handing the primary over, and a
/// fork seen by a friend.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class Stage2ScenarioTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task WithEveryGossipMessageDroppedEveryNodeStillLearnsEveryHead()
    {
        // V8: gossip is best effort; the anti-entropy rounds (2 s here) must deliver everything on their own.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        List<(RunningDaemon Daemon, Status Status)> friends = [];
        foreach (string who in new[] { "bob", "carol", "dave" })
        {
            (RunningDaemon daemon, Status status) = await _world.PersonAsync(who, who);
            await World.MakeFriendsAsync(alice, daemon, status, ct);
            friends.Add((daemon, status));
        }

        (RunningDaemon laptop, _) = await _world.PairAsync(alice, "alice-laptop", "Laptop");
        _world.Network.DropGossip = true;

        List<string> posts = [(await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "desktop" }, cancellationToken: ct)).Id,
            (await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "laptop" }, cancellationToken: ct)).Id];
        foreach ((RunningDaemon daemon, _) in friends)
        {
            posts.Add((await daemon.Client.CreatePostAsync(new CreatePostRequest { Body = "friend" }, cancellationToken: ct)).Id);
        }

        foreach ((RunningDaemon daemon, _) in friends)
        {
            await World.EventuallyAsync(async () => await HasAsync(daemon, ct, posts[0], posts[1]), ct);
        }

        foreach (RunningDaemon device in new[] { alice, laptop })
        {
            await World.EventuallyAsync(async () => await HasAsync(device, ct, [.. posts]), ct);
        }

        Assert.NotNull(aliceStatus);
    }

    [Fact]
    public async Task AFriendRemovedOnTheLaptopIsCutOffAtOnceAndLeavesTheAudienceWhenThePrimaryReturns()
    {
        // SPEC §3.2.1: a removal on a device that isn't the primary applies there at once; the primary publishes it later.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct);
        await _world.StopAsync(desktop);

        await laptop.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        CreatePostResponse after = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Not for Bob" }, cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(bob, ct, after.Id));

        // The primary comes back, folds the laptop's event and publishes main's audience without Bob.
        desktop = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(async () => (await Audience(desktop, aliceStatus, ct)).Members.All(m => m.ToString() != bobStatus.Identity), ct);
    }

    [Fact]
    public async Task AStolenDevicesRequestsAreUndoneWhenItsRevoked()
    {
        // SPEC §3.2: the primary re-folds the self feed without what a revoked device wrote after last_seq.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, _, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct);

        DateTimeOffset lostAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);
        await Task.Delay(lostAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100), ct);

        // The thief unfriends Bob on the laptop; the primary obeys, as it must for a valid device.
        await laptop.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await Audience(desktop, aliceStatus, ct)).Members.All(m => m.ToString() != bobStatus.Identity), ct);

        // Revoked from before the theft: the removal no longer counts, and Bob is back in main's audience.
        await desktop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = laptopStatus.Endpoint, LostAt = Rfc3339.Format(lostAt), Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await Audience(desktop, aliceStatus, ct)).Members.Any(m => m.ToString() == bobStatus.Identity), ct);
        Assert.Contains((await desktop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends, f => f.Identity == bobStatus.Identity);
    }

    [Fact]
    public async Task ThePrimaryIsHandedOverAndTheNewOneWritesTheSharedState()
    {
        // SPEC §3.2.1 "make primary": the laptop takes over main's audience (a new epoch); a friend accepted on the old
        // primary afterwards reaches the audience through the laptop.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        long epoch = (await Audience(desktop, aliceStatus, ct)).Epoch;

        DeviceInfo promoted = await desktop.Client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = laptopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.True(promoted.Primary);
        SigningKey laptopKey = Devices(laptop, aliceStatus).FindByEndpoint(EndpointKey.Parse(laptopStatus.Endpoint))!.Signing;
        await World.EventuallyAsync(async () => await Audience(laptop, aliceStatus, ct) is { } a && a.State.Signer == laptopKey && a.Epoch == epoch + 1, ct);

        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(desktop, carol, carolStatus, ct);
        await World.EventuallyAsync(async () => await Audience(desktop, aliceStatus, ct) is { } a && a.State.Signer == laptopKey && a.Members.Any(m => m.ToString() == carolStatus.Identity), ct);
    }

    [Fact]
    public async Task AFriendKeepsTheFirstHistoryOfAForkedChain()
    {
        // SPEC §8.4: two histories of one chain (a device's keys running twice). Both are written while Bob is away, so
        // neither copy can notice the other first; Bob keeps the one he gets first and never stores the other.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        await _world.StopAsync(alice);
        CopyFolder(Path.Combine(_world.Root, "alice"), Path.Combine(_world.Root, "alice-twin"));
        await _world.StopAsync(bob);

        alice = await _world.StartAgainAsync("alice");
        CreatePostResponse other = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Other history" }, cancellationToken: ct);
        await _world.StopAsync(alice);

        RunningDaemon twin = await _world.StartAgainAsync("alice-twin", machine: "alice");
        CreatePostResponse first = await twin.Client.CreatePostAsync(new CreatePostRequest { Body = "First history" }, cancellationToken: ct);
        bob = await _world.StartAgainAsync("bob");
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, first.Id), ct);
        await _world.StopAsync(twin);

        // The other history arrives: refused, and Bob's copy stays valid.
        alice = await _world.StartAgainAsync("alice");
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(bob, ct, other.Id));
        Assert.True(await HasAsync(bob, ct, first.Id));

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        Assert.True(FeedLoader.TryLoadDevices(bobLayout, aliceId, out DeviceList? devices, out _));
        Assert.Empty((await FeedLoader.LoadAsync(bobLayout, aliceId, FeedName.Main, devices, null, ct)).Problems);
    }

    private static DeviceList Devices(RunningDaemon device, Status owner)
    {
        IdentityKey identity = IdentityKey.Parse(owner.Identity);
        Assert.True(FeedLoader.TryLoadDevices(new FolderLayout(device.Options.Folder, identity), identity, out DeviceList? devices, out _));
        return devices;
    }

    private static async Task<AudienceDocument> Audience(RunningDaemon device, Status owner, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(owner.Identity);
        string path = new FolderLayout(device.Options.Folder, identity).FileInFeed(identity, FeedName.Main, "audience.json");
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, ct), out AudienceDocument? audience, out string? error), error);
        return audience;
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("daemon.lock", StringComparison.Ordinal)))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static async Task<bool> HasAsync(RunningDaemon device, CancellationToken ct, params string[] ids)
    {
        HashSet<string> shown = [.. (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Select(p => p.Id)];
        return ids.All(shown.Contains);
    }
}
