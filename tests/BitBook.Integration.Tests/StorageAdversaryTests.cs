// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Tests;
using BitBook.Net;
using BitBook.Net.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Storage devices against a compromised device (THREAT_MODEL A8, TODO 5.6). Three layers keep a storage device to
/// ciphertext, and each must hold with the other two gone: the owner's devices offer it only mirrors (whatever its keys
/// ask, with no storage node behind them); the storage node takes only mirrors (whatever an own device offers); and a
/// reader checks a mirror against the owner's device list before anything reaches the sync engine (whatever the storage
/// device serves). The compromised side is a bare transport on the in-memory network holding the device's endpoint.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class StorageAdversaryTests : IAsyncLifetime
{
    private const string Secret = "We meet at the old boathouse at noon.";
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AStorageDevicesKeysAskingForPlaintextGetOnlyMirrors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, _, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = Secret }, cancellationToken: ct);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: Contracts.Daemon.V1.DeviceRole.Storage);
        await HoldsMirrorAsync(alice, storage, a, post.Id, ct);
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        await _world.StopAsync(storage);

        // Its keys in someone else's hands, with no storage node behind them, claiming to be one of Alice's own devices.
        await using InMemoryTransport box = _world.Network.CreateTransport(Path.Combine(_world.Root, "box"), Path.Combine(_world.Root, "box-staging"), storageEndpoint);
        await box.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await box.SetPeersAsync([new Peer(aliceEndpoint, PeerKind.OwnDevice)], ct);

        // Every feed: only mirrors come back. Main and self by their IDs: nothing.
        HeadsReply all = await AskAsync(box, aliceEndpoint, new HeadsQuery(a, null), a, ct);
        Assert.NotEmpty(all.Feeds);
        Assert.All(all.Feeds, f => Assert.Equal(FeedKind.Mirror, f.Name.Kind));
        HeadsReply named = await AskAsync(box, aliceEndpoint, new HeadsQuery(a, [FeedName.Main.FeedId(a), FeedName.Self.FeedId(a)]), a, ct);
        Assert.Empty(named.Feeds);

        // Blobs: neither the post nor main's batches are served; the mirror's batches are (it is a working peer).
        FolderLayout layout = new(alice.Options.Folder, a);
        string record = Directory.EnumerateFiles(layout.FeedDirectory(a, FeedName.Main), post.Id + ".md", SearchOption.AllDirectories).Single();
        HashValue recordHash = Hashing.Blake3(await File.ReadAllBytesAsync(record, ct));
        await Assert.ThrowsAsync<NetworkException>(() => box.FetchBytesAsync(recordHash, [aliceEndpoint], 1024 * 1024, ct));
        foreach (Head head in ReadHeads(layout.FeedDirectory(a, FeedName.Main)))
        {
            await Assert.ThrowsAsync<NetworkException>(() => box.FetchBytesAsync(head.BatchHash, [aliceEndpoint], Limits.BatchBytes, ct));
        }

        Assert.NotEmpty(await box.FetchBytesAsync(all.Feeds[0].Heads[0].BatchHash, [aliceEndpoint], Limits.BatchBytes, ct));
    }

    [Fact]
    public async Task AStorageDeviceTakesOnlyMirrorsWhateverAnOwnDeviceOffersIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, _, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = Secret }, cancellationToken: ct);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: Contracts.Daemon.V1.DeviceRole.Storage);
        await HoldsMirrorAsync(alice, storage, a, post.Id, ct);
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        EndpointKey aliceEndpoint = EndpointKey.Parse(aliceStatus.Endpoint);
        await _world.StopAsync(alice);
        string ownChain = Path.GetFileName(Assert.Single(Directory.EnumerateDirectories(Path.Combine(storage.Options.Folder, "feeds", "main", ".manifest"))));
        Assert.Contains(ReadHeads(new FolderLayout(alice.Options.Folder, a).FeedDirectory(a, FeedName.Main)), h => h.Signer.ToString() != ownChain);

        // A compromised laptop with Alice's endpoint offers her plaintext main next to the mirror, every blob of both
        // served to the storage device.
        FolderLayout layout = new(alice.Options.Folder, a);
        await using InMemoryTransport laptop = _world.Network.CreateTransport(alice.Options.Folder, Path.Combine(_world.Root, "laptop-staging"), aliceEndpoint);
        await laptop.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await laptop.SetPeersAsync([new Peer(storageEndpoint, PeerKind.OwnDevice)], ct);
        List<FeedHeads> offered = [new(FeedName.Main, FeedName.Main.FeedId(a), ReadHeads(layout.FeedDirectory(a, FeedName.Main))), .. SyncService.MirrorHeads(layout, a, null)];
        foreach (FeedHeads feed in offered)
        {
            foreach (string file in Directory.EnumerateFiles(layout.FeedDirectory(a, feed.Name), "*", SearchOption.AllDirectories))
            {
                await laptop.AddFileAsync(file, feed.FeedId, ct);
            }

            await laptop.SetFeedAccessAsync(feed.FeedId, [storageEndpoint], ct);
        }

        laptop.SetRequestHandler((_, _) => Task.FromResult<byte[]?>(SyncService.FittingReply(offered)));
        await storage.App.Services.GetRequiredService<StorageNode>().FetchNowAsync(ct);

        // It took nothing but mirror feeds, and nothing in its folder is readable. Its own `main` says where it is (SPEC 1.5
        // §12.4), in one chain, its own: nothing of what the laptop offered.
        string feeds = Path.Combine(storage.Options.Folder, "feeds");
        Assert.All(Directory.EnumerateDirectories(feeds).Where(d => Path.GetFileName(d) != "main"), d => Assert.StartsWith("mirror-", Path.GetFileName(d), StringComparison.Ordinal));
        string main = Path.Combine(feeds, "main");
        Assert.True(Directory.Exists(main));
        Assert.Equal(
            [$"presence/{storageEndpoint}.json"],
            Directory.EnumerateFiles(main, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(main, f).Replace('\\', '/')).Where(f => !f.StartsWith(".manifest/", StringComparison.Ordinal)));
        Assert.Equal(ownChain, Path.GetFileName(Assert.Single(Directory.EnumerateDirectories(Path.Combine(main, ".manifest")))));
        byte[] needle = Encoding.UTF8.GetBytes("old boathouse");
        foreach (string file in Directory.EnumerateFiles(storage.Options.Folder, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.Combine(".local", "logs"), StringComparison.Ordinal) && Path.GetFileName(f) != "daemon.lock"))
        {
            Assert.False((await File.ReadAllBytesAsync(file, ct)).AsSpan().IndexOf(needle) >= 0, $"{file} holds plaintext");
        }
    }

    [Fact]
    public async Task AFriendRefusesAMirrorItsStorageDeviceForged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(alice, "alice-store", "Home storage", role: Contracts.Daemon.V1.DeviceRole.Storage);
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        EndpointKey bobEndpoint = EndpointKey.Parse(bobStatus.Endpoint);
        long epoch = Epoch(alice, a);

        // Bob holds the epoch key and knows of the storage device, as a friend reading through it would.
        FolderLayout bobs = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        ContactStore contacts = bob.App.Services.GetRequiredService<ContactStore>();
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(bobs.FileInFeed(a, FeedName.Main, EpochKeys.PathOf(epoch))) && contacts.Get(a)?.Devices.FindByEndpoint(storageEndpoint) is not null),
            ct,
            TimeSpan.FromSeconds(60));
        Assert.True(bob.App.Services.GetRequiredService<EpochKeys>().TryGet(bobs, a, FeedName.Main, epoch, out Key32 key));
        DeviceList devices = contacts.Get(a)!.Devices;

        // The storage device's own signing key makes a mirror batch: a storage device may sign nothing but its presence
        // (SPEC §3.2), and a mirror only the owner's primary (§12.4). Everything else about the batch is in order.
        KeyStore keys = new(storage.Options);
        Assert.True(keys.TryUnlock(World.Passphrase, out DeviceSecrets? secrets, out UnlockFailure failure), failure.ToString());
        await _world.StopAsync(storage);
        using (secrets)
        {
            using Ed25519KeyPair forger = Ed25519KeyPair.FromSeed(secrets!.SigningSeed);
            FeedName mirror = Mirrors.MirrorOf(FeedName.Main, epoch);
            Key32 mirrorId = mirror.FeedId(a);
            string root = Path.Combine(_world.Root, "box");
            Directory.CreateDirectory(root);
            byte[] index = RandomNumberGenerator.GetBytes(256);
            Batch forged = Batch.Create(mirrorId, a, forger, 1, null, DateTimeOffset.UtcNow, null, [new AddOp("index/1", Hashing.Blake3(index), index.Length, "cipher")]);
            Head head = Head.Create(forged, null, null, DateTimeOffset.UtcNow, forger);

            await using InMemoryTransport box = _world.Network.CreateTransport(root, Path.Combine(_world.Root, "box-staging"), storageEndpoint);
            await box.StartAsync(NetworkOptions.LoopbackOnly, ct);
            await box.SetPeersAsync([new Peer(bobEndpoint, PeerKind.Peer)], ct);
            foreach ((string name, ReadOnlyMemory<byte> bytes) in new[] { ("batch.json", forged.StoredBytes), ("index", (ReadOnlyMemory<byte>)index) })
            {
                string file = Path.Combine(root, name);
                await File.WriteAllBytesAsync(file, bytes, ct);
                await box.AddFileAsync(file, mirrorId, ct);
            }

            await box.SetFeedAccessAsync(mirrorId, [bobEndpoint], ct);
            box.SetRequestHandler((_, _) => Task.FromResult<byte[]?>(SyncService.FittingReply([new FeedHeads(mirror, mirrorId, [head])])));

            // Bob refuses it while opening the mirror, before the sync engine sees anything.
            List<string> refusals = [];
            MirrorSource? source = await new MirrorReader(bob.Options.Folder).OpenAsync(bob.Core.Network!, a, FeedName.Main, epoch, key, devices, [storageEndpoint], null, ct, refusals);
            Assert.Null(source);
            Assert.Contains(refusals, r => r.Contains("doesn't verify", StringComparison.Ordinal));
        }
    }

    /// <summary>Waits until the storage device's newest index, opened with Alice's key, lists the post.</summary>
    private static async Task HoldsMirrorAsync(RunningDaemon alice, RunningDaemon storage, IdentityKey a, string postId, CancellationToken ct)
    {
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        FolderLayout aliceLayout = new(alice.Options.Folder, a);
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                long epoch = Epoch(alice, a);
                if (!alice.App.Services.GetRequiredService<EpochKeys>().TryGet(aliceLayout, a, FeedName.Main, epoch, out Key32 key)
                    || Mirrors.LatestIndex(new FolderLayout(storage.Options.Folder, a), a, FeedName.Main, epoch, key) is not { } index)
                {
                    return false;
                }

                string? record = Directory.EnumerateFiles(aliceLayout.FeedDirectory(a, FeedName.Main), postId + ".md", SearchOption.AllDirectories).FirstOrDefault();
                if (record is null)
                {
                    return false;
                }

                HashValue plain = Hashing.Blake3(await File.ReadAllBytesAsync(record, ct));
                return index.Entries.Any(e => e.Plain == plain);
            },
            ct,
            TimeSpan.FromSeconds(60));
    }

    /// <summary>The epoch in Alice's own <c>main</c> <c>audience.json</c> (read alone: verifying the feed while she writes could race).</summary>
    private static long Epoch(RunningDaemon alice, IdentityKey a)
    {
        string path = new FolderLayout(alice.Options.Folder, a).FileInFeed(a, FeedName.Main, "audience.json");
        Assert.True(AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out string? error), error);
        return audience.Epoch;
    }

    private static async Task<HeadsReply> AskAsync(InMemoryTransport from, EndpointKey to, HeadsQuery query, IdentityKey owner, CancellationToken ct)
    {
        byte[] answer = await from.RequestAsync(to, query.ToBytes(), null, TimeSpan.FromSeconds(10), ct);
        Assert.True(Message.TryParse(answer, out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(HeadsReply.Type, type);
        Assert.True(HeadsReply.TryRead(message, owner, out HeadsReply? reply, out error), error);
        return reply;
    }

    private static List<Head> ReadHeads(string feedDirectory)
    {
        string manifests = Path.Combine(feedDirectory, ".manifest");
        return [.. (Directory.Exists(manifests) ? Directory.EnumerateDirectories(manifests) : [])
            .Select(chain => Path.Combine(chain, "head.json"))
            .Where(File.Exists)
            .Select(path => Head.TryParse(File.ReadAllBytes(path), out Head? head, out _) ? head : null)
            .OfType<Head>()];
    }
}
