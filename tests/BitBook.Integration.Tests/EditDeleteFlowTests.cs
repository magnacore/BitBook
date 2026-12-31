// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>Edits and deletes from the API (SPEC §6.6, TODO 2.15): posts, chat messages, comments and reactions.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class EditDeleteFlowTests : IAsyncLifetime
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
    public async Task AnEditedPostReachesFriendsWithItsNewAttachmentsAndADeletedOneLeaves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "v1", AttachmentFiles = { await FileAsync("one.jpg", 1, ct), await FileAsync("two.jpg", 2, ct) } }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await PostAtAsync(bob, post.Id, ct)) is { AttachmentsHere: 2 }, ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string one = (await LoadAsync(alice, aliceStatus, aliceId, ct)).Records.Posts.Single().Attachments[0].Path;

        // Keep one.jpg, drop two.jpg, add three.jpg, new text.
        await alice.Client.EditRecordAsync(new EditRecordRequest { Id = post.Id, Body = "v2", KeepAttachments = { one }, AttachmentFiles = { await FileAsync("three.jpg", 3, ct) } }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is { Body: "v2", Edited: true, Attachments: 2, AttachmentsHere: 2 }, ct);
        LoadedFeed copy = await LoadAsync(bob, bobStatus, aliceId, ct);
        Assert.Empty(copy.Problems);
        Assert.Equal(["one.jpg", "three.jpg"], copy.Records.Posts.Single().Attachments.Select(a => Path.GetFileName(a.Path)));
        Assert.DoesNotContain(copy.Files, f => f.Path.EndsWith("two.jpg", StringComparison.Ordinal)); // the author removed it
        Assert.Single(Directory.GetFiles(Path.Combine(alice.Options.Folder, ".local", "trash"), "two.jpg", SearchOption.AllDirectories));

        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = post.Id }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is null, ct);
        copy = await LoadAsync(bob, bobStatus, aliceId, ct);
        Assert.Empty(copy.Problems);
        Assert.DoesNotContain(copy.Files, f => f.Path.StartsWith("media/", StringComparison.Ordinal));
        Assert.Equal(StatusCode.FailedPrecondition, await RefusedAsync(() => alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = post.Id }, cancellationToken: ct).ResponseAsync));
    }

    [Fact]
    public async Task ChatMessagesCanBeEditedAndDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        SendChatResponse message = await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "See you at 5" }, cancellationToken: ct);
        await alice.Client.EditRecordAsync(new EditRecordRequest { Id = message.Id, Body = "See you at 6" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAtAsync(bob, aliceStatus, ct)).SingleOrDefault() is { Body: "See you at 6", Edited: true }, ct);

        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = message.Id }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAtAsync(bob, aliceStatus, ct)).Count == 0, ct);

        // Alice's own index follows her delete in the background too.
        await World.EventuallyAsync(async () => (await ChatAtAsync(alice, bobStatus, ct)).Count == 0, ct);
    }

    [Fact]
    public async Task ACommentsEditAndDeleteAndAnUnreactionReachEveryoneThroughThePostsAuthor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Dinner?" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is not null, ct);
        CommentResponse comment = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Yes at 7" }, cancellationToken: ct);
        CommentResponse reaction = await bob.Client.ReactAsync(new ReactRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = "🍝" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await CommentsAtAsync(carol, aliceStatus, post, ct) is { Comments.Count: 1, Reactions.Count: 1 }, ct);

        await bob.Client.EditRecordAsync(new EditRecordRequest { Id = comment.Id, Body = "Yes at 8" }, cancellationToken: ct);
        await bob.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = reaction.Id }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await CommentsAtAsync(carol, aliceStatus, post, ct) is { Comments: [{ Body: "Yes at 8", Edited: true }], Reactions.Count: 0 }, ct);

        await bob.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = comment.Id }, cancellationToken: ct);
        foreach (RunningDaemon who in new[] { alice, carol, bob })
        {
            await World.EventuallyAsync(async () => (await CommentsAtAsync(who, aliceStatus, post, ct)).Comments.Count == 0, ct);
        }

        // The copied comment and reaction left Alice's feed with their deletes (SPEC §6.6), for Carol's copy too.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        foreach ((RunningDaemon who, IdentityKey self) in new[] { (alice, aliceId), (carol, IdentityKey.Parse(carolStatus.Identity)) })
        {
            FolderLayout layout = new(who.Options.Folder, self);
            await World.EventuallyAsync(() => Task.FromResult(new[] { (Core.Records.RecordKind.Comment, comment.Id), (Core.Records.RecordKind.Reaction, reaction.Id) }
                .All(r => !File.Exists(layout.FileInFeed(aliceId, FeedName.Main, Core.Records.RecordValidator.ExpectedPath(r.Item1, Ulid.Parse(r.Item2))!)))), ct);
        }
    }

    [Fact]
    public async Task YourOwnReactionsAreRememberedCountedOnceAndTakenBack()
    {
        // TODO 5.24: the daemon knows which reactions are yours, so a client shows them after a restart too.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "The lake" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is not null, ct);
        ReactRequest heart = new() { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = "❤" };

        // Two at once can both be written (as older builds did); they count as one person.
        await Task.WhenAll(bob.Client.ReactAsync(heart, cancellationToken: ct).ResponseAsync, bob.Client.ReactAsync(heart, cancellationToken: ct).ResponseAsync);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is { Reactions: 1, OwnReactions: ["❤"] }, ct);
        await World.EventuallyAsync(async () => await PostAtAsync(alice, post.Id, ct) is { Reactions: 1, OwnReactions.Count: 0 }, ct);
        PostReaction shown = Assert.Single((await CommentsAtAsync(bob, aliceStatus, post, ct)).Reactions);
        Assert.Equal(("❤", 1u, true), (shown.Reaction, shown.Count, shown.Own));
        Assert.False(Assert.Single((await CommentsAtAsync(alice, aliceStatus, post, ct)).Reactions).Own);

        // Once it's known, the same reaction again is the one there is; another is another.
        CommentResponse same = await bob.Client.ReactAsync(heart, cancellationToken: ct);
        Assert.Equal(same.Id, (await bob.Client.ReactAsync(heart, cancellationToken: ct)).Id);
        await bob.Client.ReactAsync(new ReactRequest(heart) { Reaction = "👍" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(alice, post.Id, ct) is { Reactions: 2 }, ct);

        // Taking it back removes every copy of that reaction, and only that one, at both ends.
        Assert.InRange((await bob.Client.UnreactAsync(heart, cancellationToken: ct)).Removed, 1u, 2u);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is { Reactions: 1, OwnReactions: ["👍"] }, ct);
        await World.EventuallyAsync(async () => await PostAtAsync(alice, post.Id, ct) is { Reactions: 1 }, ct);
        Assert.Equal(0u, (await bob.Client.UnreactAsync(heart, cancellationToken: ct)).Removed);

        // On one's own post too, straight away and with nothing to take back at first.
        Assert.Equal(0u, (await alice.Client.UnreactAsync(heart, cancellationToken: ct)).Removed);
        await alice.Client.ReactAsync(heart, cancellationToken: ct);
        Assert.Equal(1u, (await alice.Client.UnreactAsync(heart, cancellationToken: ct)).Removed);
        await World.EventuallyAsync(async () => await PostAtAsync(alice, post.Id, ct) is { Reactions: 1, OwnReactions.Count: 0 }, ct);
    }

    [Fact]
    public async Task OnlyOwnLiveRecordsCanBeChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Mine" }, cancellationToken: ct);
        CommentResponse reaction = await alice.Client.ReactAsync(new ReactRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = "!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await PostAtAsync(bob, post.Id, ct) is not null, ct);

        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => bob.Client.EditRecordAsync(new EditRecordRequest { Id = post.Id, Body = "hijack" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => bob.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = post.Id }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.EditRecordAsync(new EditRecordRequest { Id = reaction.Id, Body = "?" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.EditRecordAsync(new EditRecordRequest { Id = post.Id, Body = "x", KeepAttachments = { "media/none.jpg" } }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = "nope" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal("Mine", (await PostAtAsync(bob, post.Id, ct))!.Body.TrimEnd('\n'));
    }

    private async Task<string> FileAsync(string name, int seed, CancellationToken ct)
    {
        string directory = Path.Combine(_world.Root, "files", seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(path, [.. Enumerable.Range(0, 5_000).Select(i => (byte)((i * seed) % 251))], ct);
        return path;
    }

    private static async Task<TimelinePost?> PostAtAsync(RunningDaemon who, string id, CancellationToken ct)
    {
        TimelinePost? post = (await who.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.SingleOrDefault(p => p.Id == id);
        return post is null ? null : post.Clone() is TimelinePost copy ? WithTrimmedBody(copy) : null;
    }

    private static TimelinePost WithTrimmedBody(TimelinePost post)
    {
        post.Body = post.Body.TrimEnd('\n');
        return post;
    }

    private static async Task<List<ChatMessage>> ChatAtAsync(RunningDaemon who, Status friend, CancellationToken ct)
    {
        return [.. (await who.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages.Select(m =>
        {
            m.Body = m.Body.TrimEnd('\n');
            return m;
        })];
    }

    private static async Task<CommentsResponse> CommentsAtAsync(RunningDaemon who, Status author, CreatePostResponse post, CancellationToken ct)
    {
        CommentsResponse response = await who.Client.CommentsAsync(new CommentsRequest { PostAuthor = author.Identity, PostId = post.Id }, cancellationToken: ct);
        foreach (PostComment comment in response.Comments)
        {
            comment.Body = comment.Body.TrimEnd('\n');
        }

        return response;
    }

    private static async Task<LoadedFeed> LoadAsync(RunningDaemon who, Status whoStatus, IdentityKey owner, CancellationToken ct)
    {
        FolderLayout layout = new(who.Options.Folder, IdentityKey.Parse(whoStatus.Identity));
        Assert.True(FeedLoader.TryLoadDevices(layout, owner, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, owner, FeedName.Main, devices, null, ct);
    }

    private static async Task<StatusCode> RefusedAsync(Func<Task> call)
    {
        return (await Assert.ThrowsAsync<RpcException>(call)).StatusCode;
    }
}
