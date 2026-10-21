// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon.Tests;
using BitBook.Net;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>Chats (SPEC §6.3, §7.4, TODO 2.13): two outboxes per friendship, one conversation.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ChatFlowTests : IAsyncLifetime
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
    public async Task AConversationFlowsBothWays()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        string photo = Path.Combine(_world.Root, "cat.jpg");
        await File.WriteAllBytesAsync(photo, [.. Enumerable.Range(0, 9_000).Select(i => (byte)(i % 17))], ct);

        SendChatResponse first = await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Hi Bob, look", AttachmentFiles = { photo } }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).Any(m => m.Id == first.Id && m.AttachmentsHere == 1), ct);
        SendChatResponse reply = await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Cute!" }, cancellationToken: ct);

        // Both see the same conversation, newest first, each message with its author.
        foreach ((RunningDaemon who, Status other) in new[] { (alice, bobStatus), (bob, aliceStatus) })
        {
            await World.EventuallyAsync(async () => (await ChatAsync(who, other, ct)).Count == 2, ct);
            IReadOnlyList<ChatMessage> messages = await ChatAsync(who, other, ct);
            Assert.Equal([reply.Id, first.Id], messages.Select(m => m.Id));
            Assert.Equal([bobStatus.Identity, aliceStatus.Identity], messages.Select(m => m.Author));
        }

        // Alice's outbox is readable by Bob alone, never mesh-served (SPEC §7.3); Bob's copy verifies.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey bobId = IdentityKey.Parse(bobStatus.Identity);
        FolderLayout aliceLayout = new(alice.Options.Folder, aliceId);
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(aliceLayout.FileInFeed(aliceId, FeedName.ChatTo(bobId), "audience.json"), ct), out AudienceDocument? audience, out _));
        Assert.Equal([bobId], audience.Members);
        Assert.Equal((false, 0L), (audience.Mesh, audience.Epoch));
        FolderLayout bobLayout = new(bob.Options.Folder, bobId);
        Assert.True(FeedLoader.TryLoadDevices(bobLayout, aliceId, out DeviceList? devices, out _));
        LoadedFeed inbox = await FeedLoader.LoadAsync(bobLayout, aliceId, FeedName.ChatTo(bobId), devices, null, ct);
        Assert.Empty(inbox.Problems);
        Assert.Equal(Path.Combine(bob.Options.Folder, "chats", aliceId.ToString(), "in"), bobLayout.FeedDirectory(aliceId, FeedName.ChatTo(bobId)));
    }

    [Fact]
    public async Task OnlyTheRecipientCanReadAnOutboxEvenThroughAMutualFriend()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.MakeFriendsAsync(bob, carol, carolStatus, ct);
        SendChatResponse secret = await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Just for Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).Any(m => m.Id == secret.Id), ct);

        // Carol asks Alice, and Bob, for Alice's heads: neither answers with the chat to Bob.
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey bobId = IdentityKey.Parse(bobStatus.Identity);
        INetworkTransport carolNet = carol.Core.Network!;
        foreach (string endpoint in new[] { aliceStatus.Endpoint, bobStatus.Endpoint })
        {
            byte[] bytes = await carolNet.RequestAsync(EndpointKey.Parse(endpoint), new HeadsQuery(aliceId, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
            Assert.True(Message.TryParse(bytes, out JsonObject? message, out _, out _));
            Assert.True(HeadsReply.TryRead(message, aliceId, out HeadsReply? heads, out string? error), error);
            Assert.DoesNotContain(heads.Feeds, f => f.Name.Kind == FeedKind.ChatOutbox);
        }

        // Nor can she fetch the message itself, from either of them.
        FolderLayout aliceLayout = new(alice.Options.Folder, aliceId);
        Assert.True(FeedLoader.TryLoadDevices(aliceLayout, aliceId, out DeviceList? devices, out _));
        FeedFile record = (await FeedLoader.LoadAsync(aliceLayout, aliceId, FeedName.ChatTo(bobId), devices, null, ct)).Files.Single(f => f.Path.StartsWith("messages/", StringComparison.Ordinal));
        foreach (string endpoint in new[] { aliceStatus.Endpoint, bobStatus.Endpoint })
        {
            await Assert.ThrowsAsync<NetworkException>(() => carolNet.FetchBytesAsync(record.Hash, [EndpointKey.Parse(endpoint)], 1024 * 1024, ct));
        }

        Assert.Empty(await ChatAsync(carol, aliceStatus, ct));
    }

    [Fact]
    public async Task MessagesGoToFriendsOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        (_, Status daveStatus) = await _world.PersonAsync("dave", "Dave");
        RpcException stranger = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.SendChatAsync(new SendChatRequest { Friend = daveStatus.Identity, Body = "Hello?" }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, stranger.StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.SendChatAsync(new SendChatRequest { Friend = "bb1nope", Body = "x" }, cancellationToken: ct))).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(alice.Options.Folder, "chats", daveStatus.Identity)));
    }

    private static async Task<IReadOnlyList<ChatMessage>> ChatAsync(RunningDaemon who, Status friend, CancellationToken ct)
    {
        return [.. (await who.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages];
    }
}
