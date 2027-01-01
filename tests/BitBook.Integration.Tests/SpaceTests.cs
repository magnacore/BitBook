// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Tests;
using BitBook.Net.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace BitBook.Integration.Tests;

/// <summary>
/// Deleted posts free their space (TODO 5.19): the blob store lets a removed file's blob go once no own post uses the
/// same bytes, so a deleted video's copied parts don't stay in <c>.local/</c>.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class SpaceTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ADeletedPostsFileLeavesTheBlobStoreOnceNoOtherPostUsesIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        InMemoryTransport store = Assert.IsType<InMemoryTransport>(alice.Core.Network);
        byte[] bytes = [.. Enumerable.Range(0, 40_000).Select(i => (byte)(i % 251))];
        HashValue hash = Hashing.Blake3(bytes);
        string first = Path.Combine(_world.Root, "lake.jpg");
        string second = Path.Combine(_world.Root, "lake-again.jpg");
        await File.WriteAllBytesAsync(first, bytes, ct);
        await File.WriteAllBytesAsync(second, bytes, ct);

        // Two posts with the same picture: one blob.
        CreatePostResponse one = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Lake", AttachmentFiles = { first } }, cancellationToken: ct);
        CreatePostResponse two = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Lake again", AttachmentFiles = { second } }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(store.Holds(hash)), ct, TimeSpan.FromSeconds(30));

        // The first goes: the other still uses those bytes, so the blob stays.
        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = one.Id }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await alice.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.All(p => p.Id != one.Id), ct, TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        Assert.True(store.Holds(hash));

        // The second goes too: nothing uses it any more, and the store lets it go.
        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = two.Id }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(!store.Holds(hash)), ct, TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// What a friend deleted leaves this device's blob store too, its text included, two sweeps later; everything the folder
    /// has stays (TODO 5.42).
    /// </summary>
    [Fact]
    public async Task WhatAFriendDeletedLeavesTheBlobStoreAfterTwoSweeps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey b = IdentityKey.Parse(bobStatus.Identity);
        InMemoryTransport store = Assert.IsType<InMemoryTransport>(bob.Core.Network);
        string folder = new FolderLayout(bob.Options.Folder, b).FeedDirectory(a, FeedName.Main);
        async Task<(string Id, HashValue Record)> PostAsync(string body)
        {
            CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = body }, cancellationToken: ct);
            string? file = null;
            await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(folder) && (file = Directory.EnumerateFiles(folder, post.Id + ".md", SearchOption.AllDirectories).FirstOrDefault()) is not null), ct, TimeSpan.FromSeconds(30));
            return (post.Id, Hashing.Blake3(await File.ReadAllBytesAsync(file!, ct)));
        }

        (string regrettedId, HashValue regretted) = await PostAsync("I'll regret this.");
        (_, HashValue lasting) = await PostAsync("This one stays.");
        await alice.Client.DeleteRecordAsync(new DeleteRecordRequest { Id = regrettedId }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(!Directory.EnumerateFiles(folder, regrettedId + ".md", SearchOption.AllDirectories).Any(f => !f.Contains("deletes", StringComparison.Ordinal))), ct, TimeSpan.FromSeconds(30));
        Assert.Equal((true, true), (store.Holds(regretted), store.Holds(lasting)));

        // One sweep only marks it: a download is in the store a moment before its file is in the folder.
        BlobSweep sweep = bob.App.Services.GetRequiredService<BlobSweep>();
        Assert.Equal(0, await sweep.SweepAsync(store, b, ct));
        Assert.True(store.Holds(regretted));

        // A file whose batch isn't here yet, as in a sync that was cut short, stays however long that takes.
        string early = Path.Combine(folder, "media", "2026", "early.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(early)!);
        await File.WriteAllTextAsync(early, "Its batch comes later.", ct);
        HashValue waiting = (await store.AddFileAsync(early, null, ct)).Hash;

        IReadOnlyList<HashValue> before = await store.ListBlobsAsync(ct);
        Assert.InRange(await sweep.SweepAsync(store, b, ct), 1, before.Count - 1);
        Assert.Equal((false, true), (store.Holds(regretted), store.Holds(lasting)));
        await sweep.SweepAsync(store, b, ct);
        Assert.True(store.Holds(waiting));

        // Every batch and file of Alice's that Bob's folder has is still served to their friends.
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "head.json"))
        {
            Assert.True(store.Holds(Hashing.Blake3(await File.ReadAllBytesAsync(file, ct))), file);
        }
    }
}
