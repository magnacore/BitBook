// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Core.State;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Core.Tests.Feeds;

/// <summary>The order-independent merge of a feed's chains and the state-document resolution (SPEC §8.3, §7.1).</summary>
public sealed class FeedMergeTests
{
    private const string Post1 = "posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md";
    private const string Note1 = "media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/note.txt";
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");
    private static readonly JsonElement Users = TestVectors.Json("keys.json").GetProperty("users");
    private static readonly IdentityKey Alice = IdentityKey.Parse(Users[0].GetProperty("identity").Str("bech32m"));
    private static readonly Key32 MainId = FeedName.Main.FeedId(Alice);
    private static readonly DeviceList AliceDevices = LoadDevices("files/a-devices-2.json");
    private static readonly DeviceList BobDevices = LoadDevices("files/b-devices-1.json");
    private static readonly DateTimeOffset Time = Rfc3339.Parse("2026-09-25T12:00:00Z");

    [Fact]
    public void TheVectorMainFeedMergesIntoItsOwnSnapshot()
    {
        FeedMergeResult result = Merge(VectorBatch(1), VectorBatch(2));
        Assert.Equal(["comments/2026/09/01M3C0P560RDW49FSJTWHC2GS0.md", "deletes/2026/09/01M3C18F404B0ARHB6YTHXKA7F.md"], result.Files.Keys);
        Assert.Equal([Note1, Post1], result.Tombstones);
        Assert.Empty(result.Conflicts);
        Assert.Empty(result.RejectedOrigins);
        Assert.Equal(2, result.StateCandidates["devices.json"].Count);

        SnapshotManifest snapshot = result.ToSnapshot(ResolveVectorState(result));
        Assert.Equal(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"), snapshot.StoredBytes);
    }

    [Fact]
    public void OrderAndSnapshotsDontChangeTheResult()
    {
        (Batch three, SnapshotManifest manifest) = (VectorBatch(3), LoadManifest());
        string expected = Fingerprint(Merge(VectorBatch(1), VectorBatch(2)));

        FeedMerge reversed = new(Alice, FeedName.Main);
        reversed.Add(three, manifest);
        reversed.Add(VectorBatch(2));
        reversed.Add(VectorBatch(1));
        FeedMergeResult withSnapshot = reversed.Build(ValidOrigin);
        Assert.Equal(expected, Fingerprint(withSnapshot));

        // A receiver that starts at the snapshot (the author pruned batches 1 and 2) sees the same content and
        // tombstones, and only the current state versions.
        FeedMerge pruned = new(Alice, FeedName.Main);
        pruned.Add(three, manifest);
        FeedMergeResult fromSnapshot = pruned.Build(ValidOrigin);
        Assert.Equal(withSnapshot.Files.Keys, fromSnapshot.Files.Keys);
        Assert.Equal(withSnapshot.Tombstones, fromSnapshot.Tombstones);
        Assert.Single(fromSnapshot.StateCandidates["devices.json"]);
    }

    [Fact]
    public void RevocationIsCheckedPerOrigin()
    {
        // The old phone was revoked with last_seq 3 in main: what it wrote up to 3 stays, even when a later snapshot
        // by another device lists it, and anything it "wrote" after is refused.
        using Ed25519KeyPair laptop = Signing(0, 0);
        SigningKey phone = SigningKey.Parse(Users[0].GetProperty("devices")[2].GetProperty("signing").Str("bech32m"));
        AddOp early = Post("01M3C0D070GDC03V0XYDPW9HEB", 1) with { Origin = new Origin(phone, 3) };
        AddOp late = Post("01M3C0D070GDC03V0XYDPW9HEC", 2) with { Origin = new Origin(phone, 4) };
        SnapshotManifest manifest = SnapshotManifest.Create([early, late], []);
        FeedMerge merge = new(Alice, FeedName.Main);
        merge.Add(Batch.Create(MainId, Alice, laptop, 4, Hashing.Blake3("3"u8), Time, manifest.Reference, []), manifest);

        FeedMergeResult result = merge.Build(ValidOrigin);
        Assert.Equal([early.Path], result.Files.Keys);
        Assert.Equal((late.Path, late.Origin!), Assert.Single(result.RejectedOrigins));
    }

    [Fact]
    public void TwoVersionsOfAContentPathOrACaseClashAreConflictsAndNeitherIsKept()
    {
        using Ed25519KeyPair laptop = Signing(0, 0);
        using Ed25519KeyPair phone = Signing(0, 2);
        const string media = "media/2026/09/01M3C0D070GDC03V0XYDPW9HEB/";
        FeedMergeResult result = Merge(
            Created(laptop, 1, Post("01M3C0D070GDC03V0XYDPW9HEB", 1), Media(media + "a.txt", 5), Media(media + "same.txt", 7)),
            Created(phone, 1, Post("01M3C0D070GDC03V0XYDPW9HEB", 2), Media(media + "A.txt", 6), Media(media + "same.txt", 7)));

        Assert.Equal([media + "same.txt"], result.Files.Keys);
        Assert.Equal(2, result.Files[media + "same.txt"].Origins.Count); // one version, carried by both chains
        Assert.Equal(2, result.Conflicts.Count);
        Assert.Contains(result.Conflicts, c => c.Paths.Count == 1 && c.Versions.Count == 2);
        Assert.Contains(result.Conflicts, c => c.Paths.Count == 2 && c.Reason.Contains("ASCII case", StringComparison.Ordinal));
    }

    [Fact]
    public void TombstonesWinOverEveryAddAndStateRemovalsKeepTheHighestSeq()
    {
        using Ed25519KeyPair laptop = Signing(0, 0);
        using Ed25519KeyPair phone = Signing(0, 2);
        AddOp post = Post("01M3C0D070GDC03V0XYDPW9HEB", 1);
        Batch add = Created(laptop, 1, post);
        Batch remove = Created(phone, 1, new RemoveOp(post.Path), new RemoveOp("audience.json", 3));
        Batch readd = Created(laptop, 2, post, new RemoveOp("audience.json", 2));
        Batch[][] orders = [[add, remove, readd], [readd, remove, add], [remove, readd, add]];
        foreach (Batch[] order in orders)
        {
            FeedMergeResult result = Merge(order);
            Assert.Empty(result.Files);
            Assert.Equal([post.Path], result.Tombstones);
            Assert.Equal(3, result.StateRemovedUpTo["audience.json"]);
        }
    }

    [Fact]
    public void ASnapshotListsTheCurrentStateVersionInsteadOfItsRemoval()
    {
        using Ed25519KeyPair laptop = Signing(0, 0);
        AddOp audience = new("audience.json", Hashing.Blake3("v4"u8), 10, "state");
        FeedMergeResult result = Merge(Created(laptop, 1, new RemoveOp("audience.json", 3)), Created(laptop, 2, audience));

        SnapshotManifest snapshot = result.ToSnapshot([result.StateCandidates["audience.json"][0]]);
        Assert.Equal("audience.json", Assert.Single(snapshot.Files).Path);
        Assert.Empty(snapshot.Removed);
        Assert.Equal([new Removal("audience.json", 3)], result.ToSnapshot([]).Removed);
    }

    [Fact]
    public void RandomChainsMergeTheSameInAnyOrderAndSurviveASnapshot()
    {
        Random random = new(1909);
        Ed25519KeyPair[] keys = [Signing(0, 0), Signing(0, 1), Signing(0, 2)];
        string[] contentPaths = [.. Enumerable.Range(0, 5).Select(i => $"posts/2026/09/01M3C0D070GDC03V0XYDPW9H{(char)('A' + i)}0.md")];
        string[] statePaths = ["audience.json", "profile.md"];
        for (int round = 0; round < 200; round++)
        {
            List<Batch> batches = [];
            foreach (Ed25519KeyPair key in keys)
            {
                for (int seq = 1; seq <= random.Next(1, 4); seq++)
                {
                    batches.Add(Created(key, seq, [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => RandomOp())]));
                }
            }

            FeedMergeResult first = Merge([.. batches]);
            FeedMergeResult second = Merge([.. batches.OrderBy(_ => random.Next())]);
            Assert.Equal(Fingerprint(first), Fingerprint(second));

            List<MergedFile> current = [.. first.StateCandidates.Values.Select(v => v[0])
                .Where(f => !first.StateRemovedUpTo.ContainsKey(f.Path))];
            SnapshotManifest manifest = first.ToSnapshot(current);
            FeedMerge fromSnapshot = new(Alice, FeedName.Main);
            fromSnapshot.Add(Batch.Create(MainId, Alice, keys[0], 9, Hashing.Blake3("8"u8), Time, manifest.Reference, []), manifest);
            FeedMergeResult restored = fromSnapshot.Build(_ => true);
            Assert.Equal(first.Files.Keys, restored.Files.Keys);
            Assert.Equal(first.Tombstones, restored.Tombstones);
            Assert.Equal(first.StateRemovedUpTo, restored.StateRemovedUpTo);
        }

        foreach (Ed25519KeyPair key in keys)
        {
            key.Dispose();
        }

        BatchOp RandomOp()
        {
            return random.Next(5) switch
            {
                0 or 1 => Post(contentPaths[random.Next(contentPaths.Length)][14..40], random.Next(3)),
                2 => new RemoveOp(contentPaths[random.Next(contentPaths.Length)]),
                3 => random.Next(2) == 0
                    ? new AddOp("profile.md", Hashing.Blake3([(byte)random.Next(3)]), 10, "profile")
                    : new AddOp("audience.json", Hashing.Blake3([(byte)random.Next(3)]), 10, "state"),
                _ => new RemoveOp(statePaths[random.Next(2)], random.Next(1, 4)),
            };
        }
    }

    [Fact]
    public void SingleWriterStateIsHighestSeqThenHighestSignerAndForksAreDropped()
    {
        SigningKey a = SigningKey.Parse(Users[0].GetProperty("devices")[0].GetProperty("signing").Str("bech32m"));
        SigningKey b = SigningKey.Parse(Users[0].GetProperty("devices")[1].GetProperty("signing").Str("bech32m"));
        SigningKey high = string.CompareOrdinal(a.ToString(), b.ToString()) > 0 ? a : b;
        SigningKey low = high == a ? b : a;

        Assert.Equal("4", Winner(Fake(2, low, "2"), Fake(4, low, "4"), Fake(3, high, "3")));
        Assert.Equal("h", Winner(Fake(4, low, "l"), Fake(4, high, "h")));
        Assert.Equal("1", Winner(Fake(1, low, "1")));

        // A fork at seq 5 by one signer: both are dropped and returned, and seq 4 stays in effect.
        StateResolution<SignedState> forked = StateResolver.Resolve([Fake(4, low, "4"), Fake(5, low, "x"), Fake(5, low, "y")], null, ResolutionRule.SingleWriter, AliceDevices);
        Assert.Equal("4", Body(forked.Current!));
        Assert.Equal(2, forked.Forked.Count);

        // The same payload with other bytes is one version, not a fork, and every node keeps the same bytes.
        StateVersion<SignedState> v1 = Fake(5, low, "same", fileSeed: 1);
        StateVersion<SignedState> v2 = Fake(5, low, "same", fileSeed: 2);
        StateResolution<SignedState> same = StateResolver.Resolve([v1, v2], null, ResolutionRule.SingleWriter, AliceDevices);
        Assert.Empty(same.Forked);
        Assert.Equal(same.Current, StateResolver.Resolve([v2, v1], null, ResolutionRule.SingleWriter, AliceDevices).Current);

        // Removed versions don't count, and a later higher seq is valid again (SPEC §8.3).
        Assert.Null(StateResolver.Resolve([Fake(2, low, "2"), Fake(3, high, "3")], 3, ResolutionRule.SingleWriter, AliceDevices).Current);
        Assert.Equal("4", Body(StateResolver.Resolve([Fake(2, low, "2"), Fake(3, high, "3"), Fake(4, low, "4")], 3, ResolutionRule.SingleWriter, AliceDevices).Current!));

        string? Winner(params StateVersion<SignedState>[] versions)
        {
            StateVersion<SignedState>? current = StateResolver.Resolve(versions, null, ResolutionRule.SingleWriter, AliceDevices).Current;
            return current is null ? null : Body(current);
        }
    }

    [Fact]
    public void SharedStateComesFromTheCurrentOrMostRecentFormerPrimary()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(Users[0].GetProperty("identity").Hex("seed_hex"));
        DeviceEntry pi = AliceDevices.Devices.Single(d => d.Role == DeviceRole.Node);
        DeviceList handedOver = DeviceList.Create(identity, AliceDevices.Seq + 1, pi.Endpoint, [AliceDevices.Primary], AliceDevices.Devices);
        SigningKey laptop = AliceDevices.FindByEndpoint(AliceDevices.Primary)!.Signing;
        SigningKey phone = AliceDevices.Devices.Single(d => d.IsRevoked).Signing;

        Assert.Equal(ResolutionRule.Shared, StateResolver.RuleFor("keys/3.json"));
        Assert.Equal(ResolutionRule.IdentitySigned, StateResolver.RuleFor("authors/x.json"));
        Assert.Equal(ResolutionRule.SingleWriter, StateResolver.RuleFor("profile.md"));

        Assert.Equal("pi", Shared(Fake(7, laptop, "laptop"), Fake(2, pi.Signing, "pi"), Fake(9, phone, "phone")));
        Assert.Equal("laptop", Shared(Fake(7, laptop, "laptop"), Fake(9, phone, "phone")));
        Assert.Null(Shared(Fake(9, phone, "phone")));

        string? Shared(params StateVersion<SignedState>[] versions)
        {
            StateVersion<SignedState>? current = StateResolver.Resolve(versions, null, ResolutionRule.Shared, handedOver).Current;
            return current is null ? null : Body(current);
        }
    }

    [Fact]
    public void DeviceListsBreakTiesByPayloadHash()
    {
        DeviceList one = LoadDevices("files/a-devices-1.json");
        StateVersion<DeviceList> first = StateResolver.Version(one, StateFile("devices.json", 1));
        StateVersion<DeviceList> second = StateResolver.Version(AliceDevices, StateFile("devices.json", 2));
        Assert.Same(AliceDevices, StateResolver.Resolve([first, second], null, ResolutionRule.IdentitySigned, AliceDevices).Current!.Document);

        StateVersion<DeviceList> tieA = first with { Seq = 9 };
        StateVersion<DeviceList> tieB = second with { Seq = 9 };
        DeviceList expected = string.CompareOrdinal(one.PayloadHash.ToString(), AliceDevices.PayloadHash.ToString()) > 0 ? one : AliceDevices;
        Assert.Same(expected, StateResolver.Resolve([tieA, tieB], null, ResolutionRule.IdentitySigned, AliceDevices).Current!.Document);
    }

    private static List<MergedFile> ResolveVectorState(FeedMergeResult result)
    {
        List<MergedFile> current = [];
        foreach ((string path, IReadOnlyList<MergedFile> versions) in result.StateCandidates)
        {
            MergedFile? chosen = path switch
            {
                _ when StateResolver.RuleFor(path) == ResolutionRule.IdentitySigned =>
                    StateResolver.Resolve(versions.Select(v => StateResolver.Version(LoadDevices(VectorFile(v)), v)), null, ResolutionRule.IdentitySigned, AliceDevices).Current?.File,
                "profile.md" => StateResolver.Resolve(versions.Select(v => StateResolver.Version(ReadProfile(VectorFile(v)), v)), null, ResolutionRule.SingleWriter, AliceDevices).Current?.File,
                "audience.json" => StateResolver.Resolve(versions.Select(v => StateResolver.Version(ParseAudience(VectorFile(v)), v)), null, ResolutionRule.Shared, AliceDevices).Current?.File,
                _ => StateResolver.Resolve(versions.Select(v => StateResolver.Version(ParsePresence(VectorFile(v)), v)), null, ResolutionRule.SingleWriter, AliceDevices).Current?.File,
            };
            current.Add(chosen ?? throw new InvalidOperationException(path));
        }

        return current;
    }

    private static string VectorFile(MergedFile file)
    {
        return Documents.GetProperty("documents").EnumerateArray().Single(d => d.Str("blake3") == file.Version.Hash.ToString()).Str("file");
    }

    private static ProfileRecord ReadProfile(string file)
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes(file), out Record? record, out string? error), error);
        return Assert.IsType<ProfileRecord>(record);
    }

    private static SignedState ParseAudience(string file)
    {
        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes(file), out AudienceDocument? doc, out string? error), error);
        return doc.State;
    }

    private static SignedState ParsePresence(string file)
    {
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes(file), out PresenceDocument? doc, out string? error), error);
        return doc.State;
    }

    private static bool ValidOrigin(Origin origin)
    {
        return origin.Feed is Key32 outbox ? BobDevices.IsChainSeqValid(origin.Signer, outbox, origin.Seq) : AliceDevices.IsChainSeqValid(origin.Signer, MainId, origin.Seq);
    }

    private static FeedMergeResult Merge(params Batch[] batches)
    {
        FeedMerge merge = new(Alice, FeedName.Main);
        foreach (Batch batch in batches)
        {
            merge.Add(batch);
        }

        return merge.Build(ValidOrigin);
    }

    private static string Fingerprint(FeedMergeResult result)
    {
        StringBuilder text = new();
        foreach (MergedFile file in result.Files.Values.Concat(result.StateCandidates.Values.SelectMany(v => v)).Concat(result.Conflicts.SelectMany(c => c.Versions)))
        {
            text.Append(file.Path).Append(' ').Append(file.Version.Hash).Append(' ').AppendJoin(',', file.Origins.Select(o => $"{o.Signer}:{o.Seq}")).Append('\n');
        }

        text.AppendJoin(',', result.Tombstones).Append('\n').AppendJoin(',', result.StateRemovedUpTo.Select(r => $"{r.Key}:{r.Value}"));
        return text.ToString();
    }

    private static Batch VectorBatch(int seq)
    {
        Assert.True(Batch.TryParse(TestVectors.Bytes($"files/a-main-laptop-batch-{seq}.json"), out Batch? batch, out string? error), error);
        return batch;
    }

    private static Batch Created(Ed25519KeyPair key, long seq, params BatchOp[] ops)
    {
        return Batch.Create(MainId, Alice, key, seq, seq == 1 ? null : Hashing.Blake3([(byte)seq]), Time, null, ops);
    }

    private static SnapshotManifest LoadManifest()
    {
        Assert.True(SnapshotManifest.TryParse(TestVectors.Bytes("files/a-main-laptop-snapshot-3.json"), out SnapshotManifest? manifest, out string? error), error);
        return manifest;
    }

    private static DeviceList LoadDevices(string file)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        return list;
    }

    private static Ed25519KeyPair Signing(int user, int device)
    {
        return Ed25519KeyPair.FromSeed(Users[user].GetProperty("devices")[device].GetProperty("signing").Hex("seed_hex"));
    }

    private static AddOp Post(string ulid, int version)
    {
        return new AddOp($"posts/2026/09/{ulid}.md", Hashing.Blake3([(byte)version]), 100, "post");
    }

    private static AddOp Media(string path, int version)
    {
        return new AddOp(path, Hashing.Blake3([(byte)version]), 100, "media");
    }

    private static MergedFile StateFile(string path, int version)
    {
        return new MergedFile(new AddOp(path, Hashing.Blake3([(byte)version]), 10, "state"), [new Origin(SigningKey.Parse(Users[0].GetProperty("devices")[0].GetProperty("signing").Str("bech32m")), 1)]);
    }

    private static StateVersion<SignedState> Fake(long seq, SigningKey signer, string body, int fileSeed = 0)
    {
        JsonObject doc = new([new("body", new JsonString(body))]);
        byte[] payload = Jcs.SerializeUtf8(doc);
        SignedState state = new("presence", seq, signer, doc, payload, [.. payload, (byte)fileSeed]);
        MergedFile file = new(new AddOp("presence/x.json", Hashing.Blake3(state.StoredBytes), state.StoredBytes.Length, "state"), [new Origin(signer, 1)]);
        return StateResolver.Version(state, file);
    }

    private static string Body(StateVersion<SignedState> version)
    {
        return version.Document.Document.GetString("body")!;
    }
}
