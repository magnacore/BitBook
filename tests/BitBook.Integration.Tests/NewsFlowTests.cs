// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Messages;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using BitBook.Net;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// What a friend can't know where to listen for arrives at once all the same (SPEC 1.6 §9.4, TODO 5.46): the first message
/// of a conversation, the first comment, a new audience. Nobody asks in rounds here, as in real use, where they come every
/// five minutes: the other tests' rounds every two seconds hid that these waited for the next one.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class NewsFlowTests : IAsyncLifetime
{
    /// <summary>The tests' timings, but the rounds as good as never.</summary>
    private static readonly DaemonTimings NoRounds = World.Fast with { AntiEntropy = TimeSpan.FromHours(1), AntiEntropyJitter = TimeSpan.Zero };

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
    public async Task TheFirstMessageAndTheAnswerArriveAtOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await FriendsAsync(_world, ct);

        await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = "Hi Bob" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).Contains("Hi Bob"), ct);
        await bob.Client.SendChatAsync(new SendChatRequest { Friend = aliceStatus.Identity, Body = "Hi Alice" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await ChatAsync(alice, bobStatus, ct)).Contains("Hi Alice"), ct);
    }

    [Fact]
    public async Task OverRealSidecarsTheFirstMessagesArriveAtOnceHoweverQuicklyTheyFollowEachOther()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using World real = new(realNetwork: true);
        await real.InitializeAsync();
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await FriendsAsync(real, ct);

        // The second and third come while Bob is still finding out where to listen.
        string[] said = ["Hi Bob", "Are you there?", "It's me"];
        foreach (string text in said)
        {
            await alice.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = text }, cancellationToken: ct);
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }

        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).ToHashSet().IsSupersetOf(said), ct, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task OverRealSidecarsAPostRightAfterARestartArrivesAtOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using World real = new(realNetwork: true) { KeepPorts = true };
        await real.InitializeAsync();
        (RunningDaemon alice, _, RunningDaemon bob, _) = await FriendsAsync(real, ct);

        // Bob asks when Alice is back, and hears her announcements only once they're neighbours in her topic again. What she
        // posts in between is announced to nobody. At different moments, as the gap is short.
        foreach (int wait in new[] { 0, 100, 300 })
        {
            alice = await real.RestartAsync(alice, "alice");
            await Task.Delay(wait, ct);
            CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Back again" }, cancellationToken: ct);
            await World.EventuallyAsync(async () => await HasAsync(bob, post.Id, ct), ct, TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task OnesOtherDeviceSeesAConversationBegunElsewhereAtOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await FriendsAsync(_world, ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(alice, "laptop", "Laptop", timings: NoRounds);
        await SeesAPostAsync(laptop, "main", [alice, bob], ct);

        string[] said = ["From my laptop", "And again"];
        foreach (string text in said)
        {
            await laptop.Client.SendChatAsync(new SendChatRequest { Friend = bobStatus.Identity, Body = text }, cancellationToken: ct);
        }

        await World.EventuallyAsync(async () => (await ChatAsync(bob, aliceStatus, ct)).ToHashSet().IsSupersetOf(said), ct);
        await World.EventuallyAsync(async () => (await ChatAsync(alice, bobStatus, ct)).ToHashSet().IsSupersetOf(said), ct);
    }

    [Fact]
    public async Task AFirstCommentArrivesAtOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await FriendsAsync(_world, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Holiday!" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => await HasAsync(bob, post.Id, ct), ct);

        await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Looks great" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await alice.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id && p.Comments == 1), ct);
    }

    [Fact]
    public async Task ANewAudienceReachesItsMembersAndWhoeverJoinsOrStaysInIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, Status bobStatus) = await FriendsAsync(_world, ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol", timings: NoRounds);
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await SeesAPostAsync(alice, "main", [bob, carol], ct);

        AudienceInfo close = await alice.Client.CreateAudienceAsync(new CreateAudienceRequest { Name = "close", Members = { bobStatus.Identity } }, cancellationToken: ct);
        await SeesAPostAsync(alice, close.Name, [bob], ct);

        // Who's added learns of it, and who stays follows to the new topic when someone leaves (SPEC §7.3).
        await alice.Client.SetAudienceMemberAsync(new SetAudienceMemberRequest { Name = "close", Identity = carolStatus.Identity, Member = true }, cancellationToken: ct);
        await SeesAPostAsync(alice, close.Name, [bob, carol], ct);
        await alice.Client.SetAudienceMemberAsync(new SetAudienceMemberRequest { Name = "close", Identity = bobStatus.Identity, Member = false }, cancellationToken: ct);
        await SeesAPostAsync(alice, close.Name, [carol], ct);
    }

    [Fact]
    public async Task AStrangersNewsIsRefusedAndAFriendsMakesThisDeviceAskTheFriend()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Status aliceStatus, RunningDaemon bob, _) = await FriendsAsync(_world, ct);
        (RunningDaemon mallory, _) = await _world.PersonAsync("mallory", "Mallory", timings: NoRounds);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        byte[] news = new HeadsQuery(IdentityKey.Parse(aliceStatus.Identity), []) { News = true }.ToBytes();

        await Assert.ThrowsAsync<NetworkException>(() => mallory.Core.Network!.RequestAsync(aliceEndpoint, news, null, TimeSpan.FromSeconds(5), ct));

        // Many at once make a few questions, not as many (SharedRuns).
        int asked = 0;
        _world.Network.Fault = (_, call) =>
        {
            Interlocked.Add(ref asked, call == nameof(INetworkTransport.ExchangeAsync) ? 1 : 0);
            return null;
        };
        const int Calls = 50;
        await Task.WhenAll(Enumerable.Range(0, Calls).Select(_ => bob.Core.Network!.RequestAsync(aliceEndpoint, news, null, TimeSpan.FromSeconds(5), ct)));
        await World.EventuallyAsync(() => Task.FromResult(Volatile.Read(ref asked) > Calls), ct);
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        Assert.InRange(Volatile.Read(ref asked) - Calls, 1, Calls / 2);
    }

    private static async Task<(RunningDaemon Alice, Status AliceStatus, RunningDaemon Bob, Status BobStatus)> FriendsAsync(World world, CancellationToken ct)
    {
        (RunningDaemon alice, Status aliceStatus) = await world.PersonAsync("alice", "Alice", timings: NoRounds);
        (RunningDaemon bob, Status bobStatus) = await world.PersonAsync("bob", "Bob", timings: NoRounds);
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);

        // Both follow each other's main feed: nothing that's still settling after the friendship can carry the news by chance.
        await SeesAPostAsync(alice, "main", [bob], ct);
        await SeesAPostAsync(bob, "main", [alice], ct);
        return (alice, aliceStatus, bob, bobStatus);
    }

    private static async Task SeesAPostAsync(RunningDaemon author, string audience, IReadOnlyList<RunningDaemon> readers, CancellationToken ct)
    {
        CreatePostResponse post = await author.Client.CreatePostAsync(new CreatePostRequest { Audience = audience, Body = $"To {audience}" }, cancellationToken: ct);
        foreach (RunningDaemon reader in readers)
        {
            await World.EventuallyAsync(async () => await HasAsync(reader, post.Id, ct), ct);
        }
    }

    private static async Task<bool> HasAsync(RunningDaemon device, string post, CancellationToken ct)
    {
        return (await device.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post);
    }

    private static async Task<IReadOnlyList<string>> ChatAsync(RunningDaemon device, Status friend, CancellationToken ct)
    {
        return [.. (await device.Client.ChatAsync(new ChatRequest { Friend = friend.Identity }, cancellationToken: ct)).Messages.Select(m => m.Body.TrimEnd('\n'))];
    }
}
