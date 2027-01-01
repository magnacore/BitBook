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
using BitBook.Core.State;
using BitBook.Daemon.Devices;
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
    private readonly List<SyncAlarm> _alarms = [];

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
        DaemonOptions bobOptions = new(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536));
        SyncQuarantine quarantine = new(bobOptions, TimeProvider.System);
        quarantine.Raised += (_, alarm) => _alarms.Add(alarm);
        _sync = new FeedSync(bobOptions, _bobWriter, _purged, NullLogger<FeedSync>.Instance, quarantine: quarantine);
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
    public async Task ReadersStartFromTheAuthorsSnapshotWhenNewOrFurtherBehindThanTheAuthorKeeps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DaemonOptions aliceOptions = new(AliceFolder, _root, "bitbook-net", Path.Combine(_root, "a.id"), new KdfSettings(2, 65536));
        OwnDevices own = new(aliceOptions, _aliceWriter);
        own.Load(_alice.Identity);
        AuthorSnapshots snapshots = new(aliceOptions, _aliceWriter, own, TimeProvider.System, NullLogger<AuthorSnapshots>.Instance);
        Ulid one = await PostAsync("One", ct); // main: genesis 1, post 2
        string chain = new FolderLayout(AliceFolder, _alice.Identity).ManifestDirectory(_alice.Identity, FeedName.Main, new SigningKey(_aliceSigner.PublicKey));

        // A snapshot of each own feed, then a new reader: it starts from the snapshot, not from batch 1 (SPEC §8.4 step 2).
        Assert.Equal(new SnapshotRun(2, 0), await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct));
        Assert.Equal(new SnapshotRun(0, 0), await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct)); // nothing new
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Empty(result.Problems);
        Assert.Equal(1, result.NewBatches);
        LoadedFeed copy = await LoadCopyAsync(ct);
        Assert.Empty(copy.Problems);
        Assert.Equal([one], copy.Records.Posts.Select(p => p.Record.Id));
        HashValue first = Hashing.Blake3(await File.ReadAllBytesAsync(Path.Combine(chain, "batches", "1.json"), ct));
        Assert.True(_aliceNet.Holds(first));

        // Two more snapshots: the author keeps one interval of history, so batches 1–4 go from her folder and her store.
        Ulid two = await PostAsync("Two", ct); // 4
        Assert.Equal(new SnapshotRun(1, 2), await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct)); // 5, prunes 1–2
        Ulid three = await PostAsync("Three", ct); // 6
        Assert.Equal(new SnapshotRun(1, 2), await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct)); // 7, prunes 3–4
        Assert.False(_aliceNet.Holds(first));
        Assert.Equal(["5.json", "6.json", "7.json"], Directory.EnumerateFiles(Path.Combine(chain, "batches")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["5.json", "7.json"], Directory.EnumerateFiles(Path.Combine(chain, "snapshots")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        LoadedFeed authors = await FeedLoader.LoadAsync(new FolderLayout(AliceFolder, _alice.Identity), _alice.Identity, FeedName.Main, own.Current, null, ct);
        Assert.Empty(authors.Problems);
        Assert.Equal(3, authors.Records.Posts.Count);

        // The reader holds 3; 4 is gone, so it continues from snapshot 5.
        result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Empty(result.Problems);
        Assert.Equal(3, result.NewBatches);
        copy = await LoadCopyAsync(ct);
        Assert.Empty(copy.Problems);
        Assert.Equal([one, two, three], copy.Records.Posts.Select(p => p.Record.Id).Order());
        string held = Path.Combine(CopyDirectory(), ".manifest", new SigningKey(_aliceSigner.PublicKey).ToString());
        Assert.Equal(["3.json", "5.json", "6.json", "7.json"], Directory.EnumerateFiles(Path.Combine(held, "batches")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["3.json", "5.json", "7.json"], Directory.EnumerateFiles(Path.Combine(held, "snapshots")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PrunedHistoryStillCountsAsThisDevicesOwnAndStillGivesTheDeviceList()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DaemonOptions aliceOptions = new(AliceFolder, _root, "bitbook-net", Path.Combine(_root, "a.id"), new KdfSettings(2, 65536));
        OwnDevices own = new(aliceOptions, _aliceWriter);
        own.Load(_alice.Identity);
        AuthorSnapshots snapshots = new(aliceOptions, _aliceWriter, own, TimeProvider.System, NullLogger<AuthorSnapshots>.Instance);
        Ulid id = await PostAsync("Mine", ct); // 2
        await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct); // 3
        await PostAsync("Later", ct); // 4
        await ServeAndHeadAsync(FeedName.Main, ct); // served, then pruned and dropped
        await snapshots.RunAsync(_alice.Identity, _aliceSigner, TimeSpan.Zero, _aliceNet, ct); // 5, prunes 1–2 (devices.json and the post's add)
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);

        // Bootstrapping an unknown owner's list walks back to the snapshot, which lists it (batch 1 is gone).
        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, null, [head], _policy, ct, bootstrapFrom: [_aliceNet.LocalEndpoint]);
        Assert.Empty(result.Problems);
        Assert.Equal(2, (await LoadCopyAsync(ct)).Records.Posts.Count);

        // Alice removes her post by hand. Her own sync must not take it back from Bob's copy: her snapshot says she added it.
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        await _bobNet.AddFileAsync(Path.Combine(CopyDirectory(), path), FeedName.Main.FeedId(_alice.Identity), ct);
        await _bobNet.SetFeedAccessAsync(FeedName.Main.FeedId(_alice.Identity), [_aliceNet.LocalEndpoint], ct);
        string mine = new FolderLayout(AliceFolder, _alice.Identity).FileInFeed(_alice.Identity, FeedName.Main, path);
        File.Delete(mine);
        FeedSync aliceSync = new(aliceOptions, _aliceWriter, new PurgeList(AliceFolder), NullLogger<FeedSync>.Instance);
        await aliceSync.SyncAsync(_aliceNet, _alice.Identity, _alice.Identity, FeedName.Main, _aliceDevices, [], _policy, ct, [_bobNet.LocalEndpoint]);
        Assert.False(File.Exists(mine));
    }

    [Fact]
    public async Task ASnapshotIsNeverWrittenOverABatchPublishedMeanwhileAndPruningNeedsOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(AliceFolder, _alice.Identity);
        SigningKey signing = new(_aliceSigner.PublicKey);
        SnapshotManifest manifest = FeedChains.MergeOwn(layout, FeedName.Main).ToSnapshot([]);
        Assert.Null(await _aliceWriter.PublishSnapshotAsync(_alice.Identity, FeedName.Main, _aliceSigner, manifest, _aliceDevices, expectedTip: 7, ct));
        Assert.False(Directory.Exists(Path.Combine(layout.ManifestDirectory(_alice.Identity, FeedName.Main, signing), "snapshots")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _aliceWriter.PruneOwnChainAsync(_alice.Identity, FeedName.Main, signing, 1, ct));
        Assert.True(File.Exists(Path.Combine(layout.ManifestDirectory(_alice.Identity, FeedName.Main, signing), "batches", "1.json")));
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
        Head forked = Head.Create(next, null, held.Audience, Now.AddMinutes(2), _aliceSigner);
        SyncResult result = await SyncAsync([forked], ct);
        Assert.Contains(result.Problems, p => p.Contains("forks", StringComparison.Ordinal));
        Assert.Equal(0, result.NewBatches);
        Assert.Empty((await LoadCopyAsync(ct)).Problems);

        // Set aside with both histories, and the user warned once, however often it's seen again.
        await SyncAsync([forked], ct);
        SyncAlarm alarm = Assert.Single(_alarms);
        Assert.Equal((SyncAlarmKind.Fork, new SigningKey(_aliceSigner.PublicKey)), (alarm.Kind, alarm.Device));
        string evidence = Path.Combine(BobFolder, alarm.Evidence);
        Assert.Equal(tip.StoredBytes.ToArray(), await File.ReadAllBytesAsync(Path.Combine(evidence, $"held-batch-{tip.Seq}.json"), ct));
        Assert.Equal(next.StoredBytes.ToArray(), await File.ReadAllBytesAsync(Path.Combine(evidence, $"other-batch-{next.Seq}.json"), ct));
        Assert.True(File.Exists(Path.Combine(evidence, "alarm.json")));

        // A signed head of another batch at a seq held is the same finding from the other side.
        Head behind = Head.Create(other, null, held.Audience, Now.AddMinutes(1), _aliceSigner);
        await SyncAsync([behind], ct);
        Assert.Equal(2, _alarms.Count);
        Assert.Equal(SyncAlarmKind.Fork, _alarms[1].Kind);
    }

    [Fact]
    public async Task TwoVersionsOfAStateDocumentAtOneSeqAreAForkAndTheHeldOneStays()
    {
        // SPEC §7.1: same seq, same signer, different payloads; the version held before stays in effect.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        AudienceDocument held = HeldAudience();
        foreach (bool mesh in new[] { true, false })
        {
            AudienceDocument version = AudienceDocument.Create("main", _alice.Identity, held.State.Seq + 1, Now, [_bob], mesh, held.Epoch, held.TopicKey, _aliceSigner);
            await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite("audience.json", "state", version.State.StoredBytes)], ct);
            await ServeAndHeadAsync(FeedName.Main, ct);
        }

        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.Contains("a fork", StringComparison.Ordinal));
        Assert.Equal(held.State.Seq, HeldAudience().State.Seq);
        SyncAlarm alarm = Assert.Single(_alarms);
        Assert.Equal((SyncAlarmKind.StateFork, new SigningKey(_aliceSigner.PublicKey)), (alarm.Kind, alarm.Device));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(BobFolder, alarm.Evidence)).Length); // two versions and alarm.json
    }

    [Fact]
    public async Task TwoFilesAtOneContentPathAreNeitherKeptAndTheHeldOneGoesToQuarantine()
    {
        // SPEC §8.3: Alice's laptop and phone add the same post path with different content. Bob held the laptop's.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceEntry phone, Ed25519KeyPair phoneSigner) = NewDevice("Phone", DeviceRole.Full);
        using Ed25519KeyPair phoneKey = phoneSigner;
        DeviceList withPhone = await PublishDevicesAsync(2, [.. _aliceDevices.Devices, phone], ct);
        Ulid id = Ulid.New(Now);
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner,
            [new FileWrite(path, "post", RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [], "From the laptop", _aliceSigner))], ct);
        await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, withPhone, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, ct);
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), path)));

        string phoneFolder = Path.Combine(_root, "alice-phone");
        using FeedWriter phoneWriter = new(phoneFolder, TimeProvider.System);
        await phoneWriter.PublishAsync(_alice.Identity, FeedName.Main, phoneKey,
            [new FileWrite(path, "post", RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [], "From the phone", phoneKey))], ct);
        Head phoneHead = await ServeFolderAsync(phoneFolder, phoneKey, ct);

        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, withPhone, [await ServeAndHeadAsync(FeedName.Main, ct), phoneHead], _policy, ct);
        Assert.Contains(result.Problems, p => p.StartsWith(path, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));
        SyncAlarm alarm = Assert.Single(_alarms);
        Assert.Equal(SyncAlarmKind.Conflict, alarm.Kind);
        Assert.Contains("From the laptop", await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(BobFolder, alarm.Evidence), "posts_*").Single(), ct), StringComparison.Ordinal);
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
    public async Task ADownloadWithoutProgressIsStoppedAndTheNextRoundFetchesIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string media, string post) = await PostPhotoAsync(new byte[4096], ct);
        DaemonOptions bobOptions = new(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536));
        FeedSync sync = new(bobOptions, _bobWriter, _purged, NullLogger<FeedSync>.Instance) { StallTimeout = TimeSpan.FromMilliseconds(300) };
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);

        _network.StallFetches = true;
        SyncResult stalled = await sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], _policy, ct);
        Assert.Contains(stalled.Problems, p => p.StartsWith(media, StringComparison.Ordinal) && p.Contains("no progress", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), media)));
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), post)), "the post came first");

        // A provider that trickles a byte at a time is stopped just the same (THREAT_MODEL A7).
        _network.StallFetches = false;
        _network.TrickleFetches = true;
        SyncResult trickled = await sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], _policy, ct);
        Assert.Contains(trickled.Problems, p => p.StartsWith(media, StringComparison.Ordinal) && p.Contains("no progress", StringComparison.Ordinal));

        _network.TrickleFetches = false;
        SyncResult result = await sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], _policy, ct);
        Assert.Empty(result.Problems);
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), media)));
    }

    [Fact]
    public async Task ManyFilesArriveInPortionsEachStoredBeforeTheNext()
    {
        // A friend's feed may bring any number of files: only so many are held in memory at once (THREAT_MODEL A7).
        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 5; i++)
        {
            await PostAsync($"Post {i}", ct);
        }

        using FeedSync sync = BobSync(portionBytes: 1);
        List<SyncResult> portions = await SmallAsync(sync, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, long.MaxValue, ct);
        Assert.True(portions.Count >= 5, $"{portions.Count} portions");
        Assert.All(portions.SelectMany(p => p.Stored), f => Assert.True(File.Exists(f.Path)));
        Assert.Empty(portions.SelectMany(p => p.Problems));
        LoadedFeed loaded = await LoadCopyAsync(ct);
        Assert.Empty(loaded.Problems);
        Assert.Equal(5, loaded.Records.Posts.Count);
    }

    [Fact]
    public async Task AFeedTakesNoMoreThanItsRoom()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        Assert.Empty((await SyncAsync([head], ct)).Problems);
        for (int i = 0; i < 20; i++)
        {
            await PostAsync(new string('x', 10_000), ct);
        }

        // All of it is a few hundred KB; the friend has 60 KB left (SPEC §16).
        head = await ServeAndHeadAsync(FeedName.Main, ct);
        List<SyncResult> portions = await SmallAsync(_sync, [head], _policy, 60_000, ct);
        Assert.Contains(portions, p => p.Full);
        Assert.InRange(portions.Sum(p => p.Bytes), 1, 60_000);
        Assert.InRange((await LoadCopyAsync(ct)).Records.Posts.Count, 1, 5);
    }

    [Fact]
    public async Task AChainTooLongForMemoryIsLeftAlone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 10; i++)
        {
            await PostAsync($"Post {i}", ct);
        }

        using FeedSync sync = BobSync(chainBytes: 1000);
        SyncResult result = Assert.Single(await SmallAsync(sync, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, long.MaxValue, ct));
        Assert.Contains(result.Problems, p => p.Contains("more than can be taken at once", StringComparison.Ordinal));
        Assert.Equal(0, result.NewBatches);
        Assert.InRange(result.Bytes, 1, 1000 + Limits.BatchBytes);
    }

    [Fact]
    public async Task FriendsDontFillTheLastOfTheDisk()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await PostAsync("Hello", ct);
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        MediaPolicy full = _policy with { FreeBytes = () => MediaPolicy.LastBytes };
        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], full, ct);
        Assert.Equal(0, result.Files);

        // Text still comes when there's no room for media any more.
        MediaPolicy little = _policy with { FreeBytes = () => MediaPolicy.LastBytes + (1024 * 1024) };
        result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], little, ct);
        Assert.Empty(result.Problems);
        Assert.Single((await LoadCopyAsync(ct)).Records.Posts);
    }

    [Fact]
    public async Task WhatIsntMediaHasItsOwnLimits()
    {
        // A friend names their files as they like. A "record" of many megabytes isn't one, and a kind this version doesn't
        // know downloads by itself only as media would (SPEC §17.1: it's kept, if the user wants it).
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<StagedFile> staged = [];
        string record = RecordValidator.ExpectedPath(RecordKind.Post, Ulid.New(Now))!;
        foreach ((string path, string kind, int size) in new[] { (record, "post", Limits.RecordFileBytes + 1), ("x/poll/large.bin", "poll", 2_000_000), ("x/poll/small.bin", "poll", 2_000) })
        {
            string temporary = _aliceWriter.NewTemporaryPath();
            await File.WriteAllBytesAsync(temporary, new byte[size], ct);
            staged.Add(new StagedFile(path, kind, temporary, await BlobHasher.HashFileAsync(temporary, ct)));
        }

        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [], ct, staged);
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [head], _policy with { AutoBytes = 1_000_000 }, ct);
        Assert.True(result.Problems.Any(p => p.StartsWith(record, StringComparison.Ordinal) && p.Contains("256 KiB", StringComparison.Ordinal)), string.Join("; ", result.Problems));
        Assert.Equal((false, false, true), (Held(record), Held("x/poll/large.bin"), Held("x/poll/small.bin")));

        await SyncAsync([head], ct);
        Assert.True(Held("x/poll/large.bin"));
        bool Held(string path) => File.Exists(Path.Combine(CopyDirectory(), path));
    }

    [Fact]
    public async Task AFileOnceCheckedIsReadAgainOnlyWhenItChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string media, _) = await PostPhotoAsync(new byte[100_000], ct);
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        await SyncAsync([head], ct);
        string held = Path.Combine(CopyDirectory(), media);
        await SyncAsync([head], ct);

        // Locked against reading, so a sync that read it would say so.
        await using (FileStream locked = new(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty((await SyncAsync([head], ct)).Problems);
        }

        await File.WriteAllBytesAsync(held, new byte[100_001], ct);
        Assert.Equal(0, (await SyncAsync([head], ct)).Files); // a hand change: the watcher's to settle, never overwritten
        File.Delete(held);
        Assert.Equal(1, (await SyncAsync([head], ct)).Files);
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
        (SigningKey signer, List<HeldBatch> batches) = Assert.Single(FeedChains.ReadHeld(new FolderLayout(AliceFolder, _alice.Identity).FeedDirectory(_alice.Identity, FeedName.Main)));
        ReceivedChain chain = new([.. batches.Select(b => b.Batch)], head);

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

    [Fact]
    public async Task SharedStateCountsOnlyFromThePrimaryAndADeviceListOnlyAsAValidSuccessor()
    {
        // SPEC §3.2.1: audience.json signed by a device that isn't the primary is no version at all; SPEC §3.2: a list
        // that drops an entry never replaces the held one.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceEntry pi, Ed25519KeyPair piSigner) = NewDevice("Pi", DeviceRole.Node);
        using Ed25519KeyPair piKey = piSigner;
        DeviceList withPi = await PublishDevicesAsync(2, [.. _aliceDevices.Devices, pi], ct);
        Assert.Empty((await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct)).Problems);
        Assert.Equal(2, HeldDevices().Seq);

        AudienceDocument held = HeldAudience();
        AudienceDocument byPi = AudienceDocument.Create("main", _alice.Identity, held.State.Seq + 1, Now, [_bob], mesh: true, held.Epoch, held.TopicKey, piKey);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite("audience.json", "state", byPi.State.StoredBytes)], ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal(held.State.Seq, HeldAudience().State.Seq);

        AudienceDocument byPrimary = AudienceDocument.Create("main", _alice.Identity, held.State.Seq + 2, Now, [_bob], mesh: true, held.Epoch, held.TopicKey, _aliceSigner);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite("audience.json", "state", byPrimary.State.StoredBytes)], ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal([_bob], HeldAudience().Members);

        await PublishDevicesAsync(3, _aliceDevices.Devices, ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal(withPi.StoredBytes.ToArray(), HeldDevices().StoredBytes.ToArray());
    }

    [Fact]
    public async Task ANewerStateFileNotYetInABatchIsNeverRolledBack()
    {
        // A device writes a state document's file just before the batch that carries it; a sync in between must not put
        // the older version the batches carry back (the newer one takes part in the resolution as held).
        CancellationToken ct = TestContext.Current.CancellationToken;
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        await SyncAsync([head], ct);
        AudienceDocument held = HeldAudience();
        AudienceDocument newer = AudienceDocument.Create("main", _alice.Identity, held.State.Seq + 1, Now, [_bob], mesh: false, held.Epoch, held.TopicKey, _aliceSigner);
        await File.WriteAllBytesAsync(Path.Combine(CopyDirectory(), "audience.json"), newer.State.StoredBytes.ToArray(), ct);

        await SyncAsync([head], ct);
        Assert.Equal(newer.State.Seq, HeldAudience().State.Seq);
    }

    [Fact]
    public async Task EachNewerDeviceListMustFollowTheOneBeforeIt()
    {
        // SPEC §3.2: version 3 tightens the phone's revocation, version 4 loosens it again (still tighter than 2). Bob,
        // holding 2, gets both at once: 4 is checked against 3, not 2, so he stays at 3.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceEntry phone, Ed25519KeyPair phoneSigner) = NewDevice("Phone", DeviceRole.Full);
        phoneSigner.Dispose();
        Key32 main = FeedName.Main.FeedId(_alice.Identity);
        DeviceEntry Revoked(long last) => phone with { Revoked = new DeviceRevocation(Now, new Dictionary<Key32, long> { [main] = last }) };
        await PublishDevicesAsync(2, [.. _aliceDevices.Devices, Revoked(5)], ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Equal(2, HeldDevices().Seq);

        DeviceList three = await PublishDevicesAsync(3, [.. _aliceDevices.Devices, Revoked(3)], ct);
        await ServeAndHeadAsync(FeedName.Main, ct);
        await PublishDevicesAsync(4, [.. _aliceDevices.Devices, Revoked(4)], ct);
        await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, HeldDevices(), [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, ct);
        Assert.Equal(three.StoredBytes.ToArray(), HeldDevices().StoredBytes.ToArray());
    }

    [Fact]
    public async Task ADeviceListNamingAnotherPersonsDeviceIsRefusedAndKept()
    {
        // SPEC §3.2 key uniqueness: Carol's list, held here, has a device whose keys Alice's new list claims too.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        using Ed25519KeyPair carolIdentity = Ed25519KeyPair.Generate();
        IdentityKey carol = new(carolIdentity.PublicKey);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.Generate();
        using Ed25519KeyPair signing = Ed25519KeyPair.Generate();
        KemKey kem = new(X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        DeviceEntry Entry(IdentityKey owner) => new("Shared box", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, DeviceRole.Full, Now,
            DeviceClaim.Create(owner, endpoint, signing, kem), null);
        DeviceList carols = DeviceList.Create(carolIdentity, 1, new EndpointKey(endpoint.PublicKey), [], [Entry(carol)]);
        string carolMain = new FolderLayout(BobFolder, _bob).FileInFeed(carol, FeedName.Main, "devices.json");
        Directory.CreateDirectory(Path.GetDirectoryName(carolMain)!);
        await File.WriteAllBytesAsync(carolMain, carols.StoredBytes.ToArray(), ct);

        await PublishDevicesAsync(2, [.. _aliceDevices.Devices, Entry(_alice.Identity)], ct);
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.Contains("also in", StringComparison.Ordinal));
        Assert.Equal(1, HeldDevices().Seq);
        Assert.Equal(SyncAlarmKind.KeyClash, Assert.Single(_alarms).Kind);
    }

    [Fact]
    public async Task ARevokedDevicesRecordCountsOnlyFromItsOwnChain()
    {
        // SPEC §3.2: the phone is revoked with no valid batch; a post it signed, carried in the laptop's chain, is refused.
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceEntry phone, Ed25519KeyPair phoneSigner) = NewDevice("Phone", DeviceRole.Full);
        using Ed25519KeyPair phoneKey = phoneSigner;
        DeviceList revoked = await PublishDevicesAsync(2, [.. _aliceDevices.Devices, phone with { Revoked = new DeviceRevocation(Now, new Dictionary<Key32, long>()) }], ct);
        await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);

        Ulid id = Ulid.New(Now);
        string path = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner,
            [new FileWrite(path, "post", RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [], "Stolen", phoneKey))], ct);
        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, revoked, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy, ct);
        Assert.Contains(result.Problems, p => p.StartsWith(path, StringComparison.Ordinal) && p.Contains("revoked", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));
    }

    [Fact]
    public async Task AThumbnailMustBeASmallWebP()
    {
        // SPEC §6.8: a thumbnail is WebP of at most 256 KiB. One too big is refused before it's fetched, one that isn't WebP
        // after; the post and its other files still arrive.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid id = Ulid.New(Now);
        string big = FeedPaths.MediaPath(id, "thumb-big.webp");
        string fake = FeedPaths.MediaPath(id, "thumb-fake.webp");
        byte[] bigBytes = new byte[Limits.ThumbBytes + 1];
        "RIFF\0\0\0\0WEBP"u8.CopyTo(bigBytes);
        List<StagedFile> staged = [];
        foreach ((string path, byte[] bytes) in new[] { (big, bigBytes), (fake, "not a picture"u8.ToArray()) })
        {
            string temporary = _aliceWriter.NewTemporaryPath();
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            staged.Add(new StagedFile(path, "thumb", temporary, await BlobHasher.HashFileAsync(temporary, ct)));
        }

        string postPath = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner,
            [new FileWrite(postPath, "post", RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [], "With odd thumbnails", _aliceSigner))], ct, staged);

        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.StartsWith(big, StringComparison.Ordinal));
        Assert.Contains(result.Problems, p => p.StartsWith(fake, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), big)));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), fake)));
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), postPath)));
    }

    [Fact]
    public async Task ACopiedRecordMustBelongToThisFeed()
    {
        // SPEC §6.7: a copied comment needs its post in this feed; a copied delete needs a copied comment of its author here.
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Ed25519KeyPair carolIdentity = Ed25519KeyPair.Generate();
        IdentityKey carol = new(carolIdentity.PublicKey);
        (DeviceEntry carolDevice, Ed25519KeyPair carolSigner) = NewDevice("Carol's laptop", DeviceRole.Full, carol);
        using Ed25519KeyPair carolKey = carolSigner;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner,
            [new FileWrite($"authors/{carol}.json", "state", DeviceList.Create(carolIdentity, 1, carolDevice.Endpoint, [], [carolDevice]).StoredBytes)], ct);
        Origin origin = new(carolDevice.Signing, 1, FeedName.ChatTo(_alice.Identity).FeedId(carol));

        Ulid nowhere = Ulid.New(Now);
        Ulid commentId = Ulid.New(Now.AddSeconds(1));
        Ulid deleteId = Ulid.New(Now.AddSeconds(2));
        string commentPath = RecordValidator.ExpectedPath(RecordKind.Comment, commentId)!;
        string deletePath = RecordValidator.ExpectedPath(RecordKind.Delete, deleteId)!;
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner,
        [
            new FileWrite(commentPath, "comment", RecordWriter.Comment(new RecordHeader(commentId, carol, Now), new RecordTarget(_alice.Identity, nowhere), "On no post here", carolKey), origin),
            new FileWrite(deletePath, "delete", RecordWriter.Delete(new RecordHeader(deleteId, carol, Now), new RecordTarget(carol, nowhere), carolKey), origin),
        ], ct);

        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.StartsWith(commentPath, StringComparison.Ordinal) && p.Contains("post isn't in this feed", StringComparison.Ordinal));
        Assert.Contains(result.Problems, p => p.StartsWith(deletePath, StringComparison.Ordinal) && p.Contains("copied comment", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), commentPath)));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), deletePath)));
    }

    [Fact]
    public async Task AReassembledFileTheRecordDescribesDifferentlyIsNeverWritten()
    {
        // SPEC §6.8: the record's file_hash names the whole file; a batch whose hash sequence is another file is refused.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string video = Path.Combine(_root, "other.mp4");
        await using (FileStream stream = new(video, FileMode.CreateNew))
        {
            stream.SetLength(Limits.RawBlobMaxBytes + 1024);
        }

        Ulid id = Ulid.New(Now);
        string temporary = _aliceWriter.NewTemporaryPath();
        BlobHashes hashes = await BlobHasher.CopyAsync(video, temporary, ct);
        string media = FeedPaths.MediaPath(id, "other.mp4");
        Attachment claimed = new(media, null, "video/mp4", hashes.Size, Hashing.Blake3([1, 2, 3]), BlobKind.HashSeq, hashes.Hash, hashes.PartSize);
        byte[] record = RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [claimed], "Not that file", _aliceSigner);
        await _aliceWriter.PublishAsync(
            _alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(RecordValidator.ExpectedPath(RecordKind.Post, id)!, "post", record)], ct, [new StagedFile(media, "media", temporary, hashes)]);

        SyncResult result = await _sync.SyncAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, [await ServeAndHeadAsync(FeedName.Main, ct)], _policy with { AutoBytes = long.MaxValue }, ct);
        Assert.Contains(result.Problems, p => p.StartsWith(media, StringComparison.Ordinal) && p.Contains("file_hash", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), media)));
    }

    [Fact]
    public async Task ACopiedCommentIsCheckedAgainstItsAuthorsListBeforeItsWritten()
    {
        // SPEC §6.4, §8.4: Carol's comment, copied into Alice's main, needs Carol's device list; it arrives in the same
        // round as authors/, so the comment waits for it, and without it the comment is never written.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid post = await PostAsync("Hello", ct);
        using Ed25519KeyPair carolIdentity = Ed25519KeyPair.Generate();
        IdentityKey carol = new(carolIdentity.PublicKey);
        (DeviceEntry carolDevice, Ed25519KeyPair carolSigner) = NewDevice("Carol's laptop", DeviceRole.Full, carol);
        using Ed25519KeyPair carolKey = carolSigner;
        DeviceList carolDevices = DeviceList.Create(carolIdentity, 1, carolDevice.Endpoint, [], [carolDevice]);

        Ulid id = Ulid.New(Now);
        string path = RecordValidator.ExpectedPath(RecordKind.Comment, id)!;
        byte[] comment = RecordWriter.Comment(new RecordHeader(id, carol, Now), new RecordTarget(_alice.Identity, post), "Hi Alice", carolKey);
        Origin origin = new(carolDevice.Signing, 1, FeedName.ChatTo(_alice.Identity).FeedId(carol));
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(path, "comment", comment, origin)], ct);
        SyncResult result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Contains(result.Problems, p => p.StartsWith(path, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(CopyDirectory(), path)));

        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite($"authors/{carol}.json", "state", carolDevices.StoredBytes)], ct);
        result = await SyncAsync([await ServeAndHeadAsync(FeedName.Main, ct)], ct);
        Assert.Empty(result.Problems);
        Assert.True(File.Exists(Path.Combine(CopyDirectory(), path)));
    }

    [Fact]
    public async Task AHeadsAnswerTooBigForOneMessageKeepsMainAndAsManyFeedsAsFit()
    {
        // SPEC §16 (E15): 1024 feeds of three chains each don't fit in 1 MiB; the answer lists what fits, main first.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Head head = await ServeAndHeadAsync(FeedName.Main, ct);
        List<Core.Messages.FeedHeads> feeds = [.. Enumerable.Range(0, Limits.FeedsPerOwner - 1)
            .Select(i => FeedName.TryParse($"aud-{i:x4}", out FeedName? f) ? f : throw new InvalidOperationException())
            .Append(FeedName.Main)
            .Select(f => new Core.Messages.FeedHeads(f, f.FeedId(_alice.Identity), [head, head, head]))];

        byte[] reply = SyncService.FittingReply(feeds);
        Assert.InRange(reply.Length, Limits.MessageBytes / 2, Limits.MessageBytes);
        Assert.True(Core.Messages.Message.TryParse(reply, out Core.Formats.JsonObject? message, out _, out _));
        Assert.True(message.TryGet("feeds", out Core.Formats.JsonValue? listed));
        Core.Formats.JsonArray list = (Core.Formats.JsonArray)listed;
        Assert.InRange(list.Items.Count, 1, Limits.FeedsPerOwner - 1);
        Assert.Equal("main", ((Core.Formats.JsonObject)list.Items[0]).GetString("name"));
        Assert.Equal(Limits.FeedsPerOwner, Assert.IsType<Core.Formats.JsonArray>(Parse(SyncService.FittingReply([.. feeds.Select(f => f with { Heads = [] })]))).Items.Count);
    }

    private static Core.Formats.JsonValue Parse(byte[] reply)
    {
        Assert.True(Core.Messages.Message.TryParse(reply, out Core.Formats.JsonObject? message, out _, out _));
        Assert.True(message.TryGet("feeds", out Core.Formats.JsonValue? feeds));
        return feeds;
    }

    /// <summary>Puts every file and batch of another folder's main feed in Alice's store, and returns that chain's head.</summary>
    private async Task<Head> ServeFolderAsync(string folder, Ed25519KeyPair signer, CancellationToken ct)
    {
        FolderLayout layout = new(folder, _alice.Identity);
        foreach (string file in Directory.EnumerateFiles(layout.FeedDirectory(_alice.Identity, FeedName.Main), "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("head.json", StringComparison.Ordinal)))
        {
            await ServeBytesAsync(await File.ReadAllBytesAsync(file, ct), ct);
        }

        Assert.True(Head.TryParse(await File.ReadAllBytesAsync(Path.Combine(layout.ManifestDirectory(_alice.Identity, FeedName.Main, new SigningKey(signer.PublicKey)), "head.json"), ct), out Head? head, out string? error), error);
        return head;
    }

    private (DeviceEntry Entry, Ed25519KeyPair Signer) NewDevice(string name, DeviceRole role, IdentityKey? identity = null)
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.Generate();
        Ed25519KeyPair signing = Ed25519KeyPair.Generate();
        KemKey kem = new(X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        DeviceClaim claim = DeviceClaim.Create(identity ?? _alice.Identity, endpoint, signing, kem);
        return (new DeviceEntry(name, new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, role, Now, claim, null), signing);
    }

    private async Task<DeviceList> PublishDevicesAsync(long seq, IEnumerable<DeviceEntry> devices, CancellationToken ct)
    {
        DeviceList list = DeviceList.Create(_alice.IdentityKeyPair, seq, _aliceDevices.Primary, [], devices);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite("devices.json", "state", list.StoredBytes)], ct);
        return list;
    }

    private DeviceList HeldDevices()
    {
        Assert.True(FeedLoader.TryLoadDevices(new FolderLayout(BobFolder, _bob), _alice.Identity, out DeviceList? devices, out string? error), error);
        return devices;
    }

    private AudienceDocument HeldAudience()
    {
        Assert.True(AudienceDocument.TryParse(File.ReadAllBytes(Path.Combine(CopyDirectory(), "audience.json")), out AudienceDocument? audience, out string? error), error);
        return audience;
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

    /// <summary>Alice posts one photo. Returns its path, and the post's.</summary>
    private async Task<(string Media, string Post)> PostPhotoAsync(byte[] content, CancellationToken ct)
    {
        Ulid id = Ulid.New(Now);
        string temporary = _aliceWriter.NewTemporaryPath();
        await File.WriteAllBytesAsync(temporary, content, ct);
        BlobHashes hashes = await BlobHasher.HashFileAsync(temporary, ct);
        string media = FeedPaths.MediaPath(id, "photo.jpg");
        string post = RecordValidator.ExpectedPath(RecordKind.Post, id)!;
        Attachment attachment = new(media, null, "image/jpeg", hashes.Size, hashes.FileHash, BlobKind.Raw, hashes.Hash, null);
        byte[] record = RecordWriter.Post(new RecordHeader(id, _alice.Identity, Now), "main", [attachment], "Photo", _aliceSigner);
        await _aliceWriter.PublishAsync(_alice.Identity, FeedName.Main, _aliceSigner, [new FileWrite(post, "post", record)], ct, [new StagedFile(media, "media", temporary, hashes)]);
        return (media, post);
    }

    private FeedSync BobSync(long portionBytes = 16 * 1024 * 1024, long chainBytes = 128 * 1024 * 1024)
    {
        DaemonOptions options = new(BobFolder, _root, "bitbook-net", Path.Combine(_root, "b.id"), new KdfSettings(2, 65536));
        return new FeedSync(options, _bobWriter, _purged, NullLogger<FeedSync>.Instance) { PortionBytes = portionBytes, ChainBytes = chainBytes };
    }

    private async Task<List<SyncResult>> SmallAsync(FeedSync sync, IReadOnlyList<Head> heads, MediaPolicy policy, long room, CancellationToken ct)
    {
        List<SyncResult> portions = [];
        await foreach (SyncResult portion in sync.SmallAsync(_bobNet, _bob, _alice.Identity, FeedName.Main, _aliceDevices, heads, policy, room, null, null, ct))
        {
            portions.Add(portion);
        }

        return portions;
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
