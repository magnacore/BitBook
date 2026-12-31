// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// One failure never ends the daemon's long-running work (TODO 5.27): the regular rounds, the retried answers and the
/// published addresses go on after a call fails in a way nobody expected, or because the sidecar restarts just then.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class FailureFlowTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task TheRegularRoundsGoOnAfterAFailedOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        _world.Network.GossipLossRate = 1;      // nothing but the rounds brings news
        await FailsAsync(bobStatus, nameof(INetworkTransport.ExchangeAsync), () => new FormatException("unexpected"), times: 2, ct);

        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "After the failure" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
    }

    [Fact]
    public async Task OneFriendsFailureLeavesTheOthersTheirRound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(AudienceOf(bobStatus)) && File.Exists(AudienceOf(carolStatus))), ct);
        _world.Network.GossipLossRate = 1;

        // Another program (a backup, a virus scanner) holds a file of one friend for a long time: that friend waits, the
        // other's news come. Both ways round, because either may come first in a round.
        await NewsComesAsync(carol, whileHeld: AudienceOf(bobStatus));
        await NewsComesAsync(bob, whileHeld: AudienceOf(carolStatus));

        string AudienceOf(Status friend)
        {
            IdentityKey self = IdentityKey.Parse(aliceStatus.Identity);
            return new FolderLayout(alice.Options.Folder, self).FileInFeed(IdentityKey.Parse(friend.Identity), FeedName.Main, "audience.json");
        }

        async Task NewsComesAsync(RunningDaemon author, string whileHeld)
        {
            await using FileStream held = new(whileHeld, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Throws<IOException>(() => File.ReadAllBytes(whileHeld));
            await Task.Delay(World.Fast.AntiEntropy + World.Fast.AntiEntropy, ct);      // at least one whole round met it
            CreatePostResponse post = await author.Client.CreatePostAsync(new CreatePostRequest { Body = "News" }, cancellationToken: ct);
            await World.EventuallyAsync(async () => (await alice.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        }
    }

    [Fact]
    public async Task AnAnswerIsStillRetriedAfterAFailedTry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", retry: TimeSpan.FromMilliseconds(100));
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.False((await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);

        await FailsAsync(aliceStatus, nameof(INetworkTransport.ExchangeAsync), () => new FormatException("unexpected"), times: 2, ct);
        await bob.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Count == 1, ct, World.RepeatedAnswer);
    }

    [Fact]
    public async Task AMoveIsPublishedThoughTheFirstTryFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        await Task.Delay(World.Fast.PresenceInterval, ct);      // it may publish again at once
        InMemoryTransport network = (InMemoryTransport)alice.Core.Network!;
        Task failed = FailsAsync(status, nameof(INetworkTransport.GetAddressesAsync), () => new NetworkException(NetworkErrorKind.NotRunning, "restarting"), times: 1, ct);
        network.ChangeAddresses(new NetworkAddresses(["198.51.100.7:41641"], null));
        await failed;

        await World.EventuallyAsync(() => Task.FromResult(Published(alice, status).SequenceEqual(["198.51.100.7:41641"])), ct);

        // And it still follows the next move.
        network.ChangeAddresses(new NetworkAddresses(["198.51.100.8:41641"], null));
        await World.EventuallyAsync(() => Task.FromResult(Published(alice, status).SequenceEqual(["198.51.100.8:41641"])), ct);
    }

    /// <summary>Lets a device's <paramref name="call"/> fail <paramref name="times"/> times, then work again.</summary>
    private async Task FailsAsync(Status who, string call, Func<Exception> failure, int times, CancellationToken ct)
    {
        EndpointKey endpoint = EndpointKey.Parse(who.Endpoint);
        int failed = 0;
        _world.Network.Fault = (device, called) => device == endpoint && called == call && Interlocked.Increment(ref failed) <= times ? failure() : null;
        await World.EventuallyAsync(() => Task.FromResult(Volatile.Read(ref failed) >= times), ct);
    }

    private static IReadOnlyList<string> Published(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        string file = new FolderLayout(daemon.Options.Folder, identity).FileInFeed(identity, FeedName.Main, $"presence/{status.Endpoint}.json");
        Assert.True(PresenceDocument.TryParse(File.ReadAllBytes(file), out PresenceDocument? presence, out string? error), error);
        return presence.Addresses;
    }
}
