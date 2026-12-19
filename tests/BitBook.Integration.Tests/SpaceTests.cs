// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Daemon.Tests;
using BitBook.Net.InMemory;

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
}
