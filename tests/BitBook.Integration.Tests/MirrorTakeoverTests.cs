// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Mirrors;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// A new primary goes on from the mirrors its predecessor left on the storage device (SPEC §12.4, TODO 5.41): nothing is
/// encrypted and uploaded twice, and what's deleted later still leaves the old copies.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class MirrorTakeoverTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ANewPrimaryGoesOnFromWhatItsPredecessorMirrored()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, Status status, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(status.Identity);
        (RunningDaemon storage, _) = await _world.PairAsync(laptop, "alice-store", "Home storage", role: DeviceRole.Storage);
        (RunningDaemon desktop, Status desktopStatus) = await _world.PairAsync(laptop, "alice-desktop", "Desktop");
        long epoch = World.MainEpoch(laptop, status);
        string photo = Path.Combine(_world.Root, "lake.jpg");
        await File.WriteAllBytesAsync(photo, [0xFF, 0xD8, 0xFF, .. Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7))], ct);
        HashValue picture = Hashing.Blake3(await File.ReadAllBytesAsync(photo, ct));
        CreatePostResponse regretted = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "I'll regret this.", AttachmentFiles = { photo } }, cancellationToken: ct);
        CreatePostResponse kept = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "This one stays." }, cancellationToken: ct);
        HashValue keptRecord = HashOf(laptop, a, kept.Id);
        await OnStorageAsync(storage, laptop, a, epoch, index => Lists(index, picture) && Lists(index, keptRecord), ct);
        await World.EventuallyAsync(() => Task.FromResult(Held(desktop, a, regretted.Id) is not null && Held(desktop, a, kept.Id) is not null), ct, TimeSpan.FromSeconds(60));
        MirrorIndex before = Index(laptop, laptop, a, epoch)!;

        await laptop.Client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(desktop, status) == epoch + 1), ct, TimeSpan.FromSeconds(30));
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bob.Core.GetStatus().Identity)).FileInFeed(a, FeedName.Main, EpochKeys.PathOf(epoch + 1)))),
            ct, TimeSpan.FromSeconds(60));
        await _world.StopAsync(bob);
        await _world.StopAsync(laptop);
        CreatePostResponse after = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "From the new main device." }, cancellationToken: ct);
        HashValue newRecord = HashOf(desktop, a, after.Id);

        // What the laptop mirrored isn't mirrored again: the new epoch's mirror has only what came since.
        await OnStorageAsync(storage, desktop, a, epoch + 1, index => Lists(index, newRecord), ct);
        MirrorIndex fresh = Index(storage, desktop, a, epoch + 1)!;
        Assert.Empty(fresh.Entries.Select(e => e.Plain).Intersect(before.Entries.Select(e => e.Plain)));
        Assert.False(Lists(fresh, picture) || Lists(fresh, keptRecord));

        // The laptop's encrypted copies come too, so another storage device could get them from here.
        await World.EventuallyAsync(() => Task.FromResult(before.Entries.All(e => File.Exists(Copy(desktop, a, epoch, e.Cipher)))), ct, TimeSpan.FromSeconds(60));

        // Deleting what the laptop had mirrored takes the copies off the storage device and this one.
        HashValue copy = before.Entries.Single(e => e.Plain == picture).Cipher;
        await desktop.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = regretted.Id }, cancellationToken: ct);
        await OnStorageAsync(storage, desktop, a, epoch, index => !Lists(index, picture) && Lists(index, keptRecord), ct);
        await World.EventuallyAsync(() => Task.FromResult(!File.Exists(Copy(storage, a, epoch, copy)) && !File.Exists(Copy(desktop, a, epoch, copy))), ct, TimeSpan.FromSeconds(60));

        // Its index is far past the laptop's, which may still have written one before it heard.
        Assert.True(Index(storage, desktop, a, epoch)!.Seq > before.Seq + 1000);

        // With both of Alice's computers off, Bob gets the new post from the storage device.
        await OnStorageAsync(storage, desktop, a, epoch + 1, index => index.Seq >= fresh.Seq, ct);
        await _world.StopAsync(desktop);
        RunningDaemon back = await _world.StartAgainAsync("bob");
        await World.EventuallyAsync(
            async () =>
            {
                await back.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return (await back.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == after.Id && p.Body == "From the new main device.");
            },
            ct, TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task ANewPrimaryWaitsForTheStorageDeviceBeforeItEncryptsAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, Status status) = await _world.PersonAsync("alice", "Alice");
        IdentityKey a = IdentityKey.Parse(status.Identity);
        (RunningDaemon storage, _) = await _world.PairAsync(laptop, "alice-store", "Home storage", role: DeviceRole.Storage);
        (RunningDaemon desktop, Status desktopStatus) = await _world.PairAsync(laptop, "alice-desktop", "Desktop");
        long epoch = World.MainEpoch(laptop, status);
        CreatePostResponse first = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before." }, cancellationToken: ct);
        HashValue firstRecord = HashOf(laptop, a, first.Id);
        await OnStorageAsync(storage, laptop, a, epoch, index => Lists(index, firstRecord), ct);
        await World.EventuallyAsync(() => Task.FromResult(Held(desktop, a, first.Id) is not null), ct, TimeSpan.FromSeconds(60));
        await _world.StopAsync(storage);

        List<IReadOnlyList<string>> passes = [];
        desktop.App.Services.GetRequiredService<Mirrors>().Mirrored += (_, written) =>
        {
            lock (passes)
            {
                passes.Add(written);
            }
        };
        await laptop.Client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(desktop, status) == epoch + 1), ct, TimeSpan.FromSeconds(30));
        CreatePostResponse second = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "After." }, cancellationToken: ct);
        int soFar;
        lock (passes)
        {
            soFar = passes.Count;
        }

        desktop.App.Services.GetRequiredService<Mirrors>().Request();
        await World.EventuallyAsync(
            () =>
            {
                lock (passes)
                {
                    return Task.FromResult(passes.Count > soFar);
                }
            },
            ct, TimeSpan.FromSeconds(30));
        Assert.False(Directory.Exists(new FolderLayout(desktop.Options.Folder, a).FeedDirectory(a, Mirrors.MirrorOf(FeedName.Main, epoch + 1))));

        // The storage device is back: its list first, then only what's new.
        storage = await _world.StartAgainAsync("alice-store");
        HashValue secondRecord = HashOf(desktop, a, second.Id);
        await OnStorageAsync(storage, desktop, a, epoch + 1, index => Lists(index, secondRecord), ct);
        Assert.False(Lists(Index(storage, desktop, a, epoch + 1)!, firstRecord));
    }

    [Fact]
    public async Task WithANewEmptyStorageDeviceANewPrimaryMirrorsEverything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, Status status) = await _world.PersonAsync("alice", "Alice");
        IdentityKey a = IdentityKey.Parse(status.Identity);
        (RunningDaemon desktop, Status desktopStatus) = await _world.PairAsync(laptop, "alice-desktop", "Desktop", canAddDevices: true);
        long epoch = World.MainEpoch(laptop, status);
        CreatePostResponse first = await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Before." }, cancellationToken: ct);
        HashValue firstRecord = HashOf(laptop, a, first.Id);
        await World.EventuallyAsync(() => Task.FromResult(Held(desktop, a, first.Id) is not null), ct, TimeSpan.FromSeconds(60));
        await laptop.Client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(desktop, status) == epoch + 1), ct, TimeSpan.FromSeconds(30));

        // Nobody ever mirrored the earlier epoch, and the storage device says so.
        (RunningDaemon storage, _) = await _world.PairAsync(desktop, "alice-store", "Home storage", role: DeviceRole.Storage);
        await OnStorageAsync(storage, desktop, a, epoch + 1, index => Lists(index, firstRecord), ct);
    }

    private static bool Lists(MirrorIndex index, HashValue plain) => index.Entries.Any(e => e.Plain == plain);

    private static async Task OnStorageAsync(RunningDaemon storage, RunningDaemon reader, IdentityKey a, long epoch, Func<MirrorIndex, bool> holds, CancellationToken ct)
    {
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return Index(storage, reader, a, epoch) is { } index && holds(index);
            },
            ct, TimeSpan.FromSeconds(60));
    }

    /// <summary>The newest index of main's mirror in <paramref name="holder"/>'s folder, opened with <paramref name="reader"/>'s key.</summary>
    private static MirrorIndex? Index(RunningDaemon holder, RunningDaemon reader, IdentityKey a, long epoch) =>
        reader.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(reader.Options.Folder, a), a, FeedName.Main, epoch, out Key32 key)
            ? Mirrors.LatestIndex(new FolderLayout(holder.Options.Folder, a), a, FeedName.Main, epoch, key)
            : null;

    private static string Copy(RunningDaemon holder, IdentityKey a, long epoch, HashValue cipher) =>
        new FolderLayout(holder.Options.Folder, a).FileInFeed(a, Mirrors.MirrorOf(FeedName.Main, epoch), MirrorIndex.CipherPath(cipher));

    private static string? Held(RunningDaemon daemon, IdentityKey a, string postId)
    {
        string main = new FolderLayout(daemon.Options.Folder, a).FeedDirectory(a, FeedName.Main);
        return Directory.EnumerateFiles(main, postId + ".md", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static HashValue HashOf(RunningDaemon daemon, IdentityKey a, string postId) => Hashing.Blake3(File.ReadAllBytes(Held(daemon, a, postId)!));
}
