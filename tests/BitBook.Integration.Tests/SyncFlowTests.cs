// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using BitBook.Net;
using Grpc.Core;
using MediaState = BitBook.Contracts.Daemon.V1.MediaState;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Receiving friends' feeds (TODO 2.9, with the grants of TODO 2.10): heads by query and by gossip, batches fetched and
/// verified, files by media policy, the index, and access that follows the audience.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class SyncFlowTests : IAsyncLifetime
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
    public async Task AFriendsPostArrivesVerifiedWithItsPhotoAndIsIndexed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, [.. Enumerable.Range(0, 30_000).Select(i => (byte)(i % 13))], ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Hi Bob!", AttachmentFiles = { photo } }, cancellationToken: ct);

        TimelinePost? seen = null;
        await World.EventuallyAsync(async () => (seen = (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.SingleOrDefault(p => p.Id == post.Id)) is { AttachmentsHere: 1 }, ct);
        Assert.Equal((aliceStatus.Identity, "main", "Alice", "Hi Bob!", 1u), (seen!.FeedOwner, seen.Feed, seen.AuthorName, seen.Body.TrimEnd('\n'), seen.Attachments));

        // Bob's copy of Alice's feed verifies like any received feed: every batch, record and file.
        LoadedFeed copy = await LoadCopyAsync(bob, bobStatus, aliceStatus, ct);
        Assert.Empty(copy.Problems.Select(p => $"{p.Path}: {p.Reason}"));
        Assert.Empty(copy.Missing);
        Assert.Equal("Alice", copy.Profile?.Name);

        // Alice's own timeline has her post too (own feeds are indexed when published).
        await World.EventuallyAsync(async () => (await alice.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
    }

    [Fact]
    public async Task GossipDeliversANewPostWithoutWaitingForTheNextRound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DaemonTimings slow = World.Fast with { AntiEntropy = TimeSpan.FromHours(1), AntiEntropyJitter = TimeSpan.Zero };
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", timings: slow);
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob", timings: slow);
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct);

        // Becoming friends fetches once and joins the topic; after that only gossip can bring news within the hour.
        await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(CopyDirectory(bob, bobStatus, aliceStatus))), ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string audiencePath = new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, "audience.json");
        await World.EventuallyAsync(async () => Core.State.AudienceDocument.TryParse(await File.ReadAllBytesAsync(audiencePath, ct), out Core.State.AudienceDocument? audience, out _)
            && audience.Members.Contains(IdentityKey.Parse(bobStatus.Identity))
            && ((Net.InMemory.InMemoryTransport)bob.Core.Network!).HasJoined(GossipTopic.Id(FeedName.Main.FeedId(aliceId), audience.TopicKey)), ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Fresh" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
    }

    [Fact]
    public async Task ALargeFilesPartsGoWhenTheSeedingWindowPassesAndTheFileStays()
    {
        // SPEC §14 (TODO 3.4): a friend's large file arrives as parts; with media.seeding_window_days = 0 they leave the
        // store at once, so mutual friends get them elsewhere, and only the reassembled file stays.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct))
            .Replace("\nauto_download_mb = 50\n", "\nauto_download_mb = 1024\n", StringComparison.Ordinal)
            .Replace("seeding_window_days = 14", "seeding_window_days = 0", StringComparison.Ordinal), ct);
        bob = await _world.RestartAsync(bob, "bob");

        string video = Path.Combine(_world.Root, "long.mp4");
        await using (FileStream file = new(video, FileMode.CreateNew))
        {
            file.SetLength(Core.Limits.RawBlobMaxBytes + (1024 * 1024));
        }

        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Long", AttachmentFiles = { video } }, cancellationToken: ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout aliceLayout = new(alice.Options.Folder, aliceId);
        Assert.True(FeedLoader.TryLoadDevices(aliceLayout, aliceId, out DeviceList? devices, out _));
        Core.Records.Attachment attachment = (await FeedLoader.LoadAsync(aliceLayout, aliceId, FeedName.Main, devices, null, ct)).Records.Posts.Single().Attachments.Single();

        string copy = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, FeedName.Main, attachment.Path);
        Net.InMemory.InMemoryTransport bobNet = (Net.InMemory.InMemoryTransport)bob.Core.Network!;
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(copy) && new FileInfo(copy).Length == attachment.Size && !bobNet.Holds(attachment.Hash)), ct, TimeSpan.FromSeconds(60));

        // A restart doesn't bring them back: the file is never chunked again once its window passed.
        bob = await _world.RestartAsync(bob, "bob");
        await Task.Delay(1000, ct);
        Assert.False(((Net.InMemory.InMemoryTransport)bob.Core.Network!).Holds(attachment.Hash));
        Assert.True(File.Exists(copy));
    }

    [Fact]
    public async Task MediaLeftForTheUserIsFetchedWhenAskedSmallOrLarge()
    {
        // SPEC §14 (TODO 3.5): over the auto-download limit (0 here), a photo and a large file wait; FetchMedia brings each,
        // verified, and the timeline shows them here.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("\nauto_download_mb = 50\n", "\nauto_download_mb = 0\n", StringComparison.Ordinal), ct);
        bob = await _world.RestartAsync(bob, "bob");

        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, System.Security.Cryptography.RandomNumberGenerator.GetBytes(64 * 1024), ct);
        string video = Path.Combine(_world.Root, "long.mp4");
        await using (FileStream file = new(video, FileMode.CreateNew))
        {
            file.SetLength(Core.Limits.RawBlobMaxBytes + (1024 * 1024));
        }

        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Both", AttachmentFiles = { photo, video } }, cancellationToken: ct);
        TimelinePost waiting = await PostAsync(bob, post.Id, p => p.AttachmentList.Count == 2, ct);
        Assert.All(waiting.AttachmentList, a => Assert.Equal(MediaState.Missing, a.State));

        foreach (AttachmentInfo attachment in waiting.AttachmentList)
        {
            FetchMediaResponse fetched = await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = waiting.FeedOwner, Feed = waiting.Feed, Path = attachment.Path }, cancellationToken: ct);
            Assert.Equal((long)attachment.Size, new FileInfo(fetched.Path).Length);
        }

        await PostAsync(bob, post.Id, p => p.AttachmentList.All(a => a.State == MediaState.Present) && p.AttachmentsHere == 2, ct);
        RpcException none = await Assert.ThrowsAsync<RpcException>(async () =>
            await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = waiting.FeedOwner, Feed = waiting.Feed, Path = "media/2026/11/nothing.jpg" }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, none.StatusCode);

        // With nobody to fetch from (Alice is locked), asking fails and the attachment says so.
        await File.WriteAllBytesAsync(photo, System.Security.Cryptography.RandomNumberGenerator.GetBytes(64 * 1024), ct);
        CreatePostResponse later = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Later", AttachmentFiles = { photo } }, cancellationToken: ct);
        TimelinePost unreachable = await PostAsync(bob, later.Id, p => p.AttachmentList.Count == 1, ct);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        RpcException failed = await Assert.ThrowsAsync<RpcException>(async () =>
            await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = unreachable.FeedOwner, Feed = unreachable.Feed, Path = unreachable.AttachmentList.Single().Path }, cancellationToken: ct));
        Assert.Equal(StatusCode.Unavailable, failed.StatusCode);
        await PostAsync(bob, later.Id, p => p.AttachmentList.Single().State == MediaState.Failed, ct);
    }

    [Fact]
    public async Task DownloadsAlwaysLeaveAGibibyteFree()
    {
        // TODO 3.5: with only 1 GiB and a little free, a 2 MiB photo isn't downloaded on its own and can't be asked for.
        CancellationToken ct = TestContext.Current.CancellationToken;
        _world.FreeBytes = Daemon.Sync.MediaPolicy.ReserveBytes + (1024 * 1024);
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, System.Security.Cryptography.RandomNumberGenerator.GetBytes(2 * 1024 * 1024), ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Big photo", AttachmentFiles = { photo } }, cancellationToken: ct);

        TimelinePost waiting = await PostAsync(bob, post.Id, p => p.AttachmentList.Count == 1, ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.Equal(MediaState.Missing, (await PostAsync(bob, post.Id, _ => true, ct)).AttachmentList.Single().State);
        RpcException full = await Assert.ThrowsAsync<RpcException>(async () =>
            await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = waiting.FeedOwner, Feed = waiting.Feed, Path = waiting.AttachmentList.Single().Path }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, full.StatusCode);
        Assert.Contains("free space", full.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFriendPastTheHourlyQuotaIsPausedAndTheUserTold()
    {
        // SPEC §16: Bob takes at most 8 new batches an hour from Alice here (600 normally). Becoming friends brings a few
        // (how many by the time he locks depends on timing), her next eight posts arrive in one sync; after that, fetching
        // from her pauses, and Bob's client hears of it once.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob", timings: World.Fast with { QuotaBatchesPerHour = 8 });
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = bob.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        List<string> ids = [];
        for (int i = 0; i < 8; i++)
        {
            ids.Add((await alice.Client.CreatePostAsync(new CreatePostRequest { Body = $"Post {i}" }, cancellationToken: ct)).Id);
        }

        await bob.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        foreach (string id in ids)
        {
            await PostAsync(bob, id, _ => true, ct);
        }

        CreatePostResponse ninth = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "One too many" }, cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.DoesNotContain(ninth.Id, (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Select(p => p.Id));

        SyncWarning? warning = null;
        while (warning is null && await events.ResponseStream.MoveNext(ct))
        {
            warning = events.ResponseStream.Current.SyncWarning;
        }

        Assert.Equal((SyncWarningKind.Quota, aliceStatus.Identity), (warning!.Kind, warning.Owner));
        await watching.CancelAsync();

        // The pause stays listed while it lasts (TODO 4.1, the sync screen).
        SyncWarning listed = Assert.Single((await bob.Client.ListSyncWarningsAsync(new ListSyncWarningsRequest(), cancellationToken: ct)).Warnings);
        Assert.Equal((SyncWarningKind.Quota, aliceStatus.Identity, warning.Detail), (listed.Kind, listed.Owner, listed.Detail));
        Assert.True(Rfc3339.TryParse(listed.Time, out _));
    }

    [Fact]
    public async Task AFriendsPostOlderThanTheRetentionGoesAndIsNeverFetchedAgain()
    {
        // SPEC §13 (TODO 3.6): Alice's clock is 8 months behind, so her post is 8 months old; Bob keeps 6 months and runs
        // retention every second here. It leaves his timeline and folder, and a sync doesn't bring it back.
        CancellationToken ct = TestContext.Current.CancellationToken;
        _world.ClockOffsets["alice"] = -TimeSpan.FromDays(240);
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob", timings: World.Fast with { RetentionInterval = TimeSpan.FromSeconds(1) });
        await World.MakeFriendsAsync(bob, alice, aliceStatus, ct); // Bob invites: an invite made on Alice's clock would look expired to him
        CreatePostResponse old = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Long ago" }, cancellationToken: ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string copy = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, FeedName.Main, old.Path);

        await World.EventuallyAsync(async () => !File.Exists(copy) && (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.All(p => p.Id != old.Id)
            && bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, old.Path), ct, TimeSpan.FromSeconds(30));
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task ANewFriendStartsTheAuthorsFeedFromHerSnapshot()
    {
        // SPEC §8.1, §8.4 step 2 (TODO 3.6): Alice's first batches are dated 3 days back (her clock ran behind). With a 1-day
        // snapshot interval her restarted daemon snapshots her feeds; Bob, a friend from then on, starts from the snapshot,
        // and so does Carol after Alice's next start (the manifest is seeded from the folder then).
        CancellationToken ct = TestContext.Current.CancellationToken;
        _world.ClockOffsets["alice"] = -TimeSpan.FromDays(3);
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", timings: World.Fast with { SnapshotCheckInterval = TimeSpan.FromSeconds(1) });
        CreatePostResponse old = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Before the snapshot" }, cancellationToken: ct);
        string settings = Path.Combine(alice.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("snapshot_interval_days = 30", "snapshot_interval_days = 1", StringComparison.Ordinal), ct);
        _world.ClockOffsets.Remove("alice");
        alice = await _world.RestartAsync(alice, "alice");

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string chain = Assert.Single(Directory.GetDirectories(Path.Combine(new FolderLayout(alice.Options.Folder, aliceId).FeedDirectory(aliceId, FeedName.Main), ".manifest")));
        await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(Path.Combine(chain, "snapshots"))), ct);
        await StartsFromTheSnapshotAsync("bob", "Bob");
        alice = await _world.RestartAsync(alice, "alice");
        await StartsFromTheSnapshotAsync("carol", "Carol");

        async Task StartsFromTheSnapshotAsync(string who, string name)
        {
            (RunningDaemon friend, Status friendStatus) = await _world.PersonAsync(who, name);
            await World.MakeFriendsAsync(alice, friend, friendStatus, ct);
            await PostAsync(friend, old.Id, _ => true, ct);
            string held = Path.Combine(new FolderLayout(friend.Options.Folder, IdentityKey.Parse(friendStatus.Identity)).FeedDirectory(aliceId, FeedName.Main), ".manifest", Path.GetFileName(chain));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(held, "snapshots")));
            Assert.False(File.Exists(Path.Combine(held, "batches", "1.json")));
            Assert.Empty((await LoadCopyAsync(friend, friendStatus, aliceStatus, ct)).Problems);
        }
    }

    private static async Task<TimelinePost> PostAsync(RunningDaemon daemon, string id, Func<TimelinePost, bool> condition, CancellationToken ct)
    {
        TimelinePost? found = null;
        await World.EventuallyAsync(async () =>
            (found = (await daemon.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.FirstOrDefault(p => p.Id == id)) is { } post && condition(post), ct, TimeSpan.FromSeconds(30));
        return found!;
    }

    [Fact]
    public async Task AFriendsClientSeesEachDownloadWithItsPostItsSourceAndTheConnection()
    {
        // TODO 3.7: Bob's client hears of the attachment's download from start to end: whose post, from which device and
        // whose it is, direct or relayed, with the post's and the friend's totals. ListTransfers shows nothing left after.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status _) = await _world.BefriendAsync(ct);
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = bob.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, new byte[3 * 1024 * 1024], ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Look", AttachmentFiles = { photo } }, cancellationToken: ct);

        List<TransferProgress> seen = [];
        while (seen.LastOrDefault()?.State is not (TransferState.Done or TransferState.Failed) && await events.ResponseStream.MoveNext(ct))
        {
            if (events.ResponseStream.Current.Transfer is TransferProgress transfer && transfer.RecordId == post.Id)
            {
                seen.Add(transfer);
            }
        }

        await watching.CancelAsync();
        TransferProgress done = seen[^1];
        Assert.Equal(TransferState.Active, seen[0].State);
        Assert.Equal((TransferState.Done, aliceStatus.Identity, "main"), (done.State, done.FeedOwner, done.Feed));
        Assert.Equal((aliceStatus.Endpoint, aliceStatus.Identity, ConnectionKind.Direct), (done.Provider, done.ProviderIdentity, done.Connection));
        Assert.Equal((3ul * 1024 * 1024, 3ul * 1024 * 1024), (done.BytesDone, done.BytesTotal));
        Assert.Equal((3ul * 1024 * 1024, 0u), (done.RecordTotals.BytesTotal, done.OwnerTotals.Active));
        Assert.Empty((await bob.Client.ListTransfersAsync(new ListTransfersRequest(), cancellationToken: ct)).Transfers);
    }

    [Fact]
    public async Task LargeMediaWaitsUnderTheMediaPolicy()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("auto_download_mb = 50", "auto_download_mb = 1", StringComparison.Ordinal), ct);
        bob = await _world.RestartAsync(bob, "bob");

        string big = Path.Combine(_world.Root, "big.mp4");
        await File.WriteAllBytesAsync(big, new byte[(2 * 1024 * 1024) + 1], ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Big one", AttachmentFiles = { big } }, cancellationToken: ct);

        TimelinePost? seen = null;
        await World.EventuallyAsync(async () => (seen = (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.SingleOrDefault(p => p.Id == post.Id)) is not null, ct);
        Assert.Equal((1u, 0u), (seen!.Attachments, seen.AttachmentsHere));
        LoadedFeed copy = await LoadCopyAsync(bob, bobStatus, aliceStatus, ct);
        Assert.Empty(copy.Problems);
        Assert.Single(copy.Missing); // known from its batch, not downloaded
    }

    [Fact]
    public async Task AnAuthorsDeletionReachesTheFriendsCopy()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Oops" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        // Alice deletes it by hand (TODO 2.8): a delete record and a removal, which Bob's device follows.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        PatientFile.Delete(new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, post.Path));
        await World.EventuallyAsync(async () => !(await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        Assert.False(File.Exists(bobLayout.FileInFeed(aliceId, FeedName.Main, post.Path)));
        Assert.False(bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, post.Path)); // the author's removal, not a purge
        Assert.Empty((await LoadCopyAsync(bob, bobStatus, aliceStatus, ct)).Problems);
    }

    [Fact]
    public async Task AccessEndsWithTheFriendship()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse before = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Before" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == before.Id), ct);

        await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        CreatePostResponse after = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "After" }, cancellationToken: ct);
        Assert.Equal(0u, (await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct)).FriendsReached);
        await Task.Delay(1000, ct);
        Assert.DoesNotContain((await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts, p => p.Id == after.Id);

        // Even asked directly from Bob's device, Alice's answers nothing, and her new post's blobs are no longer his to fetch.
        INetworkTransport bobNet = bob.Core.Network!;
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        NetworkException closed = await Assert.ThrowsAsync<NetworkException>(() => bobNet.RequestAsync(aliceEndpoint, new HeadsQuery(IdentityKey.Parse(aliceStatus.Identity), null).ToBytes(), null, TimeSpan.FromSeconds(5), ct));
        Assert.Contains("without a reply", closed.Message, StringComparison.Ordinal); // a stranger again: HEADS_QUERY isn't stranger-allowed
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FeedFile record = (await LoadMainAsync(alice, aliceId, ct)).Files.Single(f => f.Path == after.Path);
        await Assert.ThrowsAsync<NetworkException>(() => bobNet.FetchBytesAsync(record.Hash, [aliceEndpoint], 1024 * 1024, ct));
    }

    [Fact]
    public async Task OnlyFriendsAreAnsweredAndOnlyWithWhatTheyMayRead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        byte[] reply = await bob.Core.Network!.RequestAsync(EndpointKey.Parse(aliceStatus.Endpoint), new HeadsQuery(aliceId, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out Core.Formats.JsonObject? message, out string? type, out _));
        Assert.Equal(HeadsReply.Type, type);
        Assert.True(HeadsReply.TryRead(message, aliceId, out HeadsReply? heads, out string? error), error);
        Assert.Equal(["main"], heads.Feeds.Select(f => f.Name.Name)); // never the self feed
        Assert.NotEmpty(heads.Feeds.Single().Heads);
    }

    private static string CopyDirectory(RunningDaemon bob, Status bobStatus, Status aliceStatus)
    {
        return new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FeedDirectory(IdentityKey.Parse(aliceStatus.Identity), FeedName.Main);
    }

    private static async Task<LoadedFeed> LoadCopyAsync(RunningDaemon bob, Status bobStatus, Status aliceStatus, CancellationToken ct)
    {
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout layout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        Assert.True(FeedLoader.TryLoadDevices(layout, aliceId, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, aliceId, FeedName.Main, devices, null, ct);
    }

    private static async Task<LoadedFeed> LoadMainAsync(RunningDaemon daemon, IdentityKey identity, CancellationToken ct)
    {
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
    }
}
