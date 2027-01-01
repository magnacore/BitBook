// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Daemon;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Microsoft.Extensions.DependencyInjection;
using DeviceRole = BitBook.Core.Devices.DeviceRole;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Friends who don't play by the rules (THREAT_MODEL A7, A8, A16; TODO 5.43): each test is one thing a friend, their
/// storage device or whoever took their recovery phrase could do until the security pass of January 2027.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class FriendAdversaryTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AFriendCantRemoveWhatAnotherFriendWrote()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (RunningDaemon mallory, Status malloryStatus) = await _world.PersonAsync("mallory", "Mallory");
        await World.MakeFriendsAsync(alice, mallory, malloryStatus, ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey m = IdentityKey.Parse(malloryStatus.Identity);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Holiday!" }, cancellationToken: ct);
        await SeesAsync(bob, post.Id, ct);
        await SeesAsync(mallory, post.Id, ct);
        CommentResponse comment = await bob.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Looks great" }, cancellationToken: ct);
        CommentResponse reaction = await bob.Client.ReactAsync(new ReactRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Reaction = "👍" }, cancellationToken: ct);
        string comments = InMain(alice, a, RecordValidator.ExpectedPath(RecordKind.Comment, Ulid.Parse(comment.Id))!);
        string reactions = InMain(alice, a, RecordValidator.ExpectedPath(RecordKind.Reaction, Ulid.Parse(reaction.Id))!);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(comments) && File.Exists(reactions)), ct, TimeSpan.FromSeconds(30));

        // Mallory reads both IDs in Alice's feed, and "deletes" them as their own.
        using DeviceSecrets secrets = Unlock(mallory);
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
        List<FileWrite> deletes = [];
        foreach (string id in new[] { comment.Id, reaction.Id })
        {
            Ulid own = Ulid.New(DateTimeOffset.UtcNow);
            deletes.Add(new FileWrite(RecordValidator.ExpectedPath(RecordKind.Delete, own)!, "delete",
                RecordWriter.Delete(new RecordHeader(own, m, DateTimeOffset.UtcNow), new RecordTarget(m, Ulid.Parse(id)), signer)));
        }

        await mallory.App.Services.GetRequiredService<FeedWriter>().PublishAsync(m, FeedName.ChatTo(a), signer, deletes, ct);

        // Mallory's own comment comes after them: once it's there, they've been looked at.
        CommentResponse later = await mallory.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "Me too" }, cancellationToken: ct);
        string mallorys = InMain(alice, a, RecordValidator.ExpectedPath(RecordKind.Comment, Ulid.Parse(later.Id))!);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(mallorys)), ct, TimeSpan.FromSeconds(30));
        Assert.Equal((true, true), (File.Exists(comments), File.Exists(reactions)));
        Assert.All(deletes, d => Assert.False(File.Exists(InMain(alice, a, d.Path))));

        // Mallory's own comment is theirs to delete.
        await mallory.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = later.Id }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(!File.Exists(mallorys)), ct, TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(comments));
    }

    [Fact]
    public async Task AFloodOfCommentsIsTakenSlowlyAndLockingStillWorks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon mallory, Status malloryStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey m = IdentityKey.Parse(malloryStatus.Identity);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Opinions?" }, cancellationToken: ct);
        await SeesAsync(mallory, post.Id, ct);

        // The first one the usual way, which sets up Mallory's outbox to Alice.
        string comments = InMain(alice, a, "comments");
        int Copied() => Directory.Exists(comments) ? Directory.EnumerateFiles(comments, "*.md", SearchOption.AllDirectories).Count() : 0;
        await mallory.Client.CommentAsync(new CommentRequest { PostAuthor = aliceStatus.Identity, PostId = post.Id, Body = "First!" }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(Copied() == 1), ct, TimeSpan.FromSeconds(30));

        // As many comments as fit in one batch: the copies, each with its origin, wouldn't fit in one.
        using DeviceSecrets secrets = Unlock(mallory);
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
        List<FileWrite> flood = [];
        for (int i = 0; i < 3_500; i++)
        {
            Ulid id = Ulid.New(DateTimeOffset.UtcNow);
            flood.Add(new FileWrite(RecordValidator.ExpectedPath(RecordKind.Comment, id)!, "comment",
                RecordWriter.Comment(new RecordHeader(id, m, DateTimeOffset.UtcNow), new RecordTarget(a, Ulid.Parse(post.Id)), $"No. {i.ToString(CultureInfo.InvariantCulture)}", signer)));
        }

        await mallory.App.Services.GetRequiredService<FeedWriter>().PublishAsync(m, FeedName.ChatTo(a), signer, flood, ct);
        await World.EventuallyAsync(() => Task.FromResult(Copied() >= CommentCopier.CopiesPerHour), ct, TimeSpan.FromSeconds(60));
        await alice.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.Equal(CommentCopier.CopiesPerHour, Copied());

        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.Equal(DaemonState.Locked, (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
        await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.Equal(DaemonState.Locked, (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
    }

    [Fact]
    public async Task AFriendWhoSendsNothingHoldsUpNobodyElse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, _) = await _world.PersonAsync("bob", "Bob", timings: World.Fast with { RoundPatience = TimeSpan.FromSeconds(2) });
        await World.MakeFriendsAsync(bob, alice, aliceStatus, ct);
        (RunningDaemon mallory, Status malloryStatus) = await _world.PersonAsync("mallory", "Mallory");
        await World.MakeFriendsAsync(bob, mallory, malloryStatus, ct);
        IdentityKey m = IdentityKey.Parse(malloryStatus.Identity);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(HeldMain(bob, m, "audience.json"))), ct, TimeSpan.FromSeconds(30));

        // Mallory's device announces new posts and answers every question, but never sends what it announced.
        _world.Network.Silent[EndpointKey.Parse(malloryStatus.Endpoint)] = true;
        await mallory.Client.CreatePostAsync(new CreatePostRequest { Body = "Wait for it" }, cancellationToken: ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);

        for (int i = 0; i < 3; i++)
        {
            CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = $"News {i.ToString(CultureInfo.InvariantCulture)}" }, cancellationToken: ct);
            await SeesAsync(bob, post.Id, ct);
        }

        // Gossip alone brought those. Without it, the rounds do, and nobody asked to lock waits for Mallory either.
        _world.Network.DropGossip = true;
        CreatePostResponse quiet = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Said quietly" }, cancellationToken: ct);
        await SeesAsync(bob, quiet.Id, ct);
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct).ResponseAsync.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task AFriendsMessagesDontWaitForTheirVideo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        _world.Network.StallFetches = true;
        string file = Path.Combine(_world.Root, "holiday.mp4");
        await File.WriteAllBytesAsync(file, RandomNumberGenerator.GetBytes(2 * 1024 * 1024), ct);
        CreatePostResponse video = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Holiday", AttachmentFiles = { file } }, cancellationToken: ct);
        await SeesAsync(bob, video.Id, ct);
        CreatePostResponse text = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Back home" }, cancellationToken: ct);
        await SeesAsync(bob, text.Id, ct);
    }

    [Fact]
    public async Task ALostDeviceCantPutOffItsOwnRevocation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice", timings: World.Fast with { OwnListRefreshRevoking = TimeSpan.FromSeconds(3) });
        (RunningDaemon phone, Status phoneStatus) = await _world.PairAsync(alice, "alice-phone", "Phone");
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);

        // Whoever found the phone has it announce something, and never send it.
        _world.Network.Silent[EndpointKey.Parse(phoneStatus.Endpoint)] = true;
        await phone.Client.CreatePostAsync(new CreatePostRequest { Body = "Found a phone" }, cancellationToken: ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        await alice.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = phoneStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync.WaitAsync(TimeSpan.FromSeconds(20), ct);
        FolderLayout layout = new(alice.Options.Folder, a);
        Assert.True(FeedLoader.TryLoadDevices(layout, a, out DeviceList? devices, out string? error), error);
        Assert.True(devices.FindByEndpoint(EndpointKey.Parse(phoneStatus.Endpoint))!.IsRevoked);
    }

    [Fact]
    public async Task WhatAnOwnDeviceFetchedItServesAtOnce()
    {
        // A photo reaches the laptop after the batch that names it: friends can have it from there all the same.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        (RunningDaemon laptop, _) = await _world.PairAsync(alice, "alice-laptop", "Laptop");
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        await bob.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        string file = Path.Combine(_world.Root, "photo.bin");
        byte[] content = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
        await File.WriteAllBytesAsync(file, content, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Photo", AttachmentFiles = { file } }, cancellationToken: ct);
        string relative = FeedPaths.MediaPath(Ulid.Parse(post.Id), "photo.bin");
        await World.EventuallyAsync(() => Task.FromResult(HasAll(InMain(laptop, a, relative), content)), ct, TimeSpan.FromSeconds(30));
        await _world.StopAsync(alice);

        await bob.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(HasAll(HeldMain(bob, a, relative), content)), ct, TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task AFriendsStorageDeviceCantEndTheFriendship()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: Contracts.Daemon.V1.DeviceRole.Storage);
        EndpointKey box = EndpointKey.Parse(storageStatus.Endpoint);
        ContactStore contacts = bob.App.Services.GetRequiredService<ContactStore>();
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        await World.EventuallyAsync(() => Task.FromResult(contacts.Get(a)?.Devices.FindByEndpoint(box) is not null), ct, TimeSpan.FromSeconds(60));
        await _world.StopAsync(storage);

        await using InMemoryTransport taken = _world.Network.CreateTransport(Path.Combine(_world.Root, "box"), Path.Combine(_world.Root, "box-staging"), box);
        await taken.StartAsync(NetworkOptions.LoopbackOnly, ct);
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed), await AskAsync(taken, EndpointKey.Parse(bobStatus.Endpoint), Message.Write(MessageTypes.Unfriend), ct));
        Assert.Equal(aliceStatus.Identity, Assert.Single((await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends).Identity);
    }

    [Fact]
    public async Task AnInviteIsNoWayAroundApprovingAFriendsNewDevice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey bobEndpoint = EndpointKey.Parse(bobStatus.Endpoint);
        ContactStore contacts = bob.App.Services.GetRequiredService<ContactStore>();
        Introduction genuine = World.Introduce(alice, aliceStatus);

        // Whoever has Alice's recovery phrase can sign her device list, and has seen an invite Bob made for someone else.
        using Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(new KeyStore(alice.Options).OpenIdentitySeed(World.Passphrase)!);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.Generate();
        using Ed25519KeyPair signing = Ed25519KeyPair.Generate();
        KemKey kem = new(X25519.PublicKeyFromSecret(RandomNumberGenerator.GetBytes(32)));
        EndpointKey thief = new(endpoint.PublicKey);
        DeviceEntry added = new("Alice's new phone", thief, new SigningKey(signing.PublicKey), kem, DeviceRole.Full, DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            DeviceClaim.Create(a, endpoint, signing, kem), null);
        DeviceList held = genuine.Devices;
        DeviceList stolen = DeviceList.Create(identity, held.Seq + 1, held.Primary, held.FormerPrimaries, [.. held.Devices, added]);
        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await using InMemoryTransport phone = _world.Network.CreateTransport(Path.Combine(_world.Root, "phone"), Path.Combine(_world.Root, "phone-staging"), thief);
        await phone.StartAsync(NetworkOptions.LoopbackOnly, ct);
        byte[] reply = await phone.RequestAsync(bobEndpoint, new FriendRequest(Base64Url.Decode(invite.Token), genuine with { Devices = stolen }, null, []).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out _, out string? type, out _));
        Assert.Equal(MessageTypes.FriendPending, type);

        // Bob is asked, and until he says yes the device is a stranger.
        PendingDeviceList asked = Assert.Single((await bob.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests);
        Assert.Equal((aliceStatus.Identity, "Alice's new phone"), (asked.Identity, Assert.Single(asked.NewDevices).Name));
        Assert.Null(contacts.Get(a)!.Devices.FindByEndpoint(thief));
        await Assert.ThrowsAsync<NetworkException>(() => phone.RequestAsync(bobEndpoint, new HeadsQuery(IdentityKey.Parse(bobStatus.Identity), null).ToBytes(), null, TimeSpan.FromSeconds(5), ct));

        // A yes is for the list Bob saw, not for one that came after it.
        Assert.False((await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = asked.Identity, Approve = true, List = Hashing.Blake3("another list"u8).ToString() }, cancellationToken: ct)).Decided);
        Assert.Null(contacts.Get(a)!.Devices.FindByEndpoint(thief));
        Assert.True((await bob.Client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = asked.Identity, Approve = true, List = asked.List }, cancellationToken: ct)).Decided);
        Assert.NotNull(contacts.Get(a)!.Devices.FindByEndpoint(thief));
    }

    [Fact]
    public async Task ARevokedDeviceDoesntComeBackWithAnInviteAndItsOldList()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        (RunningDaemon tablet, Status tabletStatus) = await _world.PairAsync(alice, "alice-tablet", "Alice's tablet");
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        EndpointKey lost = EndpointKey.Parse(tabletStatus.Endpoint);
        ContactStore contacts = bob.App.Services.GetRequiredService<ContactStore>();
        await World.EventuallyAsync(() => Task.FromResult(contacts.Get(a)?.Devices.FindByEndpoint(lost) is not null), ct, TimeSpan.FromSeconds(60));
        Introduction before = World.Introduce(alice, aliceStatus);
        await _world.StopAsync(tablet);
        await alice.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(contacts.Get(a)!.Devices.FindByEndpoint(lost)!.IsRevoked), ct, TimeSpan.FromSeconds(60));

        InviteInfo invite = await bob.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await using InMemoryTransport thief = _world.Network.CreateTransport(Path.Combine(_world.Root, "thief"), Path.Combine(_world.Root, "thief-staging"), lost);
        await thief.StartAsync(NetworkOptions.LoopbackOnly, ct);
        Assert.Equal((MessageTypes.Error, ErrorCodes.NotAllowed),
            await AskAsync(thief, EndpointKey.Parse(bobStatus.Endpoint), new FriendRequest(Base64Url.Decode(invite.Token), before, null, []).ToBytes(), ct));
        Assert.True(contacts.Get(a)!.Devices.FindByEndpoint(lost)!.IsRevoked);
        Assert.Empty((await bob.Client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct)).Requests);
    }

    private static Task SeesAsync(RunningDaemon who, string post, CancellationToken ct) =>
        World.EventuallyAsync(async () => (await who.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post), ct, TimeSpan.FromSeconds(30));

    private static string InMain(RunningDaemon daemon, IdentityKey owner, string path) => new FolderLayout(daemon.Options.Folder, owner).FileInFeed(owner, FeedName.Main, path);

    private static string HeldMain(RunningDaemon daemon, IdentityKey friend, string path) =>
        Path.Combine([daemon.Options.Folder, "feeds", "peers", friend.ToString(), "main", .. path.Split('/')]);

    private static bool HasAll(string path, byte[] content) => File.Exists(path) && new FileInfo(path).Length == content.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(content);

    private static DeviceSecrets Unlock(RunningDaemon daemon)
    {
        Assert.True(new KeyStore(daemon.Options).TryUnlock(World.Passphrase, out DeviceSecrets? secrets, out UnlockFailure failure), failure.ToString());
        return secrets!;
    }

    private static async Task<(string Type, string Code)> AskAsync(InMemoryTransport from, EndpointKey to, byte[] message, CancellationToken ct)
    {
        byte[] reply = await from.RequestAsync(to, message, null, TimeSpan.FromSeconds(5), ct);
        Assert.True(Message.TryParse(reply, out JsonObject? parsed, out string? type, out _));
        return (type, Message.ReadError(parsed).Code);
    }
}
