// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Daemon.Tests;
using BitBook.Net;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The publishing pipeline (TODO 2.7): record → sign → media → batch → head → blobs → <c>HEAD_ANNOUNCE</c>. Fetching
/// is TODO 2.9 and read grants are TODO 2.10, so the friend's side is played here by the test, on the friend's own
/// network: it joins the topic and fetches with a grant the test gives.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class PublishingFlowTests : IAsyncLifetime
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
    public async Task APostReachesAFriendAsAnAnnouncementAndBlobs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        INetworkTransport bobNet = bob.Core.Network!;
        Key32 mainId = FeedName.Main.FeedId(aliceId);
        ChannelReader<HeadAnnounce> announced = await ListenAsync(bobNet, mainId, await TopicKeyAsync(alice, aliceStatus, ct), aliceEndpoint, ct);

        string photo = Path.Combine(_world.Root, "beach.jpg");
        await File.WriteAllBytesAsync(photo, [.. Enumerable.Range(0, 70_000).Select(i => (byte)(i % 199))], ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "At the *beach*.", AttachmentFiles = { photo } }, cancellationToken: ct);
        Assert.True(File.Exists(photo)); // copied, never moved

        // Bob's device hears the new head at once, verified, for Alice's main feed and the post's batch.
        HeadAnnounce head = await announced.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((mainId, aliceId, (long)post.Seq), (head.Head.Feed, head.Head.Owner, head.Head.Seq));

        // The folder verifies like a received feed, and holds the post with its attachment.
        LoadedFeed main = await LoadMainAsync(alice, aliceId, ct);
        Assert.Empty(main.Problems);
        RecordView view = Assert.Single(main.Records.Posts, v => v.Record.Id.ToString() == post.Id);
        PostRecord record = Assert.IsType<PostRecord>(view.Record);
        Assert.Equal("At the *beach*.", view.Body.TrimEnd('\n'));
        Attachment attachment = Assert.Single(view.Attachments);
        Assert.Equal(("image/jpeg", BlobKind.Raw, 70_000L), (attachment.Mime, attachment.Blob, attachment.Size));
        Assert.Equal($"media/{FeedPaths.YearMonth(record.Id)}/{record.Id}/beach.jpg", attachment.Path);

        // With a read grant (TODO 2.10 gives it), Bob fetches the record, the photo and the batch from Alice.
        FolderLayout layout = new(alice.Options.Folder, aliceId);
        await alice.Core.Network!.SetFeedAccessAsync(mainId, [EndpointKey.Parse(bobStatus.Endpoint)], ct);
        FeedFile recordFile = main.Files.Single(f => f.Path == post.Path);
        Assert.Equal(
            await File.ReadAllBytesAsync(layout.FileInFeed(aliceId, FeedName.Main, post.Path), ct),
            await bobNet.FetchBytesAsync(recordFile.Hash, [aliceEndpoint], Limits.RecordFileBytes, ct));
        Assert.Equal(attachment.Size, (await bobNet.FetchBytesAsync(attachment.Hash, [aliceEndpoint], 4 * 1024 * 1024, ct)).Length);
        Assert.True(Batch.TryParse(await bobNet.FetchBytesAsync(head.Head.BatchHash, [aliceEndpoint], Limits.BatchBytes, ct), out Batch? batch, out _));
        Assert.Contains(batch.Ops, o => o.Path == post.Path);

        // What Init published before the network ran is seeded too, and the grant is per feed: the self feed stays closed.
        FeedFile profile = main.Files.Single(f => f.Path == "profile.md");
        await World.EventuallyAsync(async () => await TryFetchAsync(bobNet, profile.Hash, aliceEndpoint, ct) is not null, ct);
        Assert.True(FeedLoader.TryLoadDevices(layout, aliceId, out DeviceList? devices, out _));
        LoadedFeed self = await FeedLoader.LoadAsync(layout, aliceId, FeedName.Self, devices, null, ct);
        FeedFile selfEvent = self.Files.First(f => f.Path.StartsWith("events/", StringComparison.Ordinal));
        Assert.Null(await TryFetchAsync(bobNet, selfEvent.Hash, aliceEndpoint, ct));
    }

    [Fact]
    public async Task LargeAttachmentsBecomeHashSequencesAndSameNamesAreNumbered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        string video = Path.Combine(_world.Root, "trip.mp4");
        await using (FileStream file = new(video, FileMode.CreateNew))
        {
            file.SetLength(Limits.RawBlobMaxBytes + 4096); // sparse: just over the threshold
        }

        Directory.CreateDirectory(Path.Combine(_world.Root, "other"));
        string sameName = Path.Combine(_world.Root, "other", "trip.mp4");
        await File.WriteAllTextAsync(sameName, "a short clip", ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { AttachmentFiles = { video, sameName } }, cancellationToken: ct);

        IdentityKey identity = IdentityKey.Parse(status.Identity);
        LoadedFeed main = await LoadMainAsync(alice, identity, ct);
        Assert.Empty(main.Problems); // the loader checks a hash sequence's file in parts
        PostRecord record = Assert.IsType<PostRecord>(Assert.Single(main.Records.Posts, v => v.Record.Id.ToString() == post.Id).Record);
        Assert.Equal((BlobKind.HashSeq, (long?)Limits.PartSizeBytes, "video/mp4"), (record.Attachments[0].Blob, record.Attachments[0].PartSize, record.Attachments[0].Mime));
        Assert.NotEqual(record.Attachments[0].FileHash, record.Attachments[0].Hash);
        Assert.Equal((BlobKind.Raw, $"media/{FeedPaths.YearMonth(record.Id)}/{record.Id}/2-trip.mp4"), (record.Attachments[1].Blob, record.Attachments[1].Path));
        Assert.Empty(Directory.GetFiles(Path.Combine(alice.Options.Folder, ".local", "tmp")));
    }

    [Fact]
    public async Task BadPostsAreRefusedAndLeaveNothingBehind()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllTextAsync(photo, "jpeg", ct);

        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(alice, new CreatePostRequest { Body = "hi", Audience = "aud-nobody" }, ct));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(alice, new CreatePostRequest { Body = "hi", Audience = "self" }, ct));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(alice, new CreatePostRequest { Body = "  " }, ct));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(alice, new CreatePostRequest { Body = new string('x', Limits.PostBodyBytes + 1) }, ct));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(alice, new CreatePostRequest { Body = "hi", AttachmentFiles = { photo, Path.Combine(_world.Root, "missing.jpg") } }, ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(alice.Options.Folder, ".local", "tmp")));
        Assert.False(Directory.Exists(Path.Combine(alice.Options.Folder, "feeds", "main", "media")));

        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.Equal(StatusCode.FailedPrecondition, await RefusedAsync(alice, new CreatePostRequest { Body = "hi" }, ct));
        Assert.Empty((await LoadMainAsync(alice, IdentityKey.Parse(status.Identity), ct)).Records.Posts);
    }

    [Fact]
    public async Task RemovingAFriendMovesTheFeedToANewTopic()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await carol.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = carolStatus.Identity }, cancellationToken: ct);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        Key32 mainId = FeedName.Main.FeedId(aliceId);
        ChannelReader<HeadAnnounce> oldTopic = await ListenAsync(carol.Core.Network!, mainId, await TopicKeyAsync(alice, aliceStatus, ct), aliceEndpoint, ct);

        // Removing Bob rotates main's topic key: Alice leaves the old topic, so what she posts next isn't heard there.
        await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        while (oldTopic.TryRead(out _))
        {
            // Announcements from before the move.
        }

        ChannelReader<HeadAnnounce> newTopic = await ListenAsync(carol.Core.Network!, mainId, await TopicKeyAsync(alice, aliceStatus, ct), aliceEndpoint, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Just us now." }, cancellationToken: ct);
        Assert.Equal((long)post.Seq, (await newTopic.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct)).Head.Seq);
        Assert.False(oldTopic.TryRead(out _));
    }

    [Fact]
    public async Task WithDownscalingOnALargerVideoIsPostedAs1080pAndTheOriginalStays()
    {
        // TODO 3.2, media.downscale_video_1080p: a 1440p .mov goes out as a 1080p .mp4; the user's file isn't touched.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string video = Path.Combine(_world.Root, "trip.mov");
        try
        {
            using System.Diagnostics.Process? ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
            {
                ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=2560x1440:rate=25", "-t", "2", "-pix_fmt", "yuv420p", "-y", video },
                UseShellExecute = false,
            });
            await ffmpeg!.WaitForExitAsync(ct);
            Assert.SkipUnless(ffmpeg.ExitCode == 0, "FFmpeg isn't installed here.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("FFmpeg isn't installed here.");
        }

        byte[] original = await File.ReadAllBytesAsync(video, ct);
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        string settings = Path.Combine(alice.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("downscale_video_1080p = false", "downscale_video_1080p = true", StringComparison.Ordinal), ct);
        alice = await _world.RestartAsync(alice, "alice");

        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Trip", AttachmentFiles = { video } }, cancellationToken: ct);
        Attachment attachment = Assert.Single((await LoadMainAsync(alice, IdentityKey.Parse(aliceStatus.Identity), ct)).Records.Posts.Single().Attachments);
        Assert.EndsWith("/trip.mp4", attachment.Path, StringComparison.Ordinal);
        Assert.Equal("video/mp4", attachment.Mime);
        Assert.True(attachment.Size < original.Length);
        Assert.Equal(original, await File.ReadAllBytesAsync(video, ct));
    }

    [Fact]
    public async Task APhotoGetsAThumbnailThatFriendsAlwaysFetch()
    {
        // SPEC §6.8, §14 (TODO 3.1): the author's FFmpeg makes a WebP thumbnail beside the photo; Bob fetches it even when
        // the photo itself waits for him to ask (his auto-download limit is 0 here).
        CancellationToken ct = TestContext.Current.CancellationToken;
        string photo = Path.Combine(_world.Root, "beach.jpg");
        try
        {
            using System.Diagnostics.Process? ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ffmpeg")
            {
                ArgumentList = { "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=2000x1500", "-frames:v", "1", "-y", photo },
                UseShellExecute = false,
            });
            await ffmpeg!.WaitForExitAsync(ct);
            Assert.SkipUnless(ffmpeg.ExitCode == 0, "FFmpeg isn't installed here.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("FFmpeg isn't installed here.");
        }

        await using World world = new() { Thumbnails = true };
        await world.InitializeAsync();
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await world.BefriendAsync(ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("\nauto_download_mb = 50\n", "\nauto_download_mb = 0\n", StringComparison.Ordinal), ct);
        bob = await world.RestartAsync(bob, "bob");

        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Beach", AttachmentFiles = { photo } }, cancellationToken: ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        Attachment attachment = Assert.Single((await LoadMainAsync(alice, aliceId, ct)).Records.Posts.Single().Attachments);
        Assert.NotNull(attachment.Thumb);
        Assert.StartsWith(attachment.Path[..attachment.Path.LastIndexOf('/')], attachment.Thumb, StringComparison.Ordinal);

        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        string thumb = bobLayout.FileInFeed(aliceId, FeedName.Main, attachment.Thumb);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(thumb)), ct);
        Assert.True(Daemon.Media.FfmpegThumbnails.IsWebP(await File.ReadAllBytesAsync(thumb, ct)));
        Assert.False(File.Exists(bobLayout.FileInFeed(aliceId, FeedName.Main, attachment.Path)));
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
    }

    /// <summary>Joins a feed's topic on <paramref name="network"/> and collects the verified announcements heard there.</summary>
    private static async Task<ChannelReader<HeadAnnounce>> ListenAsync(INetworkTransport network, Key32 feedId, Key32 topicKey, EndpointKey bootstrap, CancellationToken ct)
    {
        Key32 topic = GossipTopic.Id(feedId, topicKey);
        Channel<HeadAnnounce> heard = Channel.CreateUnbounded<HeadAnnounce>();
        IAsyncEnumerable<NetworkEvent> events = network.SubscribeAsync(ct);
        _ = Task.Run(async () =>
        {
            await foreach (NetworkEvent item in events)
            {
                if (item is GossipReceived g && g.TopicId == topic && HeadAnnounce.TryParse(g.Message.Span, out HeadAnnounce? announce, out _))
                {
                    heard.Writer.TryWrite(announce);
                }
            }
        }, ct);
        await network.JoinTopicAsync(topic, [bootstrap], ct);
        return heard.Reader;
    }

    private static async Task<Key32> TopicKeyAsync(RunningDaemon daemon, Status status, CancellationToken ct)
    {
        return (await World.MainAudienceAsync(daemon, status, ct)).TopicKey;
    }

    private static async Task<LoadedFeed> LoadMainAsync(RunningDaemon daemon, IdentityKey identity, CancellationToken ct)
    {
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
    }

    private static async Task<byte[]?> TryFetchAsync(INetworkTransport network, HashValue hash, EndpointKey provider, CancellationToken ct)
    {
        try
        {
            return await network.FetchBytesAsync(hash, [provider], 4 * 1024 * 1024, ct);
        }
        catch (NetworkException)
        {
            return null;
        }
    }

    private static async Task<StatusCode> RefusedAsync(RunningDaemon daemon, CreatePostRequest request, CancellationToken ct)
    {
        return (await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.CreatePostAsync(request, cancellationToken: ct))).StatusCode;
    }
}
