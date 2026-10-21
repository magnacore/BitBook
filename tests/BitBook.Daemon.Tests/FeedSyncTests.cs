// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Watching;
using BitBook.Net;
using BitBook.Net.InMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>
/// The fetch pipeline against a friend whose keys the test holds, so it can also send what a broken or malicious
/// friend would (SPEC §8.4): foreign heads, heads of another feed, forks, invalid records.
/// </summary>
public sealed class FeedSyncTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = Rfc3339.Parse("2026-10-21T08:00:00Z");
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "feedsync", Guid.NewGuid().ToString("N")[..8]);
    private readonly InMemoryNetwork _network = new();
    private readonly MediaPolicy _policy = new(50L * 1024 * 1024, 500L * 1024 * 1024, _ => false);
    private PendingIdentity _alice = null!;
    private DeviceList _aliceDevices = null!;
    private Ed25519KeyPair _aliceSigner = null!;
    private FeedWriter _aliceWriter = null!;
    private FeedWriter _bobWriter = null!;
    private InMemoryTransport _aliceNet = null!;
    private InMemoryTransport _bobNet = null!;
    private IdentityKey _bob;
    private PurgeList _purged = null!;
    private FeedSync _sync = null!;

    private string AliceFolder => Path.Combine(_root, "alice");

    private string BobFolder => Path.Combine(_root, "bob");

    public async ValueTask InitializeAsync()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        _alice = new KeyStore(new DaemonOptions(AliceFolder, _root, "bitbook-net", Path.Combine(_root, "a.id"), new KdfSettings(2, 65536))).Prepare("passphrase", identityOffline: false);
        _aliceWriter = new FeedWriter(AliceFolder, TimeProvider.System);
        _aliceDevices = await Genesis.PublishAsync(_aliceWriter, _alice, "Laptop", "Alice", Now, ct);
        _aliceSigner = Ed25519KeyPair.FromSeed(_alice.Device.SigningSeed);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(_alice.Device.EndpointSeed);
        _aliceNet = _network.CreateTransport(AliceFolder, Path.Combine(_root, "a-staging"), new EndpointKey(endpoint.PublicKey));
        _bobNet = _network.CreateTransport(BobFolder, Path.Combine(_root, "b-staging"));
        await _aliceNet.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await _bobNet.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await _aliceNet.SetPeersAsync([new Peer(_bobNet.LocalEndpoint, PeerKind.Peer)], ct);
        await _bobNet.SetPeersAsync([new Peer(_aliceNet.LocalEndpoint, PeerKind.Peer)], ct);
        await _aliceNet.SetFeedAccessAsync(FeedName.Main.FeedId(_alice.Identity), [_bobNet.LocalEndpoint], ct);
        using Ed25519KeyPair bobKey = Ed25519KeyPair.Generate();
        _bob = new IdentityKey(bobKey.PublicKey);
        _bobWriter = new FeedWriter(BobFolder, TimeProvider.System);
        _purged = new PurgeList(BobFolder);
        _sync = new FeedSync(new DaemonOptions(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536)), _bobWriter, _purged, NullLogger<FeedSync>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _aliceNet.DisposeAsync();
        await _bobNet.DisposeAsync();
        _aliceSigner.Dispose();
        _alice.Dispose();
        _aliceWriter.Dispose();
        _bobWriter.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AFeedArrivesVerifiedAndLaterOnlyItsNewBatches()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid first = await PostAsync("One", ct);
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal(2, result.NewBatches);
        Assert.Empty(result.Problems);
        LoadedFeed copy = await LoadCopyAsync(ct);
        Assert.Empty(copy.Problems);
        Assert.Empty(copy.Missing);
        Assert.Equal([first], copy.Records.Posts.Select(p => p.Record.Id));

        await PostAsync("Two", ct);
        result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal((1, 1), (result.NewBatches, result.Files));
        Assert.Equal(2, (await LoadCopyAsync(ct)).Records.Posts.Count);
        Assert.Equal(0, (await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct)).NewBatches);
    }

    [Fact]
    public async Task HeadsOfStrangersOrOfAnotherFeedAreRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await PostAsync("One", ct);
        Head real = await ServeAndHeadAsync(FeedName.Main, ct);

        // A device Alice never listed signs a head (and its batch) over her main feed.
        using Ed25519KeyPair mallory = Ed25519KeyPair.Generate();
        Batch forged = Batch.Create(real.Feed, real.Owner, mallory, 1, null, Now, null, []);
        Head foreign = Head.Create(forged, null, null, Now, mallory);
        SyncResult result = await SyncAsync([foreign], ct);
        Assert.Contains(result.Problems, p => p.Contains("doesn't list", StringComparison.Ordinal));

        // Alice's own self-feed head, offered as her main feed's.
        Head self = await ServeAndHeadAsync(FeedName.Self, ct);
        result = await SyncAsync([self], ct);
        Assert.Contains(result.Problems, p => p.Contains("another feed", StringComparison.Ordinal));
        Assert.False(result.Changed);
        Assert.False(Directory.Exists(CopyDirectory()));
    }

    [Fact]
    public async Task AForkOfAHeldChainIsRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await PostAsync("One", ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Head held = await ServeAndHeadAsync(FeedName.Main, ct);

        // The same device signs a different batch at the seq Bob already holds (SPEC §8.4 step 2).
        Batch tip = ReadBatch(held);
        Batch other = Batch.Create(tip.Feed, tip.Owner, _aliceSigner, tip.Seq, tip.Prev, Now.AddMinutes(1), null, []);
        Batch next = Batch.Create(tip.Feed, tip.Owner, _aliceSigner, tip.Seq + 1, other.Hash, Now.AddMinutes(2), null, []);
        await ServeBytesAsync(other.StoredBytes, ct);
        await ServeBytesAsync(next.StoredBytes, ct);
        SyncResult result = await SyncAsync([Head.Create(next, null, held.Audience, Now.AddMinutes(2), _aliceSigner)], ct);
        Assert.Contains(result.Problems, p => p.Contains("forks", StringComparison.Ordinal));
        Assert.Equal(0, result.NewBatches);
        Assert.Empty((await LoadCopyAsync(ct)).Problems);
    }

    [Fact]
    public async Task AnInvalidRecordInAValidBatchIsNeverStored()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Signed by Alice's own device, but naming Bob as the post's author: a post must be the owner's (SPEC §6.7).
        Ulid id = Ulid.New(Now);
        byte[] record = RecordWriter.Post(new RecordHeader(id, _bob, Now), "main", [], "Not mine", _aliceSigner);
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(path, "post", record)], ct);
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.StartsWith(path, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));
    }

    [Fact]
    public async Task ABatchBreakingTheFeedsRulesIsRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Signed by Alice's own device, but a self-feed event has no place in her main feed (SPEC §4.1, §8.4 step 1).
        Ulid id = Ulid.New(Now);
        byte[] selfEvent = Core.SelfFeed.SelfEvent.Create(id, Now, Core.SelfFeed.SelfEventNames.Blocked, new Core.Formats.JsonObject([new("identity", new Core.Formats.JsonString(_bob.ToString()))]), _aliceSigner);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite($"events/{FeedPaths.YearMonth(id)}/{id}.json", "event", selfEvent)], ct);
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal(0, result.NewBatches);
        Assert.NotEmpty(result.Problems);
        Assert.False(Directory.Exists(Path.Combine(CopyDirectory(), "events")));
    }

    [Fact]
    public async Task PurgedFilesAreNeverFetchedAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid id = await PostAsync("Purge me", ct);
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        _purged.Add(_alice.Identity, FeedName.Main, path);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), "profile.md")));
    }

    [Fact]
    public async Task AFileRemovedByHandIsNotFetchedAgainWhileThePurgeIsDecided()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid id = await PostAsync("Remove me by hand", ct);
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        DaemonOptions bobOptions = new(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536));
        await using FeedIndexer indexer = new(bobOptions, _bobWriter, _purged, NullLogger<FeedIndexer>.Instance);
        await indexer.StartAsync(_bob, ct);
        FeedSync sync = new(bobOptions, _bobWriter, _purged, NullLogger<FeedSync>.Instance, indexer);
        await sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, ct);
        indexer.Queue(_alice.Identity, FeedName.Main);
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while ((await indexer.FilesAsync(_alice.Identity, FeedName.Main, ct))?.Any(f => f.Path == path) != true)
        {
            Assert.True(DateTime.UtcNow < deadline, "the index never saw the post");
            await Task.Delay(50, ct);
        }

        // The person deletes it; the next sync (before the watcher has decided) must not bring it back.
        File.Delete(Path.Combine(CopyDirectory(), path));
        await sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, ct);
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));
    }

    [Fact]
    public async Task AHashSequenceIsReassembledAndCheckedBeforeItLands()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string video = Path.Combine(_root, "trip.mp4");
        await using (FileStream file = new(video, FileMode.CreateNew))
        {
            file.SetLength(Limits.RawBlobMaxBytes + 1024);
        }

        Ulid id = Ulid.New(Now);
        string temporary = _aliceWriter.NewTemporaryPath();
        BlobHashes hashes = await BlobHasher.CopyAsync(video, temporary, ct);
        string media = FeedPaths.MediaPath(id, "trip.mp4");
        Attachment attachment = new(media, null, "video/mp4", hashes.Size, hashes.FileHash, BlobKind.HashSeq, hashes.Hash, hashes.PartSize);
        byte[] record = RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [attachment], "Trip", _aliceSigner);
        await _aliceWriter.PublishAsync(
            _alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(RecordValidator.ExpectedPath(RecordKind.Post, id)!, "post", record)], ct, [new StagedFile(media, "media", temporary, hashes)]);

        SyncResult result = await new FeedSync(
            new DaemonOptions(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536)), _bobWriter, _purged, NullLogger<FeedSync>.Instance)
            .SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy with { AutoBytes = long.MaxValue }, ct);
        Assert.Empty(result.Problems);
        Assert.Empty((await LoadCopyAsync(ct)).Problems);
        Assert.Equal(hashes.Size, new FileInfo(Path.Combine(CopyDirectory(), media)).Length);
    }

    [Fact]
    public async Task AnUnknownOwnersDeviceListIsBootstrappedFromTheirMainFeed()
    {
        // A device paired after the friendship began knows the friend only from the self feed (SPEC §3.5): their
        // identity-signed devices.json is found in their main feed, then everything is verified against it.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await PostAsync("Hello", ct);
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);

        SyncResult blind = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, null, [head], _policy, ct);
        Assert.Contains("no device list for the owner", blind.Problems);

        // Only main carries a device list: another feed of an unknown owner isn't bootstrapped.
        Assert.Contains("no device list for the owner", (await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Self, null, [head], _policy, ct, bootstrapFrom: [_aliceNet.LocalEndpoint])).Problems);

        // A mutual friend's copy is never used to find the list (it could be an old one from before a revocation).
        Assert.Contains("no device list for the owner", (await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, null, [head], _policy, ct, [_aliceNet.LocalEndpoint])).Problems);

        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, null, [head], _policy, ct, bootstrapFrom: [_aliceNet.LocalEndpoint]);
        Assert.Empty(result.Problems);
        FolderLayout bobLayout = new(BobFolder, _bob);
        Assert.True(FeedLoader.TryLoadDevices(bobLayout, _alice.Identity, out DeviceList? held, out _));
        Assert.Equal(_aliceDevices.StoredBytes.ToArray(), held.StoredBytes.ToArray());
        LoadedFeed loaded = await FeedLoader.LoadAsync(bobLayout, _alice.Identity, FeedName.Main, held, null, ct);
        Assert.Empty(loaded.Problems);
        Assert.Single(loaded.Records.Posts);

    }

    [Fact]
    public async Task AnOwnFeedNeverTakesThisDevicesOwnChain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        (SigningKey signer, List<Batch> batches) = Assert.Single(FeedChains.ReadHeld(new FolderLayout(AliceFolder, _alice.Identity).FeedDirectory(_alice.Identity, FeedName.Main)));
        ReceivedChain chain = new(batches, head);

        // Stored into Bob's folder as if Bob were another device of Alice's: allowed for others' chains only.
        await Assert.ThrowsAsync<ArgumentException>(() => _bobWriter.StoreReceivedAsync(_alice.Identity, _alice.Identity, FeedName.Main, [], [], [chain], [], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _bobWriter.StoreReceivedAsync(_alice.Identity, _alice.Identity, FeedName.Main, [], [], [chain], [], ct, signer));
        Assert.False(Directory.Exists(Path.Combine(BobFolder, "feeds", "main", ".manifest")));

        List<PublishedBatch> heard = [];
        _bobWriter.Subscribe((published, _) =>
        {
            heard.Add(published);
            return Task.CompletedTask;
        });
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        await _bobWriter.StoreReceivedAsync(_alice.Identity, _alice.Identity, FeedName.Main, [], [], [chain], [], ct, new SigningKey(other.PublicKey));
        Assert.True(Assert.Single(heard).FromOtherDevice);
    }

    private async Task<Ulid> PostAsync(string body, CancellationToken ct)
    {
        Ulid id = Ulid.New(DateTimeOffset.UtcNow);
        byte[] record = RecordWriter.Post(new RecordHeader(id, _alice.Identity, DateTimeOffset.UtcNow), "main", [], body, _aliceSigner);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(RecordValidator.ExpectedPath(RecordKind.Post, id)!, "post", record)], ct);
        return id;
    }

    /// <summary>Puts every file and batch of one of Alice's feeds in her store, and returns her chain's head.</summary>
    private async Task<Head> ServeAndHeadAsync(FeedName feed, CancellationToken ct)
    {
        FolderLayout layout = new(AliceFolder, _alice.Identity);
        string directory = layout.FeedDirectory(_alice.Identity, feed);
        Key32 feedId = feed.FeedId(_alice.Identity);
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("head.json", StringComparison.Ordinal)))
        {
            if (new FileInfo(file).Length > Limits.RawBlobMaxBytes)
            {
                await _aliceNet.AddChunkedAsync(file, feedId, ct);
            }
            else
            {
                await _aliceNet.AddFileAsync(file, feedId, ct);
            }
        }

        string head = Path.Combine(layout.ManifestDirectory(_alice.Identity, feed, new SigningKey(_aliceSigner.PublicKey)), "head.json");
        Assert.True(Head.TryParse(await File.ReadAllBytesAsync(head, ct), out Head? parsed, out string? error), error);
        return parsed;
    }

    private async Task ServeBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        string path = Path.Combine(AliceFolder, ".local", "served-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes.ToArray(), ct);
        await _aliceNet.AddFileAsync(path, FeedName.Main.FeedId(_alice.Identity), ct);
    }

    private Batch ReadBatch(Head head)
    {
        string path = Path.Combine(new FolderLayout(BobFolder, _bob).ManifestDirectory(_alice.Identity, FeedName.Main, head.Signer), "batches", $"{head.Seq}.json");
        Assert.True(Batch.TryParse(File.ReadAllBytes(path), out Batch? batch, out string? error), error);
        return batch;
    }

    private Task<SyncResult> SyncAsync(IReadOnlyList<Head> heads, CancellationToken ct)
    {
        return _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, heads, _policy, ct);
    }

    private string CopyDirectory()
    {
        return new FolderLayout(BobFolder, _bob).FeedDirectory(_alice.Identity, FeedName.Main);
    }

    private async Task<LoadedFeed> LoadCopyAsync(CancellationToken ct)
    {
        FolderLayout layout = new(BobFolder, _bob);
        Assert.True(FeedLoader.TryLoadDevices(layout, _alice.Identity, out DeviceList? devices, out string? error), error);
        return await FeedLoader.LoadAsync(layout, _alice.Identity, FeedName.Main, devices, null, ct);
    }
}
