// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// A user's devices keep each other in sync (SPEC §3.5 step 7, §7.5, TODO 2.16b–c): a paired device gets the self feed
/// (friends), every own feed and conversation, and friends' feeds; what either device writes reaches the other and the
/// friends; and decisions made on a device that isn't the primary still change the audience.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class OwnDeviceSyncTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task APairedLaptopGetsFriendsPostsAndConversationsAndBothDevicesWriteToEveryone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse fromDesktop = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "From the desktop" }, cancellationToken: ct);
        CreatePostResponse fromBob = await bob.Client.CreatePostAsync(new CreatePostRequest { Body = "Bob's news" }, cancellationToken: ct);
        await desktop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Hi Bob" }, cancellationToken: ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Hi Alice" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAsync(desktop, bobStatus, ct)).Count == 2 && await HasPostsAsync(desktop, ct, fromBob.Id), ct);

        // Bob is offline while the laptop is paired: everything, Bob's feeds and his messages included, comes from the
        // desktop. The laptop learns Bob's devices from his main feed held there.
        await _world.StopAsync(bob);
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        Assert.Equal(aliceStatus.Identity, laptopStatus.Identity);
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(laptop, ct, fromDesktop.Id, fromBob.Id), ct);
        await World.EventuallyAsync(async () => (await ChatAsync(laptop, bobStatus, ct)).Select(m => m.Body).Order().SequenceEqual(["Hi Alice", "Hi Bob"]), ct);

        // Bob comes back and learns the laptop from Alice's new device list.
        bob = await _world.StartAgainAsync("bob");
        CreatePostResponse first = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "From the laptop" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, first.Id) && await HasPostsAsync(desktop, ct, first.Id), ct);
        Daemon.Friends.ContactStore bobContacts = new(bob.Options.Folder);
        await World.EventuallyAsync(() => Task.FromResult(bobContacts.Get(Core.Encodings.IdentityKey.Parse(aliceStatus.Identity))?.Devices.Seq == 2), ct);

        // With the desktop off, the laptop and Bob reach each other directly, both ways.
        await _world.StopAsync(desktop);
        CreatePostResponse second = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Desktop is off" }, cancellationToken: ct);
        await laptop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Laptop here" }, cancellationToken: ct);
        CreatePostResponse bobsReply = await bob.Client.CreatePostAsync(new CreatePostRequest { Body = "Bob again" }, cancellationToken: ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Got it" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, second.Id) && (await ChatAsync(bob, aliceStatus, ct)).Any(m => m.Body == "Laptop here"), ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(laptop, ct, bobsReply.Id) && (await ChatAsync(laptop, bobStatus, ct)).Any(m => m.Body == "Got it"), ct);

        // The desktop catches up on all of it when it's back.
        desktop = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(async () => await HasPostsAsync(desktop, ct, second.Id, bobsReply.Id)
            && (await ChatAsync(desktop, bobStatus, ct)).Select(m => m.Body).ToHashSet().IsSupersetOf(["Laptop here", "Got it"]), ct);
    }

    [Fact]
    public async Task AFriendAcceptedOnTheLaptopIsInTheAudienceTheDesktopSigns()
    {
        // The laptop isn't the primary, so it can't sign audience.json (SPEC §3.2.1): its friend.accepted event reaches the
        // desktop through the self feed, which then lets the new friend read main.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse post = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "For my friends" }, cancellationToken: ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");

        // The laptop needs Alice's profile (from the desktop) to introduce her.
        await World.EventuallyAsync(async () => (await HasPostsAsync(laptop, ct, post.Id)), ct);
        await World.MakeFriendsAsync(laptop, carol, carolStatus, ct);

        await World.EventuallyAsync(async () => (await desktop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == carolStatus.Identity), ct);
        await World.EventuallyAsync(async () => (await AudienceAsync(desktop, aliceStatus, ct))?.Members.Any(m => m.ToString() == carolStatus.Identity) == true, ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(carol, ct, post.Id), ct);

        // Both devices' chains in main verify together (a load during a write may see half of it: hence eventually).
        foreach (RunningDaemon device in new[] { desktop, laptop })
        {
            await World.EventuallyAsync(async () => (await MainAsync(device, aliceStatus, ct)).Problems.Count == 0, ct);
        }
    }

    [Fact]
    public async Task AnOwnDevicesNewPostArrivesByItsAnnouncementWithoutWaitingForARound()
    {
        // Anti-entropy every 10 minutes: only the HEAD_ANNOUNCE on the own feed's topic can bring it in time (SPEC §9.4).
        CancellationToken ct = TestContext.Current.CancellationToken;
        DaemonTimings slow = World.Fast with { AntiEntropy = TimeSpan.FromMinutes(10) };
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", timings: slow);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop", timings: slow);

        // Gossip reaches joined members only: the laptop joins main's topic once its first sync brought main's audience.
        Core.Encodings.IdentityKey alice = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        string audiencePath = new Core.Layout.FolderLayout(desktop.Options.Folder, alice).FileInFeed(alice, Core.Layout.FeedName.Main, "audience.json");
        Assert.True(Core.State.AudienceDocument.TryParse(await File.ReadAllBytesAsync(audiencePath, ct), out Core.State.AudienceDocument? audience, out string? error), error);
        Core.Encodings.Key32 topic = Core.Messages.GossipTopic.Id(Core.Layout.FeedName.Main.FeedId(alice), audience.TopicKey);
        await World.EventuallyAsync(() => Task.FromResult(laptop.Core.Network is Net.InMemory.InMemoryTransport l && l.HasJoined(topic)), ct);

        foreach ((RunningDaemon from, RunningDaemon to, string body) in new[] { (laptop, desktop, "From the laptop"), (desktop, laptop, "From the desktop") })
        {
            CreatePostResponse post = await from.Client.CreatePostAsync(new CreatePostRequest { Body = body }, cancellationToken: ct);
            await World.EventuallyAsync(async () => await HasPostsAsync(to, ct, post.Id), ct);
        }
    }

    private static async Task<Core.State.AudienceDocument?> AudienceAsync(RunningDaemon device, Status owner, CancellationToken ct)
    {
        Core.Encodings.IdentityKey identity = Core.Encodings.IdentityKey.Parse(owner.Identity);
        string path = new Core.Layout.FolderLayout(device.Options.Folder, identity).FileInFeed(identity, Core.Layout.FeedName.Main, "audience.json");
        return Core.State.AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, ct), out Core.State.AudienceDocument? audience, out _) ? audience : null;
    }

    private static async Task<Core.Feeds.LoadedFeed> MainAsync(RunningDaemon device, Status owner, CancellationToken ct)
    {
        Core.Encodings.IdentityKey identity = Core.Encodings.IdentityKey.Parse(owner.Identity);
        Core.Layout.FolderLayout layout = new(device.Options.Folder, identity);
        Assert.True(Core.Feeds.FeedLoader.TryLoadDevices(layout, identity, out Core.Devices.DeviceList? devices, out string? error), error);
        return await Core.Feeds.FeedLoader.LoadAsync(layout, identity, Core.Layout.FeedName.Main, devices, null, ct);
    }

    private static async Task<bool> HasPostsAsync(RunningDaemon device, CancellationToken ct, params string[] ids)
    {
        HashSet<string> shown = [.. (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Select(p => p.Id)];
        return ids.All(shown.Contains);
    }

    private static async Task<IReadOnlyList<ChatMessage>> ChatAsync(RunningDaemon device, Status friend, CancellationToken ct)
    {
        return [.. (await device.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages];
    }

    [Fact]
    public async Task AFeedLeftOutOfAFullAnswerIsAskedForByName()
    {
        // SPEC §16: a HEADS answer that doesn't fit lists main and self first; the laptop knows aud-close from the self
        // feed, and asks for it by feed ID. The desktop's answers are cut to main and self here.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, _, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Count == 1, ct);
        await _world.StopAsync(laptop);

        await desktop.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "close", Members = { bobStatus.Identity }, Mesh = true }, cancellationToken: ct);
        CreatePostResponse post = await desktop.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "Only for Bob" }, cancellationToken: ct);
        Core.Encodings.IdentityKey alice = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        Core.Layout.FolderLayout desktopLayout = new(desktop.Options.Folder, alice);
        int mainAndSelf = new Core.Messages.HeadsReply([Heads(desktopLayout, alice, Core.Layout.FeedName.Main), Heads(desktopLayout, alice, Core.Layout.FeedName.Self)]).ToBytes().Length;
        int withClose = new Core.Messages.HeadsReply([Heads(desktopLayout, alice, Core.Layout.FeedName.Main), Heads(desktopLayout, alice, Core.Layout.FeedName.Self),
            Heads(desktopLayout, alice, Core.Layout.FeedName.AudienceOf("close"))]).ToBytes().Length;
        _world.SetTimings("alice", World.Fast with { HeadsReplyBytes = mainAndSelf + ((withClose - mainAndSelf) / 2) });
        desktop = await _world.RestartAsync(desktop, "alice");

        laptop = await _world.StartAgainAsync("alice-laptop");
        string copy = new Core.Layout.FolderLayout(laptop.Options.Folder, alice).FileInFeed(alice, Core.Layout.FeedName.AudienceOf("close"), post.Path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(copy)), ct, TimeSpan.FromSeconds(30));
    }

    private static Core.Messages.FeedHeads Heads(Core.Layout.FolderLayout layout, Core.Encodings.IdentityKey owner, Core.Layout.FeedName feed)
    {
        List<Core.Manifests.Head> heads = [];
        foreach (string file in Directory.EnumerateFiles(Path.Combine(layout.FeedDirectory(owner, feed), ".manifest"), "head.json", SearchOption.AllDirectories))
        {
            Assert.True(Core.Manifests.Head.TryParse(File.ReadAllBytes(file), out Core.Manifests.Head? head, out string? error), error);
            heads.Add(head);
        }

        return new Core.Messages.FeedHeads(feed, feed.FeedId(owner), heads);
    }
}
