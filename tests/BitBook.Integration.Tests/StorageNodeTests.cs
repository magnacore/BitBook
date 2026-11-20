// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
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
        (RunningDaemon alice, Status aliceStatus, _, _) = await _world.BefriendAsync(ct);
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
        long epoch = (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch;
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

        // Only mirror feeds, and nothing readable anywhere in its folder.
        string feeds = Path.Combine(storage.Options.Folder, "feeds");
        Assert.All(Directory.EnumerateDirectories(feeds), d => Assert.StartsWith("mirror-", Path.GetFileName(d), StringComparison.Ordinal));
        byte[] needle = Encoding.UTF8.GetBytes("old boathouse");
        foreach (string file in Directory.EnumerateFiles(storage.Options.Folder, "*", SearchOption.AllDirectories).Where(f => !f.Contains(Path.Combine(".local", "logs"), StringComparison.Ordinal) && Path.GetFileName(f) != "daemon.lock"))
        {
            Assert.False((await File.ReadAllBytesAsync(file, ct)).AsSpan().IndexOf(needle) >= 0, $"{file} holds plaintext");
        }

        // Its API says what it is; it has no timeline to show.
        Assert.Equal(DaemonState.Running, (await storage.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
    }

    [Fact]
    public async Task AFriendGetsPostsFromTheOwnersStorageDeviceWhileTheOwnerIsOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        (RunningDaemon storage, _) = await _world.PairAsync(alice, "alice-store", "Home storage", role: DeviceRole.Storage);
        long epoch = (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch;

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
        await World.EventuallyAsync(
            async () =>
            {
                await back.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return (await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == posted.Id && p.Body == "Written while you were away.");
            },
            ct,
            TimeSpan.FromSeconds(90));
    }

    /// <summary>Whether the newest mirror index held in <paramref name="holder"/> (opened with Alice's key) lists the record of <paramref name="postId"/>.</summary>
    private static bool MirrorHolds(RunningDaemon alice, string holder, IdentityKey a, long epoch, string postId)
    {
        FolderLayout aliceLayout = new(alice.Options.Folder, a);
        if (!alice.App.Services.GetRequiredService<EpochKeys>().TryGet(aliceLayout, a, FeedName.Main, epoch, out Key32 key)
            || Mirrors.LatestIndex(new FolderLayout(holder, a), a, FeedName.Main, epoch, key) is not { } index)
        {
            return false;
        }

        string? record = Directory.EnumerateFiles(aliceLayout.FeedDirectory(a, FeedName.Main), postId + ".md", SearchOption.AllDirectories).FirstOrDefault();
        return record is not null && index.Entries.Any(e => e.Plain == Core.Crypto.Hashing.Blake3(File.ReadAllBytes(record)));
    }
}
