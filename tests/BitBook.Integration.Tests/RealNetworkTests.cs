// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Real daemons, each with its real <c>bitbook-net</c> sidecar (Iroh over QUIC on loopback; no relays, DHT or mDNS):
/// the scripted scenarios of TODO 2.17, the five-node one with an offline author and mesh delivery among them.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
[Collection(RealNetworkGroup.Name)]
public sealed class RealNetworkTests : IAsyncLifetime
{
    /// <summary>Real QUIC, real processes: more time than the in-memory tests need, for a loaded machine.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    private readonly World _world = new(realNetwork: true);

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task TwoPeopleBecomeFriendsPostAndChatOverRealSidecars()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        Assert.IsNotType<Net.InMemory.InMemoryTransport>(alice.Core.Network);

        // With a photo: a raw blob the sidecar places in a directory the daemon made (found by the TODO 3.8 soak).
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251))], ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Over QUIC", AttachmentFiles = { photo } }, cancellationToken: ct);
        await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Hi Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id && p.AttachmentsHere == 1), ct, Patience);
        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).Contains("Hi Bob"), ct, Patience);
    }

    [Fact]
    public async Task ADeviceRestartedBeforeItsFirstSyncStillReachesItsInviter()
    {
        // Real sidecars get a new port at every start, and here there's no DHT, mDNS or relay: right after the friend
        // flow, Bob knows where Alice is only from the invite he scanned. FRIEND_ACCEPT carries no addresses, so the
        // invite's are kept for his contact of her (found by the TODO 3.3 test, which restarts Bob).
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        bob = await _world.RestartAsync(bob, "bob");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "After Bob restarted" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, post.Id), ct, Patience);
    }

    [Fact]
    public async Task TwoFriendsWhoBothRestartedFindEachOtherAgain()
    {
        // TODO 5.34: with no relay, DHT or mDNS, each knows only where the other was before. They were both off at the
        // same time, so neither could tell the other anything: it works because both listen where they did.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using World world = new(realNetwork: true) { KeepPorts = true };
        await world.InitializeAsync();
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await world.BefriendAsync(ct);
        CreatePostResponse before = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Before the night" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, before.Id), ct, Patience);
        await world.StopAsync(alice);
        await world.StopAsync(bob);
        alice = await world.StartAgainAsync("alice");
        bob = await world.StartAgainAsync("bob");
        CreatePostResponse after = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "In the morning" }, cancellationToken: ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Morning!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, after.Id), ct, Patience);
        await World.EventuallyAsync(async () => (await ChatAsync(alice, bobStatus, ct)).Contains("Morning!"), ct, Patience);
    }

    [Fact]
    public async Task ALargeFileTravelsAsAHashSequenceBetweenRealSidecars()
    {
        // TODO 3.3, SPEC §6.8: over 256 MiB, the daemon adds the file as 32 MiB parts, the friend's sidecar fetches them
        // split into staging and reassembles them, and the friend's daemon checks file_hash before moving it in. Bob's
        // client follows the download (TODO 3.7): from Alice's device, directly.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("\nauto_download_mb = 50\n", "\nauto_download_mb = 1024\n", StringComparison.Ordinal), ct);
        bob = await _world.RestartAsync(bob, "bob");
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Grpc.Core.AsyncServerStreamingCall<DaemonEvent> events = bob.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed
        List<TransferProgress> transfers = [];
        Task listening = Task.Run(async () =>
        {
            try
            {
                while (await events.ResponseStream.MoveNext(watching.Token))
                {
                    if (events.ResponseStream.Current.Transfer is TransferProgress transfer && transfer.Path.EndsWith("/long.mp4", StringComparison.Ordinal))
                    {
                        lock (transfers)
                        {
                            transfers.Add(transfer);
                        }
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or Grpc.Core.RpcException)
            {
                // Done watching.
            }
        }, CancellationToken.None);

        string video = Path.Combine(_world.Root, "long.mp4");
        await using (FileStream file = new(video, FileMode.CreateNew))
        {
            byte[] block = new byte[1024 * 1024];
            for (int i = 0; i < 260; i++)
            {
                Array.Fill(block, (byte)i);
                await file.WriteAsync(block, ct);
            }
        }

        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "A long one", AttachmentFiles = { video } }, cancellationToken: ct);
        Core.Encodings.IdentityKey aliceId = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        Core.Layout.FolderLayout aliceLayout = new(alice.Options.Folder, aliceId);
        Assert.True(Core.Feeds.FeedLoader.TryLoadDevices(aliceLayout, aliceId, out Core.Devices.DeviceList? devices, out _));
        Core.Records.Attachment attachment = Assert.Single((await Core.Feeds.FeedLoader.LoadAsync(aliceLayout, aliceId, Core.Layout.FeedName.Main, devices, null, ct))
            .Records.Posts.Single(p => p.Record.Id.ToString() == post.Id).Attachments);
        Assert.Equal(Core.Records.BlobKind.HashSeq, attachment.Blob);

        string copy = new Core.Layout.FolderLayout(bob.Options.Folder, Core.Encodings.IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, Core.Layout.FeedName.Main, attachment.Path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(copy) && new FileInfo(copy).Length == attachment.Size), ct, TimeSpan.FromMinutes(3));
        Assert.Equal(attachment.FileHash, await Core.Crypto.Hashing.Blake3FileAsync(copy, ct));

        await World.EventuallyAsync(() => { lock (transfers) { return Task.FromResult(transfers.Any(t => t.State == TransferState.Done)); } }, ct);
        await watching.CancelAsync();
        await listening;
        Assert.Equal(TransferState.Active, transfers[0].State);
        Assert.True(transfers.Count >= 3, $"{transfers.Count} reports"); // started, moved on, done
        Assert.All(transfers, t => Assert.Equal((post.Id, (ulong)attachment.Size), (t.RecordId, t.BytesTotal)));
        Assert.Contains(transfers, t => t.Provider == aliceStatus.Endpoint && t.ProviderIdentity == aliceStatus.Identity && t.Connection == ConnectionKind.Direct);
    }

    [Fact]
    public async Task FiveNodesShareAndAPostReachesAnOfflineReaderThroughAMutualFriendWhileTheAuthorIsOffline()
    {
        // The Stage 2 exit criterion. Friends: Alice–Bob, Alice–Carol, Alice–Dave, Bob–Carol, Carol–Dave, Dave–Eve.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        (RunningDaemon dave, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        (RunningDaemon eve, Status eveStatus) = await _world.PersonAsync("eve", "Eve");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(alice, dave, daveStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        await World.MakeFriendsAsync(carol, dave, daveStatus, ct);
        await World.MakeFriendsAsync(dave, eve, eveStatus, ct);

        CreatePostResponse first = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Hello, all of you" }, cancellationToken: ct);
        await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Just you, Bob" }, cancellationToken: ct);
        foreach (RunningDaemon friend in new[] { bob, carol, dave })
        {
            await World.EventuallyAsync(async () => await HasAsync(friend, ct, first.Id), ct, Patience);
        }

        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).Contains("Just you, Bob"), ct, Patience);

        // Bob's comment reaches Carol through Alice's feed; Eve, nobody's friend but Dave's, sees nothing of Alice's.
        await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = first.Id, Body = "Hi!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await carol.Client.CommentsAsync(new CommentsRequest { PostAuthor = aliceStatus.Identity, PostId = first.Id }, cancellationToken: ct)).Comments.Count == 1, ct, Patience);
        await eve.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(eve, ct, first.Id));

        // Dave is away while Alice posts, then Alice goes offline: Dave gets it from Carol, a mutual friend in the audience.
        await dave.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        CreatePostResponse second = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "While Dave was away" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, second.Id) && await HasAsync(carol, ct, second.Id), ct, Patience);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await dave.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        // Asking the offline author first costs one query timeout (10 s) on real QUIC before Carol is asked.
        await World.EventuallyAsync(async () => await HasAsync(dave, ct, second.Id), ct, TimeSpan.FromSeconds(30));
        await eve.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(eve, ct, second.Id));
    }

    [Fact]
    public async Task TwoDevicesOfOneUserPostChatAndChangeAudiencesAtTheSameTime()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop");
        await World.EventuallyAsync(async () => (await laptop.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == bobStatus.Identity), ct, Patience);

        // Both at once: a post, a message to Bob and a new audience each (self-feed changes made concurrently).
        Task<CreatePostResponse> fromDesktop = desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "From the desktop" }, cancellationToken: ct).ResponseAsync;
        Task<CreatePostResponse> fromLaptop = laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "From the laptop" }, cancellationToken: ct).ResponseAsync;
        await Task.WhenAll(
            fromDesktop, fromLaptop,
            desktop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Desktop to Bob" }, cancellationToken: ct).ResponseAsync,
            laptop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Laptop to Bob" }, cancellationToken: ct).ResponseAsync,
            desktop.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "work", Members = { bobStatus.Identity }, Mesh = true }, cancellationToken: ct).ResponseAsync,
            laptop.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "family", Members = { bobStatus.Identity }, Mesh = false }, cancellationToken: ct).ResponseAsync);
        string[] posts = [(await fromDesktop).Id, (await fromLaptop).Id];

        foreach (RunningDaemon device in new[] { desktop, laptop, bob })
        {
            await World.EventuallyAsync(async () => await HasAsync(device, ct, posts), ct, Patience);
        }

        foreach ((RunningDaemon device, Status other) in new[] { (desktop, bobStatus), (laptop, bobStatus), (bob, aliceStatus) })
        {
            await World.EventuallyAsync(async () => (await ChatAsync(device, other, ct)).ToHashSet().IsSupersetOf(["Desktop to Bob", "Laptop to Bob"]), ct, Patience);
        }

        foreach (RunningDaemon device in new[] { desktop, laptop })
        {
            await World.EventuallyAsync(async () => (await device.Client.ListAudiencesAsync(new ListAudiencesRequest(), cancellationToken: ct)).Audiences
                .Select(a => (a.Name, a.Mesh)).ToHashSet().SetEquals([("main", true), ("aud-work", true), ("aud-family", false)]), ct, Patience);
        }
    }

    [Fact]
    public async Task ARecoveredAccountComesBackThroughAFriendAndRevokesTheLostDevice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        CreatePostResponse old = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before the loss" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, old.Id), ct, Patience);
        await _world.StopAsync(desktop);

        RunningDaemon fresh = await _world.StartAsync("alice-new");
        await fresh.Client.RestoreAsync(new RestoreRequest { RecoveryPhrase = _world.PhraseOf("alice"), Passphrase = World.Passphrase }, cancellationToken: ct);
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await fresh.Client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = aliceStatus.Identity, Approve = true }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(fresh, ct, old.Id), ct, Patience);

        // The lost desktop is revoked; Bob learns it, and the restored device's posts still reach him.
        await fresh.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = aliceStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(new Daemon.Friends.ContactStore(bob.Options.Folder).Get(Core.Encodings.IdentityKey.Parse(aliceStatus.Identity))
            ?.Devices.FindByEndpoint(Core.Encodings.EndpointKey.Parse(aliceStatus.Endpoint))?.IsRevoked == true), ct, Patience);
        CreatePostResponse after = await fresh.Client.CreatePostAsync(new CreatePostRequest { Body = "Back" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, after.Id), ct, Patience);
    }

    [Fact]
    public async Task ACopyOfTheFolderRunningAsTheSameDeviceIsFoundAndStops()
    {
        // The copied-folder duplicate: a copy run without the move/copy question (same machine binding) writes in the
        // device's chain; when the original starts again, a friend's copy reveals it (SPEC §3.7).
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        await _world.StopAsync(alice);
        string from = Path.Combine(_world.Root, "alice");
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("daemon.lock", StringComparison.Ordinal)))
        {
            string target = Path.Combine(_world.Root, "alice-twin", Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        RunningDaemon twin = await _world.StartAgainAsync("alice-twin", machine: "alice");
        CreatePostResponse post = await twin.Client.CreatePostAsync(new CreatePostRequest { Body = "From the copy" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, post.Id), ct, Patience);
        await _world.StopAsync(twin);

        alice = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(async () => (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.DuplicateDevice, ct, Patience);
    }

    [Fact]
    public async Task AStorageDeviceKeepsFindingItsOwnerAndAFriendReadsThroughItWhileSheIsAway()
    {
        // TODO 5.10a, found by trying a box with real programs: with no relay, DHT or mDNS, a storage device lost its
        // owner as soon as the pairing's connection closed, and got no copies at all.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        Core.Encodings.IdentityKey a = Core.Encodings.IdentityKey.Parse(aliceStatus.Identity);
        CreatePostResponse first = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Before anything restarts" }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(StorageNodeTests.StorageHolds(alice, aliceStatus, storage, first.Id)), ct, Patience);

        // Restarted, it's at another port: it asks Alice where it last saw her, and she learns where it is now.
        storage = await _world.RestartAsync(storage, "alice-store");
        CreatePostResponse second = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "After the box restarted" }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(StorageNodeTests.StorageHolds(alice, aliceStatus, storage, second.Id)), ct, Patience);

        // Alice restarted, she's at another port: she knows where the box is, and calls it.
        alice = await _world.RestartAsync(alice, "alice");
        string where = $"presence/{storageStatus.Endpoint}.json";
        Core.Layout.FolderLayout bobs = new(bob.Options.Folder, Core.Encodings.IdentityKey.Parse(bobStatus.Identity));
        string known = new Core.Layout.FolderLayout(alice.Options.Folder, a).FileInFeed(a, Core.Layout.FeedName.Main, where);
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(bobs.FileInFeed(a, Core.Layout.FeedName.Main, where)) && File.ReadAllBytes(bobs.FileInFeed(a, Core.Layout.FeedName.Main, where)).AsSpan().SequenceEqual(File.ReadAllBytes(known))), ct, Patience);
        await _world.StopAsync(bob);
        CreatePostResponse third = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "While Bob was away" }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(StorageNodeTests.StorageHolds(alice, aliceStatus, storage, third.Id)), ct, Patience);

        // And now she's away: Bob comes back, and reads it through her box.
        await _world.StopAsync(alice);
        bob = await _world.StartAgainAsync("bob");
        await World.EventuallyAsync(async () => await HasAsync(bob, ct, first.Id, second.Id, third.Id), ct, Patience);
    }

    private static async Task<IReadOnlyList<string>> ChatAsync(RunningDaemon device, Status friend, CancellationToken ct)
    {
        return [.. (await device.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages.Select(m => m.Body)];
    }

    private static async Task<bool> HasAsync(RunningDaemon device, CancellationToken ct, params string[] ids)
    {
        HashSet<string> shown = [.. (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Select(p => p.Id)];
        return ids.All(shown.Contains);
    }
}

/// <summary>Real sidecars are processes: these tests run on their own, not alongside the in-memory ones.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealNetworkGroup
{
    /// <summary>The collection's name.</summary>
    public const string Name = "real network";
}
