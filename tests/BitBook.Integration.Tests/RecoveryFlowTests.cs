// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Recovery onto a new device when every device is lost (SPEC §3.6, TODO 2.16d): with the recovery phrase, from a folder
/// backup or from nothing but a friend met again; the friend approves the new device; the history comes back from the
/// friend's copies, and the friend list from main's audience.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RecoveryFlowTests : IAsyncLifetime
{
    private const string NewPassphrase = "a new passphrase for a new machine";
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task WithoutABackupAFriendMetAgainBringsEverythingBackOnceTheyApprove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse old = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before the fire" }, cancellationToken: ct);
        CreatePostResponse bobs = await bob.Client.CreatePostAsync(new CreatePostRequest { Body = "Bob's news" }, cancellationToken: ct);
        await desktop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Hi Bob" }, cancellationToken: ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Hi Alice" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, old.Id) && (await ChatAsync(bob, aliceStatus, ct)).Count == 2, ct);

        // The desktop is lost. A new machine, an empty folder, the recovery phrase.
        await _world.StopAsync(desktop);
        RunningDaemon fresh = await _world.StartAsync("alice-new");
        Status restoring = await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase, DeviceName = "New laptop" }, cancellationToken: ct);
        Assert.Equal(DaemonState.Restoring, restoring.State);
        Assert.Equal(aliceStatus.Identity, restoring.Identity);

        // Alice meets Bob again and scans his invite: the device learns its list from Bob, and starts.
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        Status running = await fresh.Client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, running.State);
        DeviceListResponse devices = await fresh.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
        Assert.Equal(2UL, devices.Seq);
        Assert.True(Assert.Single(devices.Devices, d => d.ThisDevice).Primary);

        // Bob sees the request; until he approves, nothing comes back.
        PendingDeviceList request = Assert.Single((await bob.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests);
        Assert.Equal((aliceStatus.Identity, 2UL, "New laptop"), (request.Identity, request.Seq, Assert.Single(request.NewDevices).Name));
        await fresh.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasPostsAsync(fresh, ct, old.Id));

        Assert.True((await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct)).Decided);
        Assert.Empty((await bob.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests);

        // The history, the friend list (rebuilt from main's audience: there's no own node), Bob's feed and the chat.
        // Long: it takes 2 s here alone, but several rounds and everything he holds, and up to a minute on a machine
        // running a hundred other things (72 runs measured, none of them stuck).
        await World.EventuallyAsync(async () => await HasPostsAsync(fresh, ct, old.Id, bobs.Id), ct, TimeSpan.FromSeconds(90));
        await World.EventuallyAsync(async () => (await fresh.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct);
        await World.EventuallyAsync(async () => (await ChatAsync(fresh, bobStatus, ct)).Select(m => m.Body).Order().SequenceEqual(["Hi Alice", "Hi Bob"]), ct);

        // And it carries on: what it writes reaches Bob, and his new messages reach it.
        CreatePostResponse after = await fresh.Client.CreatePostAsync(new CreatePostRequest { Body = "I'm back" }, cancellationToken: ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Welcome back" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, after.Id), ct);
        await World.EventuallyAsync(async () => (await ChatAsync(fresh, bobStatus, ct)).Any(m => m.Body == "Welcome back"), ct);
    }

    /// <summary>
    /// A friend who takes their time (TODO 5.31): long after the device's first quick rounds, everything still comes back
    /// soon after they approve, and not only with the next ordinary round, minutes later.
    /// </summary>
    [Fact]
    public async Task EverythingComesBackSoonAfterALateApproval()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        CreatePostResponse old = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before the fire" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, old.Id), ct);
        await _world.StopAsync(desktop);

        // The quick rounds are over from the start, and ordinary ones are as far apart as in the app, on both sides.
        Daemon.DaemonTimings late = World.Fast with
        {
            AntiEntropy = Daemon.DaemonTimings.Default.AntiEntropy,
            AntiEntropyJitter = TimeSpan.Zero,
            CatchUpWindow = TimeSpan.Zero,
            ApprovalInterval = TimeSpan.FromSeconds(1),
        };
        _world.SetTimings("bob", late);
        _world.SetTimings("alice-new", late);
        bob = await _world.RestartAsync(bob, "bob");
        RunningDaemon fresh = await _world.StartAsync("alice-new");
        await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase }, cancellationToken: ct);
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await fresh.Client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await fresh.Core.Watcher.InitialCheck.WaitAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        Assert.False(await HasPostsAsync(fresh, ct, old.Id));

        Assert.True((await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct)).Decided);
        await World.EventuallyAsync(async () => await HasPostsAsync(fresh, ct, old.Id), ct, TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task AFriendNobodyScannedIsFoundThroughAMutualFriendAndApprovesToo()
    {
        // TODO 2.16d2 (SPEC §3.6 step 4): Alice re-meets only Bob. Carol, a friend of both, is found through Bob's copy of
        // her main, gets an announcement, approves, and is reached directly from then on.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(desktop, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        CreatePostResponse carols = await carol.Client.CreatePostAsync(new CreatePostRequest { Body = "Carol's news" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(desktop, ct, carols.Id) && await HasPostsAsync(bob, ct, carols.Id), ct);

        await _world.StopAsync(desktop);
        RunningDaemon fresh = await _world.StartAsync("alice-new");
        await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase }, cancellationToken: ct);
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await fresh.Client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct);

        // Carol hears from the new device without anyone scanning her invite.
        await World.EventuallyAsync(async () => (await carol.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests.Any(r => r.Identity == aliceStatus.Identity), ct);
        await carol.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct);

        await World.EventuallyAsync(async () => await HasPostsAsync(fresh, ct, carols.Id), ct);
        CreatePostResponse back = await fresh.Client.CreatePostAsync(new CreatePostRequest { Body = "Back, Carol" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(carol, ct, back.Id), ct);
        Assert.True(new Daemon.Friends.ContactStore(fresh.Options.Folder).Get(Core.Encodings.IdentityKey.Parse(carolStatus.Identity)) is not null);
        Assert.NotNull(bobStatus);
    }

    [Fact]
    public async Task WithAFolderBackupTheDeviceStartsAtOnceAndFriendsApprove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse old = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "Backed up" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, old.Id), ct);

        // The desktop is lost; its folder comes back from a backup it exported, which has no keys (TODO 4.1).
        string restored = Path.Combine(_world.Root, "alice-restored");
        ExportBackupResponse exported = await desktop.Client.ExportBackupAsync(new ExportBackupRequest { Destination = restored }, cancellationToken: ct);
        Assert.True(exported.Files > 0 && exported.Bytes > 0);
        Assert.False(Directory.Exists(Path.Combine(restored, "identity")));
        Assert.Equal([Path.Combine(restored, ".local", "contacts")], Directory.GetDirectories(Path.Combine(restored, ".local")));
        await _world.StopAsync(desktop);
        RunningDaemon fresh = await _world.StartAsync("alice-restored");
        Status status = await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, status.State);
        await World.EventuallyAsync(async () => await HasPostsAsync(fresh, ct, old.Id), ct);
        Assert.True(Assert.Single((await fresh.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices, d => d.ThisDevice).Primary);
        Assert.Contains((await fresh.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends, f => f.Identity == bobStatus.Identity);

        // As the new primary it continued main's audience with a new epoch (main starts at 1, SPEC 1.2), signed by itself (SPEC §3.2.1).
        Core.Encodings.IdentityKey alice = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        Core.Layout.FolderLayout layout = new(fresh.Options.Folder, alice);
        Assert.True(Core.Devices.DeviceList.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(alice, Core.Layout.FeedName.Main, "devices.json"), ct), out Core.Devices.DeviceList? list, out _));
        Assert.True(Core.State.AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(alice, Core.Layout.FeedName.Main, "audience.json"), ct), out Core.State.AudienceDocument? audience, out _));
        Assert.Equal((list.FindByEndpoint(Core.Encodings.EndpointKey.Parse(status.Endpoint))!.Signing, 2L), (audience.State.Signer, audience.Epoch));
        Assert.Equal([Core.Encodings.IdentityKey.Parse(bobStatus.Identity)], audience.Members);

        // Bob was told at once; he approves, and the restored device and Bob exchange posts again.
        await World.EventuallyAsync(async () => (await bob.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests.Count == 1, ct);
        await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct);
        CreatePostResponse after = await fresh.Client.CreatePostAsync(new CreatePostRequest { Body = "Restored" }, cancellationToken: ct);
        CreatePostResponse bobs = await bob.Client.CreatePostAsync(new CreatePostRequest { Body = "Glad you're back" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(bob, ct, after.Id), ct);
        await World.EventuallyAsync(async () => await HasPostsAsync(fresh, ct, old.Id, bobs.Id), ct);
    }

    [Fact]
    public async Task AWrongPhraseAFolderWithKeysAndADeclinedDeviceAreRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        RpcException hasKeys = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.RestoreAsync(
            new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.AlreadyExists, hasKeys.StatusCode);

        RunningDaemon fresh = await _world.StartAsync("alice-new");
        RpcException badPhrase = await Assert.ThrowsAsync<RpcException>(async () => await fresh.Client.RestoreAsync(
            new RestoreRequest { RecoveryPhrase = "not twenty four words", Passphrase = NewPassphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, badPhrase.StatusCode);

        // Nobody else can announce Alice's devices to Bob: not a stranger, not a device the list doesn't name.
        (RunningDaemon mallory, _) = await _world.PersonAsync("mallory", "Mallory");
        Core.Encodings.IdentityKey aliceId = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        Assert.True(Core.Feeds.FeedLoader.TryLoadDevices(new Core.Layout.FolderLayout(alice.Options.Folder, aliceId), aliceId, out Core.Devices.DeviceList? aliceDevices, out _));
        Core.Encodings.EndpointKey bobEndpoint = Core.Encodings.EndpointKey.Parse((await bob.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Endpoint);
        byte[] replayed = await mallory.Core.Network!.RequestAsync(bobEndpoint, new Core.Messages.DeviceAnnounce(aliceDevices).ToBytes(), null, TimeSpan.FromSeconds(10), ct);
        Assert.True(Core.Messages.Message.TryParse(replayed, out Core.Formats.JsonObject? refusal, out _, out _));
        Assert.Equal(Core.Messages.ErrorCodes.NotAllowed, Core.Messages.Message.ReadError(refusal).Code);

        // Bob declines: the new device never gets Alice's history from him.
        await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = NewPassphrase }, cancellationToken: ct);
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await fresh.Client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.True((await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = false }, cancellationToken: ct)).Decided);
        await fresh.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.Empty((await fresh.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends);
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
}
