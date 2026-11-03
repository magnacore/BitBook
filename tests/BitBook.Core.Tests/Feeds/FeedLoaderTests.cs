// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;

namespace BitBook.Core.Tests.Feeds;

/// <summary>Rebuilding feeds from the folder, verifying everything again (TODO 1.14, analysis §7.11).</summary>
public sealed class FeedLoaderTests : IDisposable
{
    private const string Post1 = "posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md";
    private const string Note1 = "media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/note.txt";
    private const string Comment1 = "comments/2026/09/01M3C0P560RDW49FSJTWHC2GS0.md";
    private readonly VectorFolder _folder = new();

    public void Dispose()
    {
        _folder.Dispose();
    }

    [Fact]
    public void OnlyAFullDeviceSignsAndARevokedOneOnlyFromItsOwnChain()
    {
        // SPEC §3.2: the vector list has a full laptop, a node Pi and a revoked old phone.
        Assert.True(DeviceList.TryParse(TestVectors.Bytes("files/a-devices-2.json"), out DeviceList? devices, out string? error), error);
        DeviceEntry laptop = devices.Devices.Single(d => d is { Role: DeviceRole.Full, IsRevoked: false });
        DeviceEntry pi = devices.Devices.Single(d => d.Role == DeviceRole.Node);
        DeviceEntry phone = devices.Devices.Single(d => d.IsRevoked);
        Origin fromLaptop = new(laptop.Signing, 1);

        Assert.Null(FeedLoader.CheckSigner(laptop.Signing, () => true, devices, [fromLaptop]));
        Assert.Contains("full device", FeedLoader.CheckSigner(pi.Signing, () => true, devices, [new Origin(pi.Signing, 1)]), StringComparison.Ordinal);
        Assert.Contains("revoked", FeedLoader.CheckSigner(phone.Signing, () => true, devices, [fromLaptop]), StringComparison.Ordinal);
        Assert.Null(FeedLoader.CheckSigner(phone.Signing, () => true, devices, [new Origin(phone.Signing, 2)]));
        Assert.Equal("bad signature", FeedLoader.CheckSigner(laptop.Signing, () => false, devices, [fromLaptop]));
    }

    [Fact]
    public async Task TheVectorMainFeedLoadsAndOnlyItsTombstonedFilesAreStrays()
    {
        LoadedFeed main = await LoadMainAsync();

        // The post and its note were removed by batch 2, so no valid chain carries them any more.
        Assert.Equal([Note1, Post1], main.Problems.Select(p => p.Path));
        Assert.All(main.Problems, p => Assert.Contains("no valid chain", p.Reason, StringComparison.Ordinal));
        Assert.Equal(7, main.Files.Count);
        Assert.Empty(main.Missing);

        // Bob's copied comment verifies through authors/ (SPEC §6.4); the post it targets is deleted.
        Assert.Contains(_folder.Bob, main.AuthorDevices.Keys);
        RecordView comment = Assert.Single(main.Records.Comments);
        Assert.Equal(_folder.Bob, comment.Record.Author);
        Assert.Empty(main.Records.Posts);
        Assert.Contains(new RecordTarget(_folder.Owner, Ulid.Parse("01M3C0D070GDC03V0XYDPW9HEA")), main.Records.Deleted);
        Assert.Equal("Alice", main.Profile?.Name);
    }

    [Fact]
    public async Task OtherFeedsLoadWithTheAuthorsOfTheMainFeed()
    {
        LoadedFeed main = await LoadMainAsync();
        DeviceList devices = Devices();
        LoadedFeed chat = await FeedLoader.LoadAsync(_folder.Layout, _folder.Owner, FeedName.ChatTo(_folder.Bob), devices, main.AuthorDevices, TestContext.Current.CancellationToken);
        Assert.Empty(chat.Problems);
        Assert.Single(chat.Records.Chats);

        LoadedFeed self = await FeedLoader.LoadAsync(_folder.Layout, _folder.Owner, FeedName.Self, devices, main.AuthorDevices, TestContext.Current.CancellationToken);
        Assert.Empty(self.Problems);
        Assert.Equal(4, self.Files.Count);
        Assert.Null(self.Profile);
    }

    [Fact]
    public async Task ATamperedFileIsRefusedAndADeletedOneIsMissing()
    {
        string comment = _folder.PathOf(FeedName.Main, Comment1);
        byte[] bytes = await File.ReadAllBytesAsync(comment, TestContext.Current.CancellationToken);
        bytes[^3] ^= 0x01;
        await File.WriteAllBytesAsync(comment, bytes, TestContext.Current.CancellationToken);
        File.Delete(_folder.PathOf(FeedName.Main, "profile.md"));

        LoadedFeed main = await LoadMainAsync();
        Assert.Contains(main.Problems, p => p.Path == Comment1 && p.Reason.Contains("hash", StringComparison.Ordinal));
        Assert.DoesNotContain(main.Files, f => f.Path == Comment1);
        Assert.Empty(main.Records.Comments);
        Assert.Equal(["profile.md"], main.Missing);
        Assert.Null(main.Profile);
    }

    [Fact]
    public async Task AForkedBatchIsReportedAndTheChainStopsBeforeIt()
    {
        string batchTwo = Path.Combine(_folder.Layout.FeedDirectory(_folder.Owner, FeedName.Main), ".manifest", Signer(), "batches", "2.json");
        File.Copy(TestVectors.PathOf("files/invalid/batch-2-wrong-prev.json"), batchTwo, overwrite: true);

        LoadedFeed main = await LoadMainAsync();
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/2.json", StringComparison.Ordinal) && p.Reason.Contains("prev", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/3.json", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("head.json", StringComparison.Ordinal) && p.Reason.Contains("past the verified chain", StringComparison.Ordinal));

        // Only batch 1 counts: its post is back, and batch 2's files are strays.
        Assert.Contains(main.Files, f => f.Path == Post1);
        Assert.Contains(main.Problems, p => p.Path == Comment1 && p.Reason.Contains("no valid chain", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASnapshotDoesntSkipABatchTheRoleRulesRefused()
    {
        // The node Pi's chain: batch 1 adds a post, which a node may not (SPEC §3.2); batch 2 is an empty snapshot, fine on
        // its own. It doesn't count: a snapshot may skip pruned history, never a refused batch.
        using Ed25519KeyPair pi = Ed25519KeyPair.FromSeed(TestVectors.Json("keys.json").GetProperty("users")[0].GetProperty("devices")[1].GetProperty("signing").Hex("seed_hex"));
        Key32 feed = FeedName.Main.FeedId(_folder.Owner);
        DateTimeOffset time = Rfc3339.Parse("2026-09-25T12:00:00Z");
        Batch one = Batch.Create(feed, _folder.Owner, pi, 1, null, time, null, [new AddOp("posts/2026/09/01M3C0D070GDC03V0XYDPW9HEB.md", Hashing.Blake3("x"u8), 1, "post")]);
        SnapshotManifest manifest = SnapshotManifest.Create([], []);
        Batch two = Batch.Create(feed, _folder.Owner, pi, 2, one.Hash, time, manifest.Reference, []);
        string chain = Path.Combine(_folder.Layout.FeedDirectory(_folder.Owner, FeedName.Main), ".manifest", new SigningKey(pi.PublicKey).ToString());
        Directory.CreateDirectory(Path.Combine(chain, "batches"));
        Directory.CreateDirectory(Path.Combine(chain, "snapshots"));
        await File.WriteAllBytesAsync(Path.Combine(chain, "batches", "1.json"), one.StoredBytes.ToArray(), TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(chain, "batches", "2.json"), two.StoredBytes.ToArray(), TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(chain, "snapshots", "2.json"), manifest.StoredBytes, TestContext.Current.CancellationToken);

        LoadedFeed main = await LoadMainAsync();
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/1.json", StringComparison.Ordinal) && p.Reason.Contains("node", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/2.json", StringComparison.Ordinal) && p.Reason.Contains("refused batch 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BadlyNamedOrMisplacedBatchesAndSymlinksAreRefused()
    {
        string batches = Path.Combine(_folder.Layout.FeedDirectory(_folder.Owner, FeedName.Main), ".manifest", Signer(), "batches");
        File.Copy(Path.Combine(batches, "1.json"), Path.Combine(batches, "01.json"));
        File.Copy(Path.Combine(batches, "1.json"), Path.Combine(batches, "4.json"));
        Directory.CreateDirectory(Path.Combine(batches, "..", "..", "not-a-key"));
        string profile = _folder.PathOf(FeedName.Main, "profile.md");
        File.Move(profile, profile + ".real");
        File.CreateSymbolicLink(profile, profile + ".real");

        LoadedFeed main = await LoadMainAsync();
        Assert.Contains(main.Problems, p => p.Path.EndsWith("01.json", StringComparison.Ordinal) && p.Reason.Contains("name", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("4.json", StringComparison.Ordinal) && p.Reason.Contains("doesn't match where", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("not-a-key", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path == "profile.md" && p.Reason.Contains("symbolic link", StringComparison.Ordinal));
        Assert.Null(main.Profile);
        Assert.Single(main.Records.Comments); // the rest still loads
    }

    [Fact]
    public async Task RefusedBatchesAMissingSnapshotAndABrokenHeadAreReported()
    {
        string chain = Path.Combine(_folder.Layout.FeedDirectory(_folder.Owner, FeedName.Main), ".manifest", Signer());
        File.Copy(TestVectors.PathOf("files/invalid/batch-from-other-feed.json"), Path.Combine(chain, "batches", "1.json"), overwrite: true);
        File.Delete(Path.Combine(chain, "snapshots", "3.json"));
        await File.WriteAllTextAsync(Path.Combine(chain, "head.json"), "{\"not\":\"a head\"}", TestContext.Current.CancellationToken);

        LoadedFeed main = await LoadMainAsync();
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/1.json", StringComparison.Ordinal) && p.Reason.Contains("another feed", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("batches/3.json", StringComparison.Ordinal) && p.Reason.StartsWith("snapshot manifest", StringComparison.Ordinal));
        Assert.Contains(main.Problems, p => p.Path.EndsWith("head.json", StringComparison.Ordinal));
        Assert.Empty(main.Files); // batch 2 can't link without batch 1
    }

    [Fact]
    public void TheOwnersDeviceListLoadsOnlyForItsIdentity()
    {
        Assert.True(FeedLoader.TryLoadDevices(_folder.Layout, _folder.Owner, out DeviceList? devices, out string? error), error);
        Assert.Equal(2, devices.Seq);
        Assert.False(FeedLoader.TryLoadDevices(_folder.Layout, _folder.Bob, out _, out _)); // no peers/<bob>/main here

        File.Copy(TestVectors.PathOf("files/b-devices-1.json"), _folder.PathOf(FeedName.Main, "devices.json"), overwrite: true);
        Assert.False(FeedLoader.TryLoadDevices(_folder.Layout, _folder.Owner, out _, out error));
        Assert.Contains("another identity", error, StringComparison.Ordinal);
    }

    private async Task<LoadedFeed> LoadMainAsync()
    {
        return await FeedLoader.LoadAsync(_folder.Layout, _folder.Owner, FeedName.Main, Devices(), null, TestContext.Current.CancellationToken);
    }

    private static DeviceList Devices()
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes("files/a-devices-2.json"), out DeviceList? devices, out string? error), error);
        return devices;
    }

    private static string Signer()
    {
        return TestVectors.Json("documents.json").GetProperty("chains")[0].Str("signer");
    }
}
