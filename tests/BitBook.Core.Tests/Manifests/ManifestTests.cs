// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Core.Tests.Manifests;

/// <summary>Batches, heads, snapshot manifests, chains and role rights (SPEC §3.2, §8).</summary>
public sealed class ManifestTests
{
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");
    private static readonly JsonElement AliceKeys = TestVectors.Json("keys.json").GetProperty("users")[0];
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-09-25T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly HashValue SomeHash = Hashing.Blake3("x"u8);

    [Fact]
    public void EveryVectorChainParsesLinksAndMatchesItsHead()
    {
        foreach (JsonElement chain in Documents.GetProperty("chains").EnumerateArray())
        {
            Assert.True(FeedName.TryParse(chain.Str("feed"), out FeedName? feed));
            IdentityKey owner = IdentityKey.Parse(chain.Str("owner"));
            ChainState state = new(feed.FeedId(owner), owner, SigningKey.Parse(chain.Str("signer")));
            Assert.Equal(chain.Str("feed_id"), state.Feed.ToHex());

            foreach (JsonElement file in chain.GetProperty("batches").EnumerateArray())
            {
                Batch batch = LoadBatch(file.GetString()!);
                Assert.Equal(DocumentHash(file.GetString()!), batch.Hash.ToString());
                Assert.Null(batch.CheckFeed(owner, feed));
                Assert.Equal(ChainOutcome.Appended, state.Offer(batch).Outcome);
                Assert.Equal(ChainOutcome.Duplicate, state.Offer(batch).Outcome);
            }

            Head head = LoadHead(chain.Str("head"));
            Assert.Equal(HeadOutcome.Current, state.Check(head, out string? reason));
            Assert.Null(reason);
            Assert.Equal(state.Tip, head.Seq);
            Assert.Equal(state.LastSnapshot, head.LastSnapshot);
            Assert.True(state.IsContiguous);
        }
    }

    [Fact]
    public void VectorBatchesHeadsAndTheManifestReSignByteForByte()
    {
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        foreach (string name in new[] { "a-main-laptop-batch-1", "a-main-laptop-batch-2", "a-main-laptop-batch-3", "a-chat-b-laptop-batch-1", "a-self-laptop-batch-1" })
        {
            Batch original = LoadBatch($"files/{name}.json");
            Batch again = Batch.Create(original.Feed, original.Owner, laptop, original.Seq, original.Prev, original.Time, original.Snapshot, original.Ops);
            Assert.Equal(original.StoredBytes.ToArray(), again.StoredBytes.ToArray());
        }

        Batch latest = LoadBatch("files/a-main-laptop-batch-3.json");
        Head head = LoadHead("files/a-main-laptop-head.json");
        Assert.Equal(head.StoredBytes, Head.Create(latest, head.LastSnapshot, head.Audience, head.Time, laptop).StoredBytes);

        SnapshotManifest manifest = LoadManifest();
        Assert.Equal(latest.Snapshot, manifest.Reference);
        SnapshotManifest rebuilt = SnapshotManifest.Create(manifest.Files.Reverse(), manifest.Removed.Reverse());
        Assert.Equal(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"), rebuilt.StoredBytes);
        Assert.Contains(manifest.Files, f => f.Origin?.Feed is not null);
    }

    [Fact]
    public void AValidlySignedBatchWithTheWrongPrevIsAFork()
    {
        Batch wrong = LoadBatch("files/invalid/batch-2-wrong-prev.json");
        ChainState state = MainChain();
        Assert.Equal(ChainOutcome.Gap, state.Offer(wrong).Outcome);
        Assert.Equal(ChainOutcome.Appended, state.Offer(LoadBatch("files/a-main-laptop-batch-1.json")).Outcome);
        ChainResult result = state.Offer(wrong);
        Assert.Equal(ChainOutcome.Fork, result.Outcome);
        Assert.Contains("prev", result.Reason, StringComparison.Ordinal);

        // The real batch 2 still links, and afterwards the wrong one is a fork at a held seq.
        Assert.Equal(ChainOutcome.Appended, state.Offer(LoadBatch("files/a-main-laptop-batch-2.json")).Outcome);
        Assert.Equal(ChainOutcome.Fork, state.Offer(wrong).Outcome);
    }

    [Fact]
    public void ABatchFromAnotherFeedIsRejected()
    {
        Batch other = LoadBatch("files/invalid/batch-from-other-feed.json");
        IdentityKey alice = IdentityKey.Parse(AliceKeys.GetProperty("identity").Str("bech32m"));
        Assert.Contains("another feed", other.CheckFeed(alice, FeedName.Main), StringComparison.Ordinal);
        Assert.Equal(ChainOutcome.WrongChain, MainChain().Offer(other).Outcome);
        Assert.NotNull(BatchRules.Check(other, FeedName.Main, VectorDevices()));
    }

    [Fact]
    public void ChainsAcceptBatchesInAnyOrderAndMayStartAtASnapshot()
    {
        ChainState state = MainChain();
        Batch[] batches = [.. Enumerable.Range(1, 3).Select(i => LoadBatch($"files/a-main-laptop-batch-{i}.json"))];
        Assert.Equal(ChainOutcome.Gap, state.Offer(batches[1]).Outcome);
        Assert.Equal(ChainOutcome.Appended, state.Offer(batches[2]).Outcome); // a snapshot starts a pruned chain
        Assert.Equal(3, state.Base);
        Assert.Equal(ChainOutcome.Appended, state.Offer(batches[1]).Outcome); // linked from its successor
        Assert.Equal(ChainOutcome.Appended, state.Offer(batches[0]).Outcome);
        Assert.True(state.IsContiguous);
        Assert.Equal(1, state.Base);
        Assert.Same(batches[0], state.At(1));
    }

    [Fact]
    public void ASnapshotAboveTheHeldTipRestartsAPrunedChain()
    {
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        ChainState state = MainChain();
        Batch one = LoadBatch("files/a-main-laptop-batch-1.json");
        Assert.Equal(ChainOutcome.Appended, state.Offer(one).Outcome);

        // Only a snapshot may skip the batches the author pruned (SPEC §8.4 step 2); a normal batch waits for its predecessor.
        Assert.Equal(ChainOutcome.Gap, state.Offer(Batch.Create(one.Feed, one.Owner, laptop, 5, SomeHash, Time, null, [])).Outcome);
        Batch snapshotFive = Batch.Create(one.Feed, one.Owner, laptop, 5, SomeHash, Time, new SnapshotRef(SomeHash, 10, 0), []);
        Assert.Equal(ChainOutcome.Appended, state.Offer(snapshotFive).Outcome);
        Assert.Equal(5, state.Tip);
        Assert.Equal(5, state.LastSnapshot);
        Assert.False(state.IsContiguous);

        // Below the tip, a snapshot links like any batch.
        Batch snapshotThree = Batch.Create(one.Feed, one.Owner, laptop, 3, SomeHash, Time, new SnapshotRef(SomeHash, 10, 0), []);
        Assert.Equal(ChainOutcome.Gap, state.Offer(snapshotThree).Outcome);
    }

    [Fact]
    public void ADifferentBatchAtAHeldSeqOrABadLinkIsAFork()
    {
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        ChainState state = MainChain();
        Batch one = LoadBatch("files/a-main-laptop-batch-1.json");
        Assert.Equal(ChainOutcome.Appended, state.Offer(one).Outcome);

        Batch otherOne = Batch.Create(one.Feed, one.Owner, laptop, 1, null, one.Time.AddSeconds(1), null, one.Ops);
        Assert.Equal(ChainOutcome.Fork, state.Offer(otherOne).Outcome);

        // A successor held before its predecessor must link to it.
        ChainState later = MainChain();
        Batch two = LoadBatch("files/a-main-laptop-batch-2.json");
        Batch snapshotTwo = Batch.Create(one.Feed, one.Owner, laptop, 3, two.Hash, Time, new SnapshotRef(SomeHash, 10, 0), []);
        Assert.Equal(ChainOutcome.Appended, later.Offer(snapshotTwo).Outcome);
        Batch fakeTwo = Batch.Create(one.Feed, one.Owner, laptop, 2, one.Hash, Time, null, two.Ops);
        Assert.Equal(ChainOutcome.Fork, later.Offer(fakeTwo).Outcome);
        Assert.Equal(ChainOutcome.Appended, later.Offer(two).Outcome);
    }

    [Fact]
    public void HeadsAreCheckedAgainstTheHeldChain()
    {
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        ChainState state = MainChain();
        Batch one = LoadBatch("files/a-main-laptop-batch-1.json");
        Batch two = LoadBatch("files/a-main-laptop-batch-2.json");
        state.Offer(one);

        Assert.Equal(HeadOutcome.Behind, state.Check(Head.Create(two, null, null, Time, laptop), out _));
        Assert.Equal(HeadOutcome.Current, state.Check(Head.Create(one, null, null, Time, laptop), out _));
        Batch forked = Batch.Create(one.Feed, one.Owner, laptop, 1, null, Time, null, []);
        Assert.Equal(HeadOutcome.Fork, state.Check(Head.Create(forked, null, null, Time, laptop), out string? reason));
        Assert.Contains("different batch", reason, StringComparison.Ordinal);
        Assert.Equal(HeadOutcome.Invalid, state.Check(Head.Create(one, 1, null, Time, laptop), out _)); // batch 1 isn't a snapshot

        using Ed25519KeyPair pi = DeviceSigningKey(1);
        Assert.Equal(HeadOutcome.Invalid, state.Check(Head.Create(Batch.Create(one.Feed, one.Owner, pi, 1, null, Time, null, []), null, null, Time, pi), out _));
    }

    [Fact]
    public void BatchStructureIsStrict()
    {
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        Batch one = LoadBatch("files/a-main-laptop-batch-1.json");
        AddOp small = new("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/a.bin", SomeHash, 10, "media");

        Assert.Throws<ArgumentException>(() => Create(1, one.Hash, null, [small])); // seq 1 has no prev
        Assert.Throws<ArgumentException>(() => Create(2, null, null, [small]));
        Assert.Throws<ArgumentException>(() => Create(2, one.Hash, new SnapshotRef(SomeHash, 1, 0), [small])); // a snapshot has no ops
        Assert.Throws<ArgumentException>(() => Create(1, null, null, [small with { PartSize = Limits.PartSizeBytes }])); // hashseq only above 256 MiB
        Assert.Throws<ArgumentException>(() => Create(1, null, null, Enumerable.Repeat<BatchOp>(small, Limits.OpsPerBatch + 1)));
        long big = Limits.RawBlobMaxBytes + 1;
        Assert.Equal(Limits.PartSizeBytes, ((AddOp)Create(1, null, null, [small with { Size = big, PartSize = Limits.PartSizeBytes }]).Ops[0]).PartSize);
        Assert.Equal(7, ((RemoveOp)Create(1, null, null, [new RemoveOp("audience.json", 7)]).Ops[0]).Seq);

        // Tampering after signing, and a non-canonical copy, are both rejected.
        string text = Encoding.UTF8.GetString(one.StoredBytes.Span);
        Assert.False(Batch.TryParse(Encoding.UTF8.GetBytes(text.Replace("\"size\":64", "\"size\":65", StringComparison.Ordinal)), out _, out _));
        Assert.False(Batch.TryParse(Encoding.UTF8.GetBytes(" " + text), out _, out _));
        Assert.False(Head.TryParse(one.StoredBytes.Span, out _, out _)); // a batch isn't a head (other tag)

        Batch Create(long seq, HashValue? prev, SnapshotRef? snapshot, IEnumerable<BatchOp> ops)
        {
            return Batch.Create(one.Feed, one.Owner, laptop, seq, prev, Time, snapshot, ops);
        }
    }

    [Fact]
    public void ManifestsAreSortedUniqueAndDisjoint()
    {
        SnapshotManifest manifest = LoadManifest();
        AddOp first = manifest.Files[0];
        Assert.Throws<ArgumentException>(() => SnapshotManifest.Create([first, first], []));
        Assert.Throws<ArgumentException>(() => SnapshotManifest.Create([first], [new Removal(first.Path)]));
        Assert.Throws<ArgumentException>(() => SnapshotManifest.Create([first with { Origin = null }], []));

        string text = Encoding.UTF8.GetString(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"));
        Assert.False(SnapshotManifest.TryParse(Encoding.UTF8.GetBytes(text + "\n"), out _, out _));
        byte[] unsorted = Encoding.UTF8.GetBytes($"{{\"files\":[],\"removed\":[\"posts/b\",\"posts/a\"]}}");
        Assert.False(SnapshotManifest.TryParse(unsorted, out _, out string? error));
        Assert.Contains("sorted", error, StringComparison.Ordinal);
        Assert.True(SnapshotManifest.TryParse("{\"files\":[],\"removed\":[{\"path\":\"audience.json\",\"seq\":4},\"posts/a\"]}"u8, out SnapshotManifest? ok, out error), error);
        Assert.Equal(4, ok.Removed[0].Seq);
    }

    [Fact]
    public void FullDevicesWriteAnythingWithinTheirRevocationLimit()
    {
        DeviceList devices = VectorDevices();
        Batch three = LoadBatch("files/a-main-laptop-batch-3.json");
        Assert.Null(BatchRules.Check(LoadBatch("files/a-main-laptop-batch-1.json"), FeedName.Main, devices));
        Assert.Null(BatchRules.Check(three, FeedName.Main, devices, LoadManifest()));
        Assert.Contains("manifest", BatchRules.Check(three, FeedName.Main, devices), StringComparison.Ordinal);
        Assert.Contains("doesn't match", BatchRules.Check(three, FeedName.Main, devices, SnapshotManifest.Create([], [])), StringComparison.Ordinal);

        // The old phone was revoked with last_seq 3 in main, and nothing in other feeds (fail closed).
        using Ed25519KeyPair phone = DeviceSigningKey(2);
        Assert.Null(BatchRules.Check(Signed(phone, FeedName.Main, 3, Post()), FeedName.Main, devices));
        Assert.Contains("revoked", BatchRules.Check(Signed(phone, FeedName.Main, 4, Post()), FeedName.Main, devices), StringComparison.Ordinal);
        Assert.Contains("revoked", BatchRules.Check(Signed(phone, FeedName.Self, 1, Event()), FeedName.Self, devices), StringComparison.Ordinal);

        using Ed25519KeyPair stranger = Ed25519KeyPair.FromSeed(new byte[32]);
        Assert.Contains("isn't a device", BatchRules.Check(Signed(stranger, FeedName.Main, 1, Post()), FeedName.Main, devices), StringComparison.Ordinal);
    }

    [Fact]
    public void NodesWriteOnlyTheirOwnDocumentsAndSharedState()
    {
        DeviceList devices = VectorDevices();
        using Ed25519KeyPair pi = DeviceSigningKey(1);
        string piEndpoint = DeviceEndpoint(1);
        string laptopEndpoint = DeviceEndpoint(0);

        Assert.Null(Check(pi, FeedName.Main, State($"presence/{piEndpoint}.json")));
        Assert.Null(Check(pi, FeedName.Main, State("devices.json"), State("audience.json")));
        Assert.Null(Check(pi, FeedName.Self, State($"progress/{piEndpoint}.json"), State("state.json")));
        Assert.Null(Check(pi, FeedName.AudienceOf("close"), State("keys/2.json"), new RemoveOp("audience.json", 3)));
        Assert.Contains("own presence", Check(pi, FeedName.Main, Post()), StringComparison.Ordinal);
        Assert.Contains("own presence", Check(pi, FeedName.Main, State($"presence/{laptopEndpoint}.json")), StringComparison.Ordinal);
        Assert.Contains("own presence", Check(pi, FeedName.Main, new RemoveOp($"presence/{piEndpoint}.json", 1)), StringComparison.Ordinal);
        Assert.Contains("own presence", Check(pi, FeedName.Self, Event()), StringComparison.Ordinal);

        // Snapshots are held to the same rights (E4).
        Assert.Null(CheckSnapshot(pi, FeedName.Main, [WithOrigin(State($"presence/{piEndpoint}.json"))], []));
        Assert.Contains("snapshot file", CheckSnapshot(pi, FeedName.Main, [WithOrigin(Post())], []), StringComparison.Ordinal);
        Assert.Contains("no removals", CheckSnapshot(pi, FeedName.Main, [], [new Removal("posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md")]), StringComparison.Ordinal);

        string? Check(Ed25519KeyPair key, FeedName feed, params BatchOp[] ops)
        {
            return BatchRules.Check(Signed(key, feed, 1, ops), feed, devices);
        }

        string? CheckSnapshot(Ed25519KeyPair key, FeedName feed, AddOp[] files, Removal[] removed)
        {
            SnapshotManifest manifest = SnapshotManifest.Create(files, removed);
            Batch batch = Batch.Create(feed.FeedId(devices.Identity), devices.Identity, key, 1, null, Time, manifest.Reference, []);
            return BatchRules.Check(batch, feed, devices, manifest);
        }
    }

    [Fact]
    public void StorageNodesWriteOnlyTheirPresenceAndOnlyPrimariesWriteMirrors()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(AliceKeys.GetProperty("identity").Hex("seed_hex"));
        using Ed25519KeyPair storageEndpoint = Ed25519KeyPair.FromSeed(Enumerable.Repeat((byte)0x51, 32).ToArray());
        using Ed25519KeyPair storageSigning = Ed25519KeyPair.FromSeed(Enumerable.Repeat((byte)0x52, 32).ToArray());
        KemKey storageKem = new(X25519.PublicKeyFromSecret(Enumerable.Repeat((byte)0x53, 32).ToArray()));
        DeviceList vector = VectorDevices();
        EndpointKey vps = new(storageEndpoint.PublicKey);
        DeviceEntry storage = new("VPS", vps, new SigningKey(storageSigning.PublicKey), storageKem, DeviceRole.Storage, Time,
            DeviceClaim.Create(vector.Identity, storageEndpoint, storageSigning, storageKem), null);
        DeviceEntry pi = vector.Devices.Single(d => d.Role == DeviceRole.Node);
        DeviceList devices = DeviceList.Create(identity, vector.Seq + 1, pi.Endpoint, [vector.Primary], [.. vector.Devices, storage]);

        Assert.Null(BatchRules.Check(Signed(storageSigning, FeedName.Main, 1, State($"presence/{vps}.json")), FeedName.Main, devices));
        Assert.NotNull(BatchRules.Check(Signed(storageSigning, FeedName.Main, 1, State("devices.json")), FeedName.Main, devices));
        Assert.NotNull(BatchRules.Check(Signed(storageSigning, FeedName.Self, 1, State($"progress/{vps}.json")), FeedName.Self, devices));

        Assert.True(FeedName.TryParse("mirror-main-1", out FeedName? mirror));
        BatchOp cipher = new AddOp("c/" + SomeHash.ToString()["blake3:".Length..], SomeHash, 10, "cipher");
        using Ed25519KeyPair laptop = DeviceSigningKey(0);
        using Ed25519KeyPair piKey = DeviceSigningKey(1);
        Assert.Null(BatchRules.Check(Signed(piKey, mirror, 1, cipher), mirror, devices)); // the node is now the primary
        Assert.Null(BatchRules.Check(Signed(laptop, mirror, 1, cipher), mirror, devices)); // a former primary
        Assert.Contains("only the primary", BatchRules.Check(Signed(storageSigning, mirror, 1, cipher), mirror, devices), StringComparison.Ordinal);
        Assert.Contains("only the primary", BatchRules.Check(Signed(piKey, mirror, 1, cipher), mirror, vector), StringComparison.Ordinal); // not yet primary
    }

    private static ChainState MainChain()
    {
        JsonElement chain = Documents.GetProperty("chains")[0];
        IdentityKey owner = IdentityKey.Parse(chain.Str("owner"));
        return new ChainState(FeedName.Main.FeedId(owner), owner, SigningKey.Parse(chain.Str("signer")));
    }

    private static Batch Signed(Ed25519KeyPair key, FeedName feed, long seq, params BatchOp[] ops)
    {
        IdentityKey owner = IdentityKey.Parse(AliceKeys.GetProperty("identity").Str("bech32m"));
        return Batch.Create(feed.FeedId(owner), owner, key, seq, seq == 1 ? null : SomeHash, Time, null, ops);
    }

    private static AddOp Post()
    {
        return new AddOp("posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md", SomeHash, 10, "post");
    }

    private static AddOp Event()
    {
        return new AddOp("events/2026/09/01M3C0D070GDC03V0XYDPW9HEA.json", SomeHash, 10, "event");
    }

    private static AddOp State(string path)
    {
        return new AddOp(path, SomeHash, 10, "state");
    }

    private static AddOp WithOrigin(AddOp op)
    {
        return op with { Origin = new Origin(SigningKey.Parse(Documents.GetProperty("chains")[0].Str("signer")), 1) };
    }

    private static DeviceList VectorDevices()
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes("files/a-devices-2.json"), out DeviceList? list, out string? error), error);
        return list;
    }

    private static Ed25519KeyPair DeviceSigningKey(int device)
    {
        return Ed25519KeyPair.FromSeed(AliceKeys.GetProperty("devices")[device].GetProperty("signing").Hex("seed_hex"));
    }

    private static string DeviceEndpoint(int device)
    {
        return AliceKeys.GetProperty("devices")[device].GetProperty("endpoint").Str("bech32m");
    }

    private static Batch LoadBatch(string file)
    {
        Assert.True(Batch.TryParse(TestVectors.Bytes(file), out Batch? batch, out string? error), $"{file}: {error}");
        return batch;
    }

    private static Head LoadHead(string file)
    {
        Assert.True(Head.TryParse(TestVectors.Bytes(file), out Head? head, out string? error), $"{file}: {error}");
        return head;
    }

    private static SnapshotManifest LoadManifest()
    {
        Assert.True(SnapshotManifest.TryParse(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"), out SnapshotManifest? manifest, out string? error), error);
        return manifest;
    }

    private static string DocumentHash(string file)
    {
        return Documents.GetProperty("documents").EnumerateArray().Single(d => d.Str("file") == file).Str("blake3");
    }
}
