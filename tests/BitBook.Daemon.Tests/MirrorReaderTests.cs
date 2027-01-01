// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.Mirrors;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Sync;
using BitBook.Net;
using BitBook.Net.InMemory;

namespace BitBook.Daemon.Tests;

/// <summary>
/// What reading a friend's mirror costs (SPEC §12.4, TODO 5.35): a mirror made by hand on a storage device's bare transport,
/// and every blob the reader fetches counted. Reading again costs what's new, however long the history is.
/// </summary>
public sealed class MirrorReaderTests : IAsyncLifetime
{
    private const long Epoch = 3;
    private readonly string _root = TestHost.NewScratch();
    private readonly InMemoryNetwork _network = new();
    private readonly Ed25519KeyPair _identity = Ed25519KeyPair.Generate();
    private readonly Ed25519KeyPair _primary = Ed25519KeyPair.Generate();
    private readonly Key32 _epochKey = new(RandomNumberGenerator.GetBytes(32));
    private readonly Dictionary<HashValue, MirrorEntry> _entries = [];
    private readonly IdentityKey _alice;
    private readonly DeviceList _devices;
    private readonly EndpointKey _storage;
    private readonly InMemoryTransport _box;
    private readonly InMemoryTransport _bobNet;
    private readonly Counting _bob;
    private readonly MirrorReader _reader;
    private Batch? _tip;
    private Head? _mirrorHead;
    private long _indexSeq;
    private Batch? _feedTip;

    public MirrorReaderTests()
    {
        string bob = Path.Combine(_root, "bob");
        Directory.CreateDirectory(Path.Combine(_root, "box"));
        Directory.CreateDirectory(bob);
        _alice = new IdentityKey(_identity.PublicKey);
        DeviceEntry primary = Entry(_primary, DeviceRole.Full);
        using Ed25519KeyPair storageKey = Ed25519KeyPair.Generate();
        DeviceEntry storage = Entry(storageKey, DeviceRole.Storage);
        _storage = storage.Endpoint;
        _devices = DeviceList.Create(_identity, 1, primary.Endpoint, [], [primary, storage]);
        _box = _network.CreateTransport(Path.Combine(_root, "box"), Path.Combine(_root, "box-staging"), _storage);
        _bobNet = _network.CreateTransport(bob, Path.Combine(_root, "bob-staging"));
        _bob = new Counting(_bobNet);
        _reader = new MirrorReader(bob);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FeedName Mirror => Mirrors.MirrorOf(FeedName.Main, Epoch);

    private Key32 MainId => FeedName.Main.FeedId(_alice);

    public async ValueTask InitializeAsync()
    {
        await _box.StartAsync(NetworkOptions.LoopbackOnly, Ct);
        await _bobNet.StartAsync(NetworkOptions.LoopbackOnly, Ct);
        await _box.SetPeersAsync([new Peer(_bobNet.LocalEndpoint, PeerKind.Peer)], Ct);
        await _bobNet.SetPeersAsync([new Peer(_storage, PeerKind.Peer)], Ct);
        await _box.SetFeedAccessAsync(Mirror.FeedId(_alice), [_bobNet.LocalEndpoint], Ct);
        _box.SetRequestHandler((_, _) => Task.FromResult<byte[]?>(SyncService.FittingReply([new FeedHeads(Mirror, Mirror.FeedId(_alice), [_mirrorHead!])])));
    }

    public async ValueTask DisposeAsync()
    {
        await _box.DisposeAsync();
        await _bobNet.DisposeAsync();
        _identity.Dispose();
        _primary.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ReadingAgainCostsOnlyWhatsNew()
    {
        for (int i = 0; i < 40; i++)
        {
            await PostAsync();
        }

        Head first = await ReadHeadAsync();
        Assert.Equal(40, first.Seq);

        // The newest batch with its index, and the small files: not the 39 batches before.
        Assert.Equal(1 + 1 + _entries.Count, _bob.Fetched.Count);

        // Nothing new: only the question is asked.
        Assert.Equal(40, (await ReadHeadAsync()).Seq);
        Assert.Empty(_bob.Fetched);

        // One more post: its batch, the index, and the three files that came with it.
        await PostAsync();
        Assert.Equal(41, (await ReadHeadAsync()).Seq);
        Assert.Equal(1 + 1 + 3, _bob.Fetched.Count);
    }

    [Fact]
    public async Task TheFirstReadTriesNothingTheHeldFeedAlreadyNames()
    {
        for (int i = 0; i < 20; i++)
        {
            await PostAsync();
        }

        // After a restart nothing is remembered, but Bob's folder holds the feed: only its head has to be found.
        HashSet<HashValue> held = [.. _entries.Keys.Where(k => k != _lastHead)];
        Assert.Equal(20, (await ReadHeadAsync(() => held)).Seq);
        Assert.Equal(1 + 1 + 1, _bob.Fetched.Count);
    }

    [Fact]
    public async Task AnIndexOfAnySizeIsRead()
    {
        // About 200 bytes an entry: past 4 MiB, more than comes back as bytes. It happens after years of posts.
        for (int i = 0; i < 25_000; i++)
        {
            HashValue plain = new(new Key32(RandomNumberGenerator.GetBytes(32)));
            _entries[plain] = new MirrorEntry(plain, new HashValue(new Key32(RandomNumberGenerator.GetBytes(32))), 1_000_000);
        }

        await PostAsync();
        Assert.True(new FileInfo(Path.Combine(_root, "box", $"index-{_indexSeq}")).Length > TransportLimits.FetchBytesMax);

        Assert.Equal(1, (await ReadHeadAsync()).Seq);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "bob"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WhatWasFetchedIsForgottenOnceTheFeedWasRead()
    {
        await PostAsync();
        await PostAsync();
        MirrorSource source = (await OpenAsync(null))!;
        HashValue record = _entries.Keys.First(k => k != _lastHead);
        await using (INetworkTransport through = _reader.Through(source, _bob))
        {
            Assert.Equal(record, Hashing.Blake3(await through.FetchBytesAsync(record, source.Storage, Limits.MessageBytes, Ct)));
            Assert.All(_bob.Fetched, h => Assert.True(_bobNet.Holds(h)));
        }

        Assert.All(_bob.Fetched, h => Assert.False(_bobNet.Holds(h)));
    }

    [Fact]
    public async Task AFileIsFoundWithoutReadingAnyHeads()
    {
        for (int i = 0; i < 5; i++)
        {
            await PostAsync();
        }

        HashValue wanted = _entries.Keys.First();
        MirrorSource? source = await _reader.FindAsync(_bob, _alice, FeedName.Main, Epoch, _epochKey, _devices, [_storage], wanted, Ct);
        Assert.NotNull(source);
        Assert.Equal(2, _bob.Fetched.Count);
        Assert.Null(await _reader.FindAsync(_bob, _alice, FeedName.Main, Epoch, _epochKey, _devices, [_storage], new HashValue(new Key32(new byte[32])), Ct));
    }

    private HashValue _lastHead;

    /// <summary>Alice posts: a record, its batch and the new head, each encrypted into the mirror with a new index, in one batch of it.</summary>
    private async Task PostAsync()
    {
        byte[] record = RandomNumberGenerator.GetBytes(300);
        _feedTip = Batch.Create(MainId, _alice, _primary, (_feedTip?.Seq ?? 0) + 1, _feedTip?.Hash, DateTimeOffset.UnixEpoch, null, [new AddOp($"posts/{_feedTip?.Seq ?? 0}.md", Hashing.Blake3(record), record.Length, "post")]);
        Head head = Head.Create(_feedTip, null, null, DateTimeOffset.UnixEpoch, _primary);
        _entries.Remove(_lastHead);
        List<BatchOp> ops = [];
        foreach (byte[] plain in new[] { record, _feedTip.StoredBytes.ToArray(), head.StoredBytes })
        {
            HashValue name = Hashing.Blake3(plain);
            byte[] cipher = EncryptedBlob.Encrypt(plain, EncryptedBlob.BlobKey(_epochKey, name), Epoch);
            _entries[name] = new MirrorEntry(name, Hashing.Blake3(cipher), plain.Length);
            ops.Add(await ServeAsync(MirrorIndex.CipherPath(Hashing.Blake3(cipher)), cipher));
            _lastHead = name;
        }

        MirrorIndex index = MirrorIndex.Create(MainId, Epoch, ++_indexSeq, _entries.Values);
        ops.Add(await ServeAsync(index.Path, index.Encrypt(_epochKey)));
        _tip = Batch.Create(Mirror.FeedId(_alice), _alice, _primary, (_tip?.Seq ?? 0) + 1, _tip?.Hash, DateTimeOffset.UnixEpoch, null, ops);
        await ServeAsync($"batch/{_tip.Seq.ToString(CultureInfo.InvariantCulture)}", _tip.StoredBytes.ToArray());
        _mirrorHead = Head.Create(_tip, null, null, DateTimeOffset.UnixEpoch, _primary);
    }

    private async Task<AddOp> ServeAsync(string path, byte[] content)
    {
        string file = Path.Combine(_root, "box", path.Replace('/', '-'));
        await File.WriteAllBytesAsync(file, content, Ct);
        await _box.AddFileAsync(file, Mirror.FeedId(_alice), Ct);
        return new AddOp(path, Hashing.Blake3(content), content.Length, "cipher");
    }

    private async Task<Head> ReadHeadAsync(Func<IReadOnlySet<HashValue>>? known = null) => Assert.Single((await OpenAsync(known))!.Heads);

    private async Task<MirrorSource?> OpenAsync(Func<IReadOnlySet<HashValue>>? known)
    {
        _bob.Fetched.Clear();
        List<string> refusals = [];
        MirrorSource? source = await _reader.OpenAsync(_bob, _alice, FeedName.Main, Epoch, _epochKey, _devices, [_storage], known, Ct, refusals);
        Assert.True(source is not null, string.Join("; ", refusals));
        return source;
    }

    private DeviceEntry Entry(Ed25519KeyPair signing, DeviceRole role)
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.Generate();
        KemKey kem = new(new Key32(RandomNumberGenerator.GetBytes(32)));
        return new DeviceEntry(role.ToString(), new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, role, DateTimeOffset.UnixEpoch, DeviceClaim.Create(_alice, endpoint, signing, kem), null);
    }

    /// <summary>Bob's network, with every blob he fetches noted.</summary>
    private sealed class Counting(INetworkTransport inner) : DelegatingTransport(inner)
    {
        public ConcurrentBag<HashValue> Fetched { get; } = [];

        public override Task<byte[]> FetchBytesAsync(HashValue hash, IReadOnlyList<EndpointKey> providers, int limit, CancellationToken cancellationToken)
        {
            Fetched.Add(hash);
            return base.FetchBytesAsync(hash, providers, limit, cancellationToken);
        }

        public override Task<FetchResult> FetchAsync(FetchRequest request, IProgress<FetchProgress>? progress, CancellationToken cancellationToken)
        {
            Fetched.Add(request.Hash);
            return base.FetchAsync(request, progress, cancellationToken);
        }
    }
}
