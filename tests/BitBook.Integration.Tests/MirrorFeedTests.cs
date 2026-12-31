// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Mirrors;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Mirror feeds (SPEC §12.4, TODO 5.1c): the primary's encrypted copy of an audience feed holds no plaintext, is a
/// valid feed of its own, and a member's device with nothing but its epoch key and the ciphertext gets back every file
/// of the feed, each checked against its hash. Storage devices, which hold mirrors, come with TODO 5.1d; until then this
/// drives the mirror service directly with the owner's keys.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class MirrorFeedTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AMemberGetsTheWholeFeedBackFromItsMirrorAndTheMirrorHoldsNoPlaintext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey b = IdentityKey.Parse(bobStatus.Identity);
        FolderLayout aliceLayout = new(alice.Options.Folder, a);
        const string Secret = "A post only friends may read: the lake at dawn.";
        string photo = Path.Combine(_world.Root, "dawn.jpg");
        byte[] photoBytes = [0xFF, 0xD8, 0xFF, .. Encoding.UTF8.GetBytes("pretend JPEG of the lake at dawn"), .. Enumerable.Range(0, 200_000).Select(i => (byte)i)];
        await File.WriteAllBytesAsync(photo, photoBytes, ct);
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = Secret, AttachmentFiles = { photo } }, cancellationToken: ct);

        long epoch = (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch;
        await World.EventuallyAsync(() => Task.FromResult(alice.App.Services.GetRequiredService<EpochKeys>().TryGet(aliceLayout, a, FeedName.Main, epoch, out _)), ct);

        // Alice's primary writes the mirror of her main feed.
        Mirrors mirrors = alice.App.Services.GetRequiredService<Mirrors>();
        Assert.True(alice.App.Services.GetRequiredService<KeyStore>().TryUnlock(World.Passphrase, out DeviceSecrets? secrets, out _));
        using DeviceSecrets keys = secrets!;
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(keys.SigningSeed);
        Assert.True(FeedLoader.TryLoadDevices(aliceLayout, a, out DeviceList? devices, out string? error), error);
        FeedName mirror = Mirrors.MirrorOf(FeedName.Main, epoch);
        Assert.Equal(mirror.Name, await mirrors.MaintainAsync(aliceLayout, a, devices, FeedName.Main, signer, ct));

        // It's a valid feed signed by the primary, carrying only ciphertext, readers.json and devices.json.
        LoadedFeed loaded = await FeedLoader.LoadAsync(aliceLayout, a, mirror, devices, null, ct);
        Assert.Empty(loaded.Problems.Select(p => $"{p.Path}: {p.Reason}"));
        string mirrorDirectory = aliceLayout.FeedDirectory(a, mirror);
        foreach (string file in Directory.EnumerateFiles(mirrorDirectory, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".manifest", StringComparison.Ordinal)))
        {
            string relative = Path.GetRelativePath(mirrorDirectory, file).Replace('\\', '/');
            Assert.True(relative is "devices.json" or "readers.json" || relative.StartsWith("c/", StringComparison.Ordinal) || relative.StartsWith("index/", StringComparison.Ordinal), relative);
            byte[] bytes = await File.ReadAllBytesAsync(file, ct);
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes("lake at dawn")), $"{relative} holds plaintext");
        }

        Assert.True(ReadersDocument.TryParse(await File.ReadAllBytesAsync(Path.Combine(mirrorDirectory, "readers.json"), ct), out ReadersDocument? readers, out error), error);
        Assert.Equal(Endpoints(alice, a).Concat(Endpoints(bob, b)).Select(e => e.ToString()).Order(StringComparer.Ordinal), readers.Endpoints.Select(e => e.ToString()));

        // Bob, with only his copy of the epoch key, opens the index and every ciphertext: the feed's every file comes back.
        await World.EventuallyAsync(() => Task.FromResult(bob.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(bob.Options.Folder, b), a, FeedName.Main, epoch, out _)), ct, TimeSpan.FromSeconds(30));
        Assert.True(bob.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(bob.Options.Folder, b), a, FeedName.Main, epoch, out Key32 bobsKey));
        MirrorIndex index = Assert.IsType<MirrorIndex>(Mirrors.LatestIndex(aliceLayout, a, FeedName.Main, epoch, bobsKey));
        Assert.Equal(FeedName.Main.FeedId(a), index.FeedId);
        HashSet<HashValue> recovered = [];
        bool sawPhoto = false;
        bool sawPost = false;
        foreach (MirrorEntry entry in index.Entries)
        {
            byte[] cipher = await File.ReadAllBytesAsync(Path.Combine(mirrorDirectory, MirrorIndex.CipherPath(entry.Cipher)), ct);
            Assert.Equal(entry.Cipher, Hashing.Blake3(cipher));
            Assert.True(EncryptedBlob.TryDecrypt(cipher, EncryptedBlob.BlobKey(bobsKey, entry.Plain), entry.Plain, out byte[]? plain, out long blobEpoch, out error), error);
            Assert.Equal((epoch, entry.Size), (blobEpoch, (long)plain.Length));
            recovered.Add(entry.Plain);
            sawPhoto |= plain.AsSpan().SequenceEqual(photoBytes);
            sawPost |= Contains(plain, Encoding.UTF8.GetBytes(Secret));
        }

        Assert.True(sawPhoto && sawPost);
        HashSet<HashValue> feedFiles = await FeedFileHashesAsync(aliceLayout.FeedDirectory(a, FeedName.Main), ct);
        Assert.Equal(feedFiles, recovered);

        // Nothing new, nothing written; a new post adds only its own files, in a newer index with every entry left.
        Assert.Null(await mirrors.MaintainAsync(aliceLayout, a, devices, FeedName.Main, signer, ct));
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "A second post." }, cancellationToken: ct);
        Assert.Equal(mirror.Name, await mirrors.MaintainAsync(aliceLayout, a, devices, FeedName.Main, signer, ct));
        MirrorIndex newer = Assert.IsType<MirrorIndex>(Mirrors.LatestIndex(aliceLayout, a, FeedName.Main, epoch, bobsKey));
        Assert.Equal(index.Seq + 1, newer.Seq);
        // Exactly the files the feed holds now are in it: the head the post replaced has left, and so has the index before.
        Assert.Equal(await FeedFileHashesAsync(aliceLayout.FeedDirectory(a, FeedName.Main), ct), newer.Entries.Select(e => e.Plain).ToHashSet());
        Assert.Equal([newer.Path], Directory.EnumerateFiles(Path.Combine(mirrorDirectory, "index")).Select(f => $"index/{Path.GetFileName(f)}"));
        Assert.Equal(newer.Entries.Select(e => MirrorIndex.CipherPath(e.Cipher)).Order(StringComparer.Ordinal), Directory.EnumerateFiles(Path.Combine(mirrorDirectory, "c")).Select(f => $"c/{Path.GetFileName(f)}").Order(StringComparer.Ordinal));
        loaded = await FeedLoader.LoadAsync(aliceLayout, a, mirror, devices, null, ct);
        Assert.Empty(loaded.Problems.Select(p => $"{p.Path}: {p.Reason}"));

        // Without a storage device the primary's own passes write nothing: no disk is spent on mirrors nobody holds.
        Assert.False(Mirrors.HasStorage(devices));
        Assert.Empty(await mirrors.MaintainAllAsync(a, signer, ct));
    }

    private static IEnumerable<EndpointKey> Endpoints(RunningDaemon daemon, IdentityKey identity)
    {
        Assert.True(FeedLoader.TryLoadDevices(new FolderLayout(daemon.Options.Folder, identity), identity, out DeviceList? devices, out string? error), error);
        return devices.Devices.Where(d => !d.IsRevoked && d.Role is Core.Devices.DeviceRole.Full or Core.Devices.DeviceRole.Node).Select(d => d.Endpoint);
    }

    private static async Task<HashSet<HashValue>> FeedFileHashesAsync(string directory, CancellationToken ct)
    {
        HashSet<HashValue> hashes = [];
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => !Path.GetRelativePath(directory, f).StartsWith("keys", StringComparison.Ordinal)))
        {
            hashes.Add(await Hashing.Blake3FileAsync(file, ct));
        }

        return hashes;
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
}
