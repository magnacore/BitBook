// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Audiences (SPEC §7.3, §7.5, §11.3, E11, TODO 2.12b): a feed only chosen friends read, its members and mesh choice
/// kept in the self feed, its <c>audience.json</c> written by the primary.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class AudienceFlowTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task OnlyMembersReadAnAudienceAndAMemberRemovedGetsNothingNew()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);

        AudienceInfo close = await alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "close", Members = { bobStatus.Identity }, Mesh = true }, cancellationToken: ct);
        Assert.Equal(("aud-close", true), (close.Name, close.Mesh));
        Assert.Equal([bobStatus.Identity], close.Members);
        CreatePostResponse first = await alice.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "Just for Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, first.Id, ct), ct);
        await carol.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(carol, first.Id, ct));

        // Carol joins and gets what's there; Bob leaves and gets nothing new (a new epoch), keeping what he had.
        await alice.Client.SetAudienceMemberAsync(new SetAudienceMemberRequest { Name = "close", Identity = carolStatus.Identity, Member = true }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(carol, first.Id, ct), ct);
        await alice.Client.SetAudienceMemberAsync(new SetAudienceMemberRequest { Name = "close", Identity = bobStatus.Identity, Member = false }, cancellationToken: ct);
        CreatePostResponse second = await alice.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "Just for Carol" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(carol, second.Id, ct), ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(bob, second.Id, ct));
        Assert.True(await HasAsync(bob, first.Id, ct));

        // Deleted: gone from the list, no posting there, and its feed lists nobody any more.
        AudienceList left = await alice.Client.DeleteAudienceAsync(new AudienceRequest { Name = "close" }, cancellationToken: ct);
        Assert.Equal(["main"], left.Audiences.Select(a => a.Name));
        RpcException closed = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "Nobody?" }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, closed.StatusCode);
        IdentityKey aliceId = IdentityKey.Parse((await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Identity);
        Assert.Empty(MeshRules.HeldAudience(new FolderLayout(alice.Options.Folder, aliceId), aliceId, FeedName.AudienceOf("close"))!.Members);
    }

    [Fact]
    public async Task OnlyFriendsAndValidNamesMakeAnAudience()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, _, Status bobStatus) = await _world.BefriendAsync(ct);
        (_, Status strangerStatus) = await _world.PersonAsync("stranger", "Stranger");

        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "Not Valid!" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "x", Members = { strangerStatus.Identity } }, cancellationToken: ct).ResponseAsync));
        await alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "x", Members = { bobStatus.Identity } }, cancellationToken: ct);
        Assert.Equal(StatusCode.AlreadyExists, await RefusedAsync(() => alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "x" }, cancellationToken: ct).ResponseAsync));
        Assert.Equal(StatusCode.InvalidArgument, await RefusedAsync(() => alice.Client.DeleteAudienceAsync(new AudienceRequest { Name = "nope" }, cancellationToken: ct).ResponseAsync));
    }

    [Fact]
    public async Task WithMeshOffAPostDoesntTravelThroughAMutualFriend()
    {
        // As MeshFlowTests' first test, but Alice turned mesh off for main (E11): Bob holds the post and won't pass it on.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        AudienceList audiences = await alice.Client.SetAudienceMeshAsync(new SetAudienceMeshRequest { Name = "main", Mesh = false }, cancellationToken: ct);
        Assert.False(Assert.Single(audiences.Audiences).Mesh);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout carolLayout = new(carol.Options.Folder, IdentityKey.Parse(carolStatus.Identity));
        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse((await bob.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Identity));
        await World.EventuallyAsync(() => Task.FromResult(MeshRules.HeldAudience(carolLayout, aliceId, FeedName.Main) is { Members.Count: 2, Mesh: false }
            && MeshRules.HeldAudience(bobLayout, aliceId, FeedName.Main) is { Mesh: false }), ct);

        await carol.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Not through Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, post.Id, ct), ct);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await carol.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await carol.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await carol.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(await HasAsync(carol, post.Id, ct));
    }

    [Fact]
    public async Task ACommentOnAnAudiencePostIsVerifiedByAMemberWhoIsntTheCommentersFriend()
    {
        // The copy in aud-close is verified with main's authors/ list (SPEC §6.4): Carol isn't Bob's friend. And the copier
        // takes comments only from friends in the feed's audience: Dave, a friend outside it, isn't copied.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        (RunningDaemon dave, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(alice, dave, daveStatus, ct);
        await alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "close", Members = { bobStatus.Identity, carolStatus.Identity }, Mesh = true }, cancellationToken: ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Audience = "close", Body = "Thoughts?" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, post.Id, ct) && await HasAsync(carol, post.Id, ct), ct);

        await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "From Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await CommentsAsync(carol, aliceStatus, post, ct)).Select(c => c.Body).SequenceEqual(["From Bob"]), ct);

        // Dave, Alice's friend outside the audience, comments on the post anyway: it reaches Alice through his outbox, and
        // is never copied into aud-close, so members never see it.
        Assert.False(await HasAsync(dave, post.Id, ct));
        CommentResponse daves = await dave.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "From Dave" }, cancellationToken: ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string davesOutbox = new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(IdentityKey.Parse(daveStatus.Identity), FeedName.ChatTo(aliceId), Core.Records.RecordValidator.ExpectedPath(Core.Records.RecordKind.Comment, Ulid.Parse(daves.Id))!);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(davesOutbox)), ct);
        await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await Task.Delay(1000, ct);
        Assert.False(File.Exists(new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.AudienceOf("close"), Core.Records.RecordValidator.ExpectedPath(Core.Records.RecordKind.Comment, Ulid.Parse(daves.Id))!)));
        Assert.Equal(["From Bob"], (await CommentsAsync(carol, aliceStatus, post, ct)).Select(c => c.Body));
    }

    private static async Task<IReadOnlyList<PostComment>> CommentsAsync(RunningDaemon who, Status author, CreatePostResponse post, CancellationToken ct)
    {
        return [.. (await who.Client.CommentsAsync(new CommentsRequest { PostAuthor = author.Identity, PostId = post.Id }, cancellationToken: ct)).Comments];
    }

    private static async Task<StatusCode> RefusedAsync(Func<Task> call)
    {
        return (await Assert.ThrowsAsync<RpcException>(call)).StatusCode;
    }

    private static async Task<bool> HasAsync(RunningDaemon device, string id, CancellationToken ct)
    {
        return (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == id);
    }
}
