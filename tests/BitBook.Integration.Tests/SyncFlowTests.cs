// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using BitBook.Net;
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
        File.Delete(new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, post.Path));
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
