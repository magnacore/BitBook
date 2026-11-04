// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The reading half of the API (TODO 4.1): one record by its key, search, read markers and unread counts, profiles,
/// when each friend was last synced, and the kept sync warnings.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ReadingApiTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AFriendsPostIsFoundSearchedReadAndTheirProfileAndSyncTimeShow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse first = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "A walrus on the beach" }, cancellationToken: ct);
        CreatePostResponse second = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Then a seagull" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Count(p => p.Author == aliceStatus.Identity) == 2, ct);
        CommentResponse comment = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = first.Id, Body = "What a walrus" }, cancellationToken: ct);

        // One record by its key, whatever its kind.
        TimelinePost post = await bob.Client.GetRecordAsync(new GetRecordRequest { Author = aliceStatus.Identity, Id = first.Id }, cancellationToken: ct);
        Assert.Equal(("A walrus on the beach", "post", "main"), (post.Body, post.Kind, post.Feed));
        await World.EventuallyAsync(async () => (await FindAsync(bob, bobStatus.Identity, comment.Id, ct))?.Kind == "comment", ct);
        RpcException missing = await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.GetRecordAsync(new GetRecordRequest { Author = aliceStatus.Identity, Id = comment.Id }, cancellationToken: ct));
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);

        // Search: plain words over posts and comments.
        SearchResponse found = await bob.Client.SearchAsync(new SearchRequest { Words = "walrus" }, cancellationToken: ct);
        Assert.Equal([comment.Id, first.Id], found.Results.Select(r => r.Id));
        Assert.Empty((await bob.Client.SearchAsync(new SearchRequest { Words = "penguin" }, cancellationToken: ct)).Results);

        // Unread until marked read; a marker never moves back.
        Assert.Equal(2u, Unread(await bob.Client.UnreadAsync(new UnreadRequest(), cancellationToken: ct), aliceStatus));
        Assert.True((await bob.Client.MarkReadAsync(new MarkReadRequest { FeedOwner = aliceStatus.Identity, Feed = "main", Upto = first.Id }, cancellationToken: ct)).Moved);
        Assert.False((await bob.Client.MarkReadAsync(new MarkReadRequest { FeedOwner = aliceStatus.Identity, Feed = "main", Upto = first.Id }, cancellationToken: ct)).Moved);
        await World.EventuallyAsync(async () => Unread(await bob.Client.UnreadAsync(new UnreadRequest(), cancellationToken: ct), aliceStatus) == 1, ct);
        await bob.Client.MarkReadAsync(new MarkReadRequest { FeedOwner = aliceStatus.Identity, Feed = "main", Upto = second.Id }, cancellationToken: ct);
        await World.EventuallyAsync(async () => Unread(await bob.Client.UnreadAsync(new UnreadRequest(), cancellationToken: ct), aliceStatus) == 0, ct);
        Assert.Empty((await alice.Client.UnreadAsync(new UnreadRequest(), cancellationToken: ct)).Feeds); // own posts are never unread

        // Profiles, own and a friend's; nobody else's is held.
        Assert.Equal("Alice", (await bob.Client.GetProfileAsync(new GetProfileRequest { Identity = aliceStatus.Identity }, cancellationToken: ct)).Name);
        Assert.Equal("Bob", (await bob.Client.GetProfileAsync(new GetProfileRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Name);
        (_, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        Assert.Equal(StatusCode.NotFound, (await Assert.ThrowsAsync<RpcException>(async () => await bob.Client.GetProfileAsync(new GetProfileRequest { Identity = carolStatus.Identity }, cancellationToken: ct))).StatusCode);

        // When Alice was last synced; no warnings.
        await World.EventuallyAsync(async () => (await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Single().LastSynced.Length > 0, ct);
        Assert.Empty((await bob.Client.ListSyncWarningsAsync(new ListSyncWarningsRequest(), cancellationToken: ct)).Warnings);
    }

    private static async Task<TimelinePost?> FindAsync(RunningDaemon daemon, string author, string id, CancellationToken ct)
    {
        try
        {
            return await daemon.Client.GetRecordAsync(new GetRecordRequest { Author = author, Id = id }, cancellationToken: ct);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }

    private static uint Unread(UnreadResponse response, Status owner)
    {
        return response.Feeds.SingleOrDefault(f => f.FeedOwner == owner.Identity && f.Feed == "main")?.Unread ?? 0;
    }
}
