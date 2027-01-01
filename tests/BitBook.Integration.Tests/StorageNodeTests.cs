// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Mirrors;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Storage devices (SPEC §11.2, §11.4, §12.4, TODO 5.1d): one paired as <c>storage</c> runs only the storage node,
/// fetches its owner's mirror feeds from the owner's devices, and never holds anything readable.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class StorageNodeTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AStorageDeviceHoldsTheOwnersMirrorsAndNothingReadable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        const string Secret = "Our secret meeting place is the old boathouse.";
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = Secret }, cancellationToken: ct);

        // A storage device can't take the identity key; paired as storage, it runs.
        RunningDaemon refused = await _world.StartAsync("alice-store-x");
        Status joining = await refused.Client.StartJoinAsync(new StartJoinRequest { Passphrase = World.Passphrase, DeviceName = "Shelf box" }, cancellationToken: ct);
        Grpc.Core.RpcException noKey = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () => await alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = joining.Pairing.Uri, Passphrase = World.Passphrase, CanAddDevices = true, Role = DeviceRole.Storage }, cancellationToken: ct));
        Assert.Contains("never holds the identity key", noKey.Status.Detail, StringComparison.Ordinal);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        Assert.Equal(DaemonState.Running, storageStatus.State);
        Assert.True(File.Exists(OwnDevices.LocalCopyPath(storage.Options.Folder)));

        // Alice's primary, now with a storage device, mirrors her main feed.
        long epoch = World.MainEpoch(alice, aliceStatus);
        FeedName mirror = Mirrors.MirrorOf(FeedName.Main, epoch);
        string aliceIndex = Path.Combine(new FolderLayout(alice.Options.Folder, a).FeedDirectory(a, mirror), "index");
        await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(aliceIndex) && Directory.EnumerateFiles(aliceIndex).Any()), ct, TimeSpan.FromSeconds(30));

        // The storage device fetches it: the same index, every ciphertext.
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        string storedMirror = new FolderLayout(storage.Options.Folder, a).FeedDirectory(a, mirror);
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return Directory.Exists(Path.Combine(storedMirror, "index"))
                    && Directory.EnumerateFiles(Path.Combine(storedMirror, "index")).Select(Path.GetFileName).Order().SequenceEqual(Directory.EnumerateFiles(aliceIndex).Select(Path.GetFileName).Order());
            },
            ct,
            TimeSpan.FromSeconds(30));
        Assert.Equal(
            Directory.EnumerateFiles(Path.Combine(new FolderLayout(alice.Options.Folder, a).FeedDirectory(a, mirror), "c")).Select(Path.GetFileName).Order(),
            Directory.EnumerateFiles(Path.Combine(storedMirror, "c")).Select(Path.GetFileName).Order());

        // Only mirror feeds and, in main, its own presence; nothing readable anywhere in its folder.
        string feeds = Path.Combine(storage.Options.Folder, "feeds");
        Assert.All(Directory.EnumerateDirectories(feeds), d => Assert.True(Path.GetFileName(d) == "main" || Path.GetFileName(d).StartsWith("mirror-", StringComparison.Ordinal), d));
        Assert.Equal([$"presence/{storageStatus.Endpoint}.json"], FilesOfMain(storage.Options.Folder));
        byte[] needle = Encoding.UTF8.GetBytes("old boathouse");
        foreach (string file in Directory.EnumerateFiles(storage.Options.Folder, "*", SearchOption.AllDirectories).Where(f => !f.Contains(Path.Combine(".local", "logs"), StringComparison.Ordinal) && Path.GetFileName(f) != "daemon.lock"))
        {
            Assert.False((await File.ReadAllBytesAsync(file, ct)).AsSpan().IndexOf(needle) >= 0, $"{file} holds plaintext");
        }

        // Its API says what it is; it has no timeline to show.
        Assert.Equal(DaemonState.Running, (await storage.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);

        // It serves what it fetched: Bob, a reader who knows of it, opens the mirror through it, up to its newest index.
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bob.Core.GetStatus().Identity));
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        Core.Devices.DeviceList? alicesDevices = null;
        await World.EventuallyAsync(
            () => Task.FromResult(Core.Feeds.FeedLoader.TryLoadDevices(bobs, a, out alicesDevices, out _) && alicesDevices.FindByEndpoint(storageEndpoint) is not null),
            ct,
            TimeSpan.FromSeconds(60));
        Assert.True(bob.App.Services.GetRequiredService<EpochKeys>().TryGet(bobs, a, FeedName.Main, epoch, out Key32 key));

        // Once settled, Alice posts again and the storage device fetches that: it's served straight away, not only after a restart.
        CreatePostResponse later = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "And bring a lamp." }, cancellationToken: ct);
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return MirrorHolds(alice, storage.Options.Folder, a, epoch, later.Id);
            },
            ct,
            TimeSpan.FromSeconds(60));
        List<string> refusals = [];
        MirrorSource? source = await new MirrorReader(bob.Options.Folder).OpenAsync(bob.Core.Network!, a, FeedName.Main, epoch, key, alicesDevices!, [storageEndpoint], null, ct, refusals);
        Assert.True(source is not null, string.Join("; ", refusals));
        Assert.Equal(Directory.EnumerateFiles(Path.Combine(storedMirror, "index")).Max(f => long.Parse(Path.GetFileName(f), System.Globalization.CultureInfo.InvariantCulture)), source.Index.Seq);
    }

    [Fact]
    public async Task AStorageDeviceSaysWhereItIsAndFetchesWhenItsOwnerHasSomethingNew()
    {
        // TODO 5.10a. By itself this one would ask only once an hour: everything here comes from being asked.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage, timings: World.Fast with { StorageFetchInterval = TimeSpan.FromHours(1) });

        // Its presence, signed by itself in its own chain, reaches Alice's main and through it Bob, who may read through it.
        EndpointKey endpoint = EndpointKey.Parse(storageStatus.Endpoint);
        string path = $"presence/{endpoint}.json";
        string alices = new FolderLayout(alice.Options.Folder, a).FileInFeed(a, FeedName.Main, path);
        string bobs = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(a, FeedName.Main, path);
        await World.EventuallyAsync(() => Task.FromResult(File.Exists(alices) && File.Exists(bobs)), ct, TimeSpan.FromSeconds(60));
        Assert.True(Core.State.PresenceDocument.TryParse(await File.ReadAllBytesAsync(bobs, ct), out Core.State.PresenceDocument? presence, out _));
        Assert.Equal((await storage.Core.Network!.GetAddressesAsync(ct)).Direct, presence.Addresses);
        Assert.Equal(alice.App.Services.GetRequiredService<OwnDevices>().Current.FindByEndpoint(endpoint)!.Signing, presence.State.Signer);

        // It moves: the new address gets there too, though nobody but Alice ever asks it.
        ((Net.InMemory.InMemoryTransport)storage.Core.Network!).ChangeAddresses(new Net.NetworkAddresses(["198.51.100.9:41641"], null));
        await World.EventuallyAsync(
            () => Task.FromResult(Core.State.PresenceDocument.TryParse(File.ReadAllBytes(bobs), out Core.State.PresenceDocument? moved, out _) && moved.Addresses.SequenceEqual(["198.51.100.9:41641"])),
            ct,
            TimeSpan.FromSeconds(60));

        // A post is there once Alice's device has encrypted it, long before the hour is over.
        long epoch = World.MainEpoch(alice, aliceStatus);
        CreatePostResponse posted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Kept for later." }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(MirrorHolds(alice, storage.Options.Folder, a, epoch, posted.Id)), ct, TimeSpan.FromSeconds(60));

        // Its chain of main is its own business and Alice's: a friend who asks it for main gets the mirrors only.
        byte[] answer = await bob.Core.Network!.RequestAsync(endpoint, new Core.Messages.HeadsQuery(a, null).ToBytes(), null, TimeSpan.FromSeconds(10), ct);
        Assert.True(Core.Messages.Message.TryParse(answer, out Core.Formats.JsonObject? message, out _, out _));
        Assert.True(Core.Messages.HeadsReply.TryRead(message, a, out Core.Messages.HeadsReply? reply, out _));
        Assert.NotEmpty(reply.Feeds);
        Assert.All(reply.Feeds, f => Assert.Equal(FeedKind.Mirror, f.Name.Kind));
    }

    [Fact]
    public async Task WhatIsDeletedOrReplacedLeavesTheMirrorAndTheStorageDevice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        long epoch = World.MainEpoch(alice, aliceStatus);
        FeedName mirror = Mirrors.MirrorOf(FeedName.Main, epoch);
        string own = new FolderLayout(alice.Options.Folder, a).FeedDirectory(a, mirror);
        string stored = new FolderLayout(storage.Options.Folder, a).FeedDirectory(a, mirror);
        string photo = Path.Combine(_world.Root, "lake.jpg");
        await File.WriteAllBytesAsync(photo, [0xFF, 0xD8, 0xFF, .. Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7))], ct);
        CreatePostResponse regretted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "I'll regret this.", AttachmentFiles = { photo } }, cancellationToken: ct);
        CreatePostResponse kept = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "This one stays." }, cancellationToken: ct);
        async Task SettledAsync(Func<MirrorIndex, bool> holds)
        {
            await World.EventuallyAsync(
                async () =>
                {
                    await node.FetchNowAsync(ct);
                    Assert.True(alice.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(alice.Options.Folder, a), a, FeedName.Main, epoch, out Key32 key));
                    return Mirrors.LatestIndex(new FolderLayout(storage.Options.Folder, a), a, FeedName.Main, epoch, key) is { } index && holds(index)
                        && Files(own).SequenceEqual(Files(stored));
                },
                ct,
                TimeSpan.FromSeconds(60));
        }

        HashValue photoHash = Core.Crypto.Hashing.Blake3(await File.ReadAllBytesAsync(photo, ct));
        await SettledAsync(index => index.Entries.Any(e => e.Plain == photoHash) && MirrorHolds(alice, storage.Options.Folder, a, epoch, kept.Id));
        Assert.True(alice.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(alice.Options.Folder, a), a, FeedName.Main, epoch, out Key32 epochKey));
        MirrorIndex before = Mirrors.LatestIndex(new FolderLayout(alice.Options.Folder, a), a, FeedName.Main, epoch, epochKey)!;
        MirrorEntry copy = before.Entries.Single(e => e.Plain == photoHash);
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        await World.EventuallyAsync(async () => await CanFetchAsync(bob, copy.Cipher, storageEndpoint, ct), ct, TimeSpan.FromSeconds(60));

        // One index, however often it was written, and each head once.
        Assert.Equal([before.Path], Files(stored).Where(f => f.StartsWith("index/", StringComparison.Ordinal)));

        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = regretted.Id }, cancellationToken: ct);
        await SettledAsync(index => index.Entries.All(e => e.Plain != photoHash));

        // Neither her disk nor the storage device holds the photo's copy, not even in the trash; the store let it go too.
        foreach (string folder in (string[])[alice.Options.Folder, storage.Options.Folder])
        {
            Assert.DoesNotContain(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), f => Path.GetFileName(f) == Path.GetFileName(MirrorIndex.CipherPath(copy.Cipher)));
        }

        Assert.False(await CanFetchAsync(bob, copy.Cipher, storageEndpoint, ct));
        Assert.True(MirrorHolds(alice, storage.Options.Folder, a, epoch, kept.Id));
        Assert.Single(Files(stored), f => f.StartsWith("index/", StringComparison.Ordinal));

        // The same photo posted again is mirrored again.
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "I don't regret it after all.", AttachmentFiles = { photo } }, cancellationToken: ct);
        await SettledAsync(index => index.Entries.Any(e => e.Plain == photoHash));
    }

    private static readonly string[] MirrorFolders = ["c", "index"];

    /// <summary>A mirror's ciphertexts and indexes on disk, as feed paths.</summary>
    private static IEnumerable<string> Files(string mirrorDirectory)
    {
        return MirrorFolders.Where(d => Directory.Exists(Path.Combine(mirrorDirectory, d)))
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(mirrorDirectory, d)).Select(f => $"{d}/{Path.GetFileName(f)}")).Order(StringComparer.Ordinal);
    }

    private static async Task<bool> CanFetchAsync(RunningDaemon who, HashValue hash, EndpointKey from, CancellationToken ct)
    {
        try
        {
            return (await who.Core.Network!.FetchBytesAsync(hash, [from], 1 << 20, ct)).Length > 0;
        }
        catch (Net.NetworkException)
        {
            return false;
        }
    }

    /// <summary>
    /// A friend who was away while someone else was removed still reads the epoch they hold: what leaves its mirror is what
    /// was deleted, never the heads and documents that go with it (TODO 5.32).
    /// </summary>
    [Fact]
    public async Task AFriendWhoMissedANewEpochStillGetsWhatCameBeforeIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        long epoch = World.MainEpoch(alice, aliceStatus);
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bob.Core.GetStatus().Identity));
        EndpointKey storageEndpoint = EndpointKey.Parse(storage.Core.GetStatus().Endpoint);
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(bobs.FileInFeed(a, FeedName.Main, EpochKeys.PathOf(epoch)))
                && Core.Feeds.FeedLoader.TryLoadDevices(bobs, a, out Core.Devices.DeviceList? alicesDevices, out _) && alicesDevices.FindByEndpoint(storageEndpoint) is not null),
            ct,
            TimeSpan.FromSeconds(60));
        await _world.StopAsync(bob);

        // While Bob is away: a post, another she regrets, then Carol is removed (a new epoch) and Alice posts again.
        CreatePostResponse before = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Before Carol left." }, cancellationToken: ct);
        CreatePostResponse regretted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "I'll regret this." }, cancellationToken: ct);
        async Task StorageHasAsync(long of, HashValue record, bool held)
        {
            await World.EventuallyAsync(
                async () =>
                {
                    await node.FetchNowAsync(ct);
                    return MirrorHolds(alice, storage.Options.Folder, a, of, record) == held;
                },
                ct,
                TimeSpan.FromSeconds(60));
        }

        HashValue regrettedRecord = RecordHash(alice, a, regretted.Id)!.Value;
        await StorageHasAsync(epoch, RecordHash(alice, a, before.Id)!.Value, held: true);
        await StorageHasAsync(epoch, regrettedRecord, held: true);
        await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = carolStatus.Identity }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(alice, aliceStatus) == epoch + 1), ct, TimeSpan.FromSeconds(30));
        CreatePostResponse after = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "After Carol left." }, cancellationToken: ct);
        await StorageHasAsync(epoch + 1, RecordHash(alice, a, after.Id)!.Value, held: true);
        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = regretted.Id }, cancellationToken: ct);
        await StorageHasAsync(epoch, regrettedRecord, held: false);
        await _world.StopAsync(alice);

        RunningDaemon back = await _world.StartAgainAsync("bob");
        try
        {
            await World.EventuallyAsync(
                async () =>
                {
                    await back.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                    return (await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == before.Id && p.Body == "Before Carol left.");
                },
                ct,
                TimeSpan.FromSeconds(60));
        }
        catch (Xunit.Sdk.XunitException)
        {
            Assert.Fail(await DescribeAsync(back, a, epoch, storageEndpoint, ct));
        }

        Assert.DoesNotContain((await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts, p => p.Id == regretted.Id && p.Body.Length > 0);
    }

    /// <summary>
    /// Attachments a friend's media policy left for them to ask for (SPEC §14) come from the storage device too while the
    /// owner is offline, also one posted before a new epoch: only that epoch's mirror has it (SPEC §12.4, TODO 5.32).
    /// </summary>
    [Fact]
    public async Task MediaAskedForComesFromTheStorageDeviceWhileTheOwnerIsOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(alice, carol, carolStatus, ct);
        string settings = Path.Combine(bob.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("\nauto_download_mb = 50\n", "\nauto_download_mb = 0\n", StringComparison.Ordinal), ct);
        bob = await _world.RestartAsync(bob, "bob");
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();

        // A post with a file in one epoch; then Carol is removed (a new epoch) and another follows.
        async Task<(TimelinePost Post, byte[] Content)> PostWithFileAsync(string name)
        {
            byte[] content = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
            string file = Path.Combine(_world.Root, name);
            await File.WriteAllBytesAsync(file, content, ct);
            long epoch = World.MainEpoch(alice, aliceStatus);
            CreatePostResponse posted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = name, AttachmentFiles = { file } }, cancellationToken: ct);
            await World.EventuallyAsync(
                async () =>
                {
                    await node.FetchNowAsync(ct);
                    return MirrorHolds(alice, storage.Options.Folder, a, epoch, Core.Crypto.Hashing.Blake3(content));
                },
                ct,
                TimeSpan.FromSeconds(60));
            TimelinePost? held = null;
            await World.EventuallyAsync(
                async () => (held = (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.FirstOrDefault(p => p.Id == posted.Id)) is { AttachmentList.Count: 1 },
                ct,
                TimeSpan.FromSeconds(60));
            Assert.Equal(MediaState.Missing, held!.AttachmentList[0].State);
            return (held, content);
        }

        long first = World.MainEpoch(alice, aliceStatus);
        List<(TimelinePost Post, byte[] Content)> posts = [await PostWithFileAsync("before.bin")];
        await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = carolStatus.Identity }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(alice, aliceStatus) == first + 1), ct, TimeSpan.FromSeconds(30));
        posts.Add(await PostWithFileAsync("after.bin"));
        await _world.StopAsync(alice);

        string last = string.Empty;
        foreach ((TimelinePost post, byte[] content) in posts)
        {
            FetchMediaResponse fetched = await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = post.FeedOwner, Feed = post.Feed, Path = post.AttachmentList[0].Path }, cancellationToken: ct);
            Assert.Equal(content, await File.ReadAllBytesAsync(fetched.Path, ct));
            last = fetched.Path;
        }

        // Without the storage device nobody has it, and the answer says so.
        await _world.StopAsync(storage);
        PatientFile.Delete(last);
        RpcException none = await Assert.ThrowsAsync<RpcException>(async () =>
            await bob.Client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = posts[1].Post.FeedOwner, Feed = posts[1].Post.Feed, Path = posts[1].Post.AttachmentList[0].Path }, cancellationToken: ct));
        Assert.Equal(StatusCode.Unavailable, none.StatusCode);
    }

    [Fact]
    public async Task AFriendGetsPostsFromTheOwnersStorageDeviceWhileTheOwnerIsOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        string bobsContact = Path.Combine(bob.Options.Folder, ".local", "contacts", $"{a}.json");
        byte[] contactBefore = await File.ReadAllBytesAsync(bobsContact, ct);
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        long epoch = World.MainEpoch(alice, aliceStatus);

        // Bob holds Alice's main, its epoch key, and her device list naming the storage device (a friend can only use a
        // storage device they've heard of); then he goes offline.
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bob.Core.GetStatus().Identity));
        EndpointKey storageEndpoint = EndpointKey.Parse(storage.Core.GetStatus().Endpoint);
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(bobs.FileInFeed(a, FeedName.Main, EpochKeys.PathOf(epoch)))
                && Core.Feeds.FeedLoader.TryLoadDevices(bobs, a, out Core.Devices.DeviceList? alicesDevices, out _) && alicesDevices.FindByEndpoint(storageEndpoint) is not null),
            ct,
            TimeSpan.FromSeconds(60));
        await _world.StopAsync(bob);

        // As if he'd stopped between storing her main and taking its device list: his contact still knows no storage device.
        await File.WriteAllBytesAsync(bobsContact, contactBefore, ct);

        // Alice posts while he's away; her storage device takes the mirror with it; then Alice goes offline too.
        CreatePostResponse posted = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Written while you were away." }, cancellationToken: ct);
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        // Wait on the storage device's own copy: its newest index, opened with Alice's key, lists the post.
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return MirrorHolds(alice, storage.Options.Folder, a, epoch, posted.Id);
            },
            ct,
            TimeSpan.FromSeconds(60));

        await _world.StopAsync(alice);

        // Bob comes back: Alice can't be reached, but her storage device serves him the mirror; the post arrives,
        // verified as Alice's (signed by her device, in her chain), though the storage device could never read it.
        RunningDaemon back = await _world.StartAgainAsync("bob");
        try
        {
            await World.EventuallyAsync(
                async () =>
                {
                    await back.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                    return (await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == posted.Id && p.Body == "Written while you were away.");
                },
                ct,
                TimeSpan.FromSeconds(90));
        }
        catch (Xunit.Sdk.XunitException)
        {
            Assert.Fail(await DescribeAsync(back, a, epoch, storageEndpoint, ct));
        }
    }

    [Fact]
    public async Task AStorageDeviceLeavesTheDiskRoomAndCatchesUpOnceThereIsSome()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        string film = Path.Combine(_world.Root, "lake.bin");
        await File.WriteAllBytesAsync(film, [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251))], ct);
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "The lake", AttachmentFiles = { film } }, cancellationToken: ct);

        // The storage device's disk has 100 kB more than the 1 GiB every device leaves free (TODO 5.10a).
        _world.FreeBytes = Daemon.Sync.MediaPolicy.ReserveBytes + 100_000;
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        long epoch = World.MainEpoch(alice, aliceStatus);
        FeedName mirror = Mirrors.MirrorOf(FeedName.Main, epoch);
        string Copies(RunningDaemon daemon) => Path.Combine(new FolderLayout(daemon.Options.Folder, a).FeedDirectory(a, mirror), "c");
        static long Largest(string copies) => Directory.Exists(copies) ? Directory.EnumerateFiles(copies).Select(f => new FileInfo(f).Length).DefaultIfEmpty().Max() : 0;
        await World.EventuallyAsync(() => Task.FromResult(Largest(Copies(alice)) > 300_000), ct, TimeSpan.FromSeconds(30));

        // It takes what fits and says how much waits; the film isn't fetched.
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return Largest(Copies(storage)) > 0 && (await storage.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).CopiesWaiting == 1;
            },
            ct,
            TimeSpan.FromSeconds(30));
        Assert.InRange(Largest(Copies(storage)), 1, 100_000);

        // With room again, the next rounds bring the rest.
        await _world.StopAsync(storage);
        _world.FreeBytes = null;
        storage = await _world.StartAgainAsync("alice-store");
        node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return Directory.EnumerateFiles(Copies(alice)).Select(Path.GetFileName).Order().SequenceEqual(Directory.EnumerateFiles(Copies(storage)).Select(Path.GetFileName).Order());
            },
            ct,
            TimeSpan.FromSeconds(30));
        Assert.Equal(0u, (await storage.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).CopiesWaiting);
    }

    /// <summary>What Bob's daemon knows and finds, for a failure's message.</summary>
    private static async Task<string> DescribeAsync(RunningDaemon bob, IdentityKey a, long epoch, EndpointKey storageEndpoint, CancellationToken ct)
    {
        FolderLayout layout = new(bob.Options.Folder, IdentityKey.Parse(bob.Core.GetStatus().Identity));
        bool heldMainNamesIt = Core.Feeds.FeedLoader.TryLoadDevices(layout, a, out Core.Devices.DeviceList? devices, out _) && devices.FindByEndpoint(storageEndpoint) is not null;
        bool contactNamesIt = bob.App.Services.GetRequiredService<Daemon.Friends.ContactStore>().Get(a)?.Devices.FindByEndpoint(storageEndpoint) is not null;
        bool hasKey = bob.App.Services.GetRequiredService<EpochKeys>().TryGet(layout, a, FeedName.Main, epoch, out Key32 key);
        string mirror = "not tried";
        if (hasKey && devices is not null && bob.Core.Network is { } network)
        {
            try
            {
                List<string> refusals = [];
                MirrorSource? source = await new MirrorReader(bob.Options.Folder).OpenAsync(network, a, FeedName.Main, epoch, key, devices, [storageEndpoint], null, ct, refusals);
                mirror = source is null ? $"none ({string.Join("; ", refusals)})" : $"{source.Index.Entries.Count} entries, {source.Heads.Count} heads";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                mirror = $"{e.GetType().Name}: {e.Message}";
            }
        }

        FriendList friends = await bob.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct);
        return $"Bob: state {bob.Core.GetStatus().State}, friends [{string.Join(", ", friends.Friends.Select(f => f.Identity == a.ToString() ? "alice" : f.Identity))}], storage device in her held main {heldMainNamesIt}, in his contact {contactNamesIt}, "
            + $"holds the key {hasKey}, mirror from his node: {mirror}, timeline {(await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Count} posts.";
    }

    /// <summary>The files of <c>main</c> in a storage device's folder, its batches and head aside.</summary>
    private static IReadOnlyList<string> FilesOfMain(string folder)
    {
        string main = Path.Combine(folder, "feeds", "main");
        return [.. Directory.EnumerateFiles(main, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(main, f).Replace('\\', '/')).Where(f => !f.StartsWith(".manifest", StringComparison.Ordinal))];
    }

    /// <summary>Whether <paramref name="storage"/> holds the encrypted copy of <paramref name="postId"/>, a post in Alice's main.</summary>
    internal static bool StorageHolds(RunningDaemon alice, Status aliceStatus, RunningDaemon storage, string postId)
    {
        return MirrorHolds(alice, storage.Options.Folder, IdentityKey.Parse(aliceStatus.Identity), World.MainEpoch(alice, aliceStatus), postId);
    }

    /// <summary>Whether the newest mirror index held in <paramref name="holder"/> (opened with Alice's key) lists the record of <paramref name="postId"/>.</summary>
    private static bool MirrorHolds(RunningDaemon alice, string holder, IdentityKey a, long epoch, string postId) =>
        RecordHash(alice, a, postId) is HashValue record && MirrorHolds(alice, holder, a, epoch, record);

    /// <summary>The same for the file with these bytes, which Alice may have deleted since.</summary>
    private static bool MirrorHolds(RunningDaemon alice, string holder, IdentityKey a, long epoch, HashValue plain) =>
        alice.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(alice.Options.Folder, a), a, FeedName.Main, epoch, out Key32 key)
            && Mirrors.LatestIndex(new FolderLayout(holder, a), a, FeedName.Main, epoch, key) is { } index
            && index.Entries.Any(e => e.Plain == plain);

    /// <summary>The hash of a post's record in Alice's main, or null if it isn't there.</summary>
    private static HashValue? RecordHash(RunningDaemon alice, IdentityKey a, string postId) =>
        Directory.EnumerateFiles(new FolderLayout(alice.Options.Folder, a).FeedDirectory(a, FeedName.Main), postId + ".md", SearchOption.AllDirectories).FirstOrDefault() is { } record
            ? Core.Crypto.Hashing.Blake3(File.ReadAllBytes(record))
            : null;
}
