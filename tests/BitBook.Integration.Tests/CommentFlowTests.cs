// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Comments and reactions (SPEC §6.4, TODO 2.14): written to the outbox to the post's author, copied unchanged into the
/// author's feed with the commenter's device list, and so seen, verified, by everyone who sees the post.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class CommentFlowTests : IAsyncLifetime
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
    public async Task ACommentReachesEveryoneWhoSeesThePostEvenStrangersToTheCommenter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct); // Carol and Bob aren't friends
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Holiday!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        CommentResponse comment = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Looks great" }, cancellationToken: ct);
        await bob.Client.ReactAsync(new ReactRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = "👍" }, cancellationToken: ct);

        foreach (RunningDaemon who in new[] { alice, carol, bob })
        {
            await World.EventuallyAsync(async () => await CommentsAsync(who, aliceStatus, post, ct) is { Comments.Count: 1, Reactions.Count: 1 }, ct);
            CommentsResponse seen = await CommentsAsync(who, aliceStatus, post, ct);
            Assert.Equal((bobStatus.Identity, comment.Id, "Looks great"), (seen.Comments[0].Author, seen.Comments[0].Id, seen.Comments[0].Body.TrimEnd('\n')));
            Assert.Equal(("👍", 1u), (seen.Reactions[0].Reaction, seen.Reactions[0].Count));
        }

        // The copies carry their origin and verify, at Alice's and at Carol's, through authors/<bob>.json.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey bobId = IdentityKey.Parse(bobStatus.Identity);
        foreach ((RunningDaemon who, Status whoStatus) in new[] { (alice, aliceStatus), (carol, carolStatus) })
        {
            LoadedFeed main = await LoadAliceMainAsync(who, whoStatus, aliceId, ct);
            Assert.Empty(main.Problems.Select(p => $"{p.Path}: {p.Reason}"));
            Assert.Contains(bobId, main.AuthorDevices.Keys);
            MergedFile copied = main.Merge.Files[RecordValidator.ExpectedPath(RecordKind.Comment, Ulid.Parse(comment.Id))!];
            Assert.Equal(FeedName.ChatTo(aliceId).FeedId(bobId), copied.Origin.Feed);
        }

        TimelinePost atCarol = (await carol.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Single(p => p.Id == post.Id);
        Assert.Equal((1u, 1u), (atCarol.Comments, atCarol.Reactions));
    }

    [Fact]
    public async Task ACommentRemovedByThePostsAuthorIsNeverCopiedBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Opinions?" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        CommentResponse rude = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Rude remark" }, cancellationToken: ct);

        // Wait for the copy in Alice's feed itself: her comment list may show Bob's outbox copy before that.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string path = RecordValidator.ExpectedPath(RecordKind.Comment, Ulid.Parse(rude.Id))!;
        string copy = new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, path);
        await World.EventuallyAsync(async () => File.Exists(copy) && (await CommentsAsync(alice, aliceStatus, post, ct)).Comments.Count == 1, ct);

        // Alice deletes the copy by hand (TODO 2.8): someone else's record is removed from her feed, not "deleted".
        PatientFile.Delete(copy);
        await World.EventuallyAsync(async () => (await LoadAliceMainAsync(alice, aliceStatus, aliceId, ct)).Merge.Tombstones.Contains(path)
            && (await CommentsAsync(alice, aliceStatus, post, ct)).Comments.Count == 0, ct);

        // Bob's outbox still has it, and syncs keep bringing it: it stays out.
        await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Sorry" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await CommentsAsync(alice, aliceStatus, post, ct)).Comments.Count == 1, ct);
        Assert.Equal("Sorry", (await CommentsAsync(alice, aliceStatus, post, ct)).Comments.Single().Body.TrimEnd('\n'));
        // Her feed settles with the new copy and without the removed one (a copy may be mid-write when "Sorry" shows).
        await World.EventuallyAsync(async () => await LoadAliceMainAsync(alice, aliceStatus, aliceId, ct) is { Problems.Count: 0 } main
            && main.Merge.Tombstones.Contains(path) && main.Records.Comments.Count == 1, ct);
    }

    [Fact]
    public async Task OwnPostsTakeCommentsDirectlyAndStrangersPostsNone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (_, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Mine" }, cancellationToken: ct);
        await alice.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Adding a note" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await CommentsAsync(bob, aliceStatus, post, ct)).Comments.Count == 1, ct);

        Assert.Equal(StatusCode.FailedPrecondition, await RefusedAsync(() => alice.Client.CommentAsync(new CommentRequest { PostAuthor = daveStatus.Identity, PostId = post.Id, Body = "?" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => bob.Client.ReactAsync(new ReactRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = new string('x', 33) }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = Ulid.New(DateTimeOffset.UtcNow).ToString(), Body = "?" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = "nope", Body = "?" }, cancellationToken: ct).ResponseAsync));
    }

    [Fact]
    public async Task ACopyRemovedByHandIsNotFetchedBackFromAFriendBeforeTheWatcherLooks()
    {
        // Friends are asked for this identity's main every round (SPEC §3.7). A file this device's own chain added and that
        // was removed by hand must not come back from a friend's copy before the watcher turns it into a removal; Alice's
        // watcher waits 3 s here, so the syncs surely come first (a race found under load, TODO 2.16g).
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", timings: World.Fast with { WatchQuiet = TimeSpan.FromSeconds(3) });
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Opinions?" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        CommentResponse rude = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Rude remark" }, cancellationToken: ct);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string path = RecordValidator.ExpectedPath(RecordKind.Comment, Ulid.Parse(rude.Id))!;
        string copy = new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(copy)), ct);

        // Bob must hold Alice's batch with the copy, so his answer names it.
        string bobsCopy = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, FeedName.Main, path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(bobsCopy)), ct);

        PatientFile.Delete(copy);
        await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(File.Exists(copy));
        await World.EventuallyAsync(async () => (await LoadAliceMainAsync(alice, aliceStatus, aliceId, ct)).Merge.Tombstones.Contains(path), ct);
    }

    private static async Task<CommentsResponse> CommentsAsync(RunningDaemon who, Status author, CreatePostResponse post, CancellationToken ct)
    {
        return await who.Client.CommentsAsync(new CommentsRequest { PostAuthor = author.Identity, PostId = post.Id }, cancellationToken: ct);
    }

    private static async Task<LoadedFeed> LoadAliceMainAsync(RunningDaemon who, Status whoStatus, IdentityKey aliceId, CancellationToken ct)
    {
        FolderLayout layout = new(who.Options.Folder, IdentityKey.Parse(whoStatus.Identity));
        Assert.True(FeedLoader.TryLoadDevices(layout, aliceId, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, aliceId, FeedName.Main, devices, null, ct);
    }

    private static async Task<StatusCode> RefusedAsync(Func<Task> call)
    {
        return (await Assert.ThrowsAsync<RpcException>(call)).StatusCode;
    }
}
