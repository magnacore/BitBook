// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Sync;
using BitBook.Daemon.Watching;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>Receiver retention and the disk cap (SPEC §13, TODO 3.6): friends' old content goes, own content never.</summary>
public sealed class RetentionTests : IDisposable
{
    private static readonly DateTimeOffset Now = Rfc3339.Parse("2026-11-03T08:00:00Z");
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;
    private readonly IdentityKey _me = Identity(1);
    private readonly IdentityKey _friend = Identity(2);

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task FriendsRecordsAndMediaOlderThanTheMonthsGoAndAreNeverFetchedAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(_root, _me);
        Ulid old = Ulid.New(Now.AddMonths(-7));
        Ulid recent = Ulid.New(Now.AddMonths(-1));
        string oldPost = Write(layout, _friend, FeedName.Main, $"posts/2026/04/{old}.md", 100);
        string oldPhoto = Write(layout, _friend, FeedName.Main, $"media/2026/04/{old}/photo.jpg", 1000);
        string oldChat = Write(layout, _friend, FeedName.ChatTo(_me), $"messages/2026/04/{old}.md", 100);
        string recentPost = Write(layout, _friend, FeedName.Main, $"posts/2026/10/{recent}.md", 100);
        string state = Write(layout, _friend, FeedName.Main, "audience.json", 100);
        string ownOld = Write(layout, _me, FeedName.Main, $"posts/2026/04/{old}.md", 100);

        (Retention retention, PurgeList purged) = New();
        RetentionResult result = await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct);
        Assert.Equal(new RetentionResult(3, 0), result);
        Assert.False(File.Exists(oldPost) || File.Exists(oldPhoto) || File.Exists(oldChat));
        Assert.True(File.Exists(recentPost) && File.Exists(state) && File.Exists(ownOld));
        Assert.True(purged.IsPurged(_friend, FeedName.Main, $"posts/2026/04/{old}.md"));
        Assert.True(purged.IsPurged(_friend, FeedName.ChatTo(_me), $"messages/2026/04/{old}.md"));
        Assert.Equal(new RetentionResult(0, 0), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct));
    }

    [Fact]
    public async Task TheTrashIsEmptiedOfWhatWaitedLongerThanTheMonths()
    {
        // SPEC 1.4 §15, TODO 5.19: removed files wait in .local/trash/ for storage.trash_months, then go for good.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string trash = Path.Combine(_root, ".local", "trash");
        string old = Directory.CreateDirectory(Path.Combine(trash, "20260401T120000Z", "main", "media")).FullName;
        File.WriteAllBytes(Path.Combine(old, "video.mp4"), new byte[1000]);
        string oldPlugin = Directory.CreateDirectory(Path.Combine(trash, "plugin-org.example.notes-20260301T080000Z")).FullName;
        string recent = Directory.CreateDirectory(Path.Combine(trash, "20261020T090000Z", "main")).FullName;
        string undated = Directory.CreateDirectory(Path.Combine(trash, "kept by hand")).FullName;

        (Retention retention, _) = New();
        Assert.Equal(new RetentionResult(0, 0, 0), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct));
        Assert.True(Directory.Exists(old));

        Assert.Equal(new RetentionResult(0, 0, 2), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct, trashMonths: 6));
        Assert.False(Directory.Exists(Path.Combine(trash, "20260401T120000Z")) || Directory.Exists(oldPlugin));
        Assert.True(Directory.Exists(recent) && Directory.Exists(undated));

        // 0: everything dated goes at the next run; what someone else put there stays.
        Assert.Equal(new RetentionResult(0, 0, 1), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct, trashMonths: 0));
        Assert.False(Directory.Exists(Path.Combine(trash, "20261020T090000Z")));
        Assert.True(Directory.Exists(undated));
    }

    [Fact]
    public async Task AFriendsPhotoStaysWithTheirProfileHoweverOld()
    {
        // SPEC 1.3.1 §13: the file the current profile names as its avatar belongs to it, a state document (TODO 5.18).
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(_root, _me);
        Ulid set = Ulid.New(Now.AddMonths(-9));
        string avatar = $"media/{FeedPaths.YearMonth(set)}/{set}/avatar.webp";
        string photo = Write(layout, _friend, FeedName.Main, avatar, 20_000);
        string formerPhoto = Write(layout, _friend, FeedName.Main, $"media/{FeedPaths.YearMonth(set)}/{set}/old-avatar.webp", 20_000);
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(Enumerable.Repeat((byte)2, 32).ToArray());
        string profile = layout.FileInFeed(_friend, FeedName.Main, "profile.md");
        await File.WriteAllBytesAsync(profile, RecordWriter.Profile(new RecordHeader(set, _friend, set.Time), 3, "Friend", avatar, string.Empty, signer), ct);

        (Retention retention, _) = New();
        Assert.Equal(new RetentionResult(1, 0), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct));
        Assert.True(File.Exists(photo) && File.Exists(profile));
        Assert.False(File.Exists(formerPhoto));

        // Nor is it evicted over the disk cap.
        Assert.Equal(new RetentionResult(0, 0), await retention.RunAsync(_me, months: 600, capBytes: 1, ct));
        Assert.True(File.Exists(photo));
    }

    [Fact]
    public async Task OverTheCapTheOldestMediaGoFirstAndRecordsStay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(_root, _me);
        Ulid first = Ulid.New(Now.AddDays(-30));
        Ulid second = Ulid.New(Now.AddDays(-20));
        Ulid third = Ulid.New(Now.AddDays(-10));
        string post = Write(layout, _friend, FeedName.Main, $"posts/2026/10/{first}.md", 500);
        string a = Write(layout, _friend, FeedName.Main, $"media/2026/10/{first}/a.mp4", 1000);
        string b = Write(layout, _friend, FeedName.AudienceOf("close"), $"media/2026/10/{second}/b.mp4", 1000);
        string c = Write(layout, _friend, FeedName.Main, $"media/2026/10/{third}/c.mp4", 1000);

        (Retention retention, PurgeList purged) = New();
        RetentionResult result = await retention.RunAsync(_me, months: 6, capBytes: 1500, ct);
        Assert.Equal(new RetentionResult(0, 2), result);
        Assert.False(File.Exists(a) || File.Exists(b));
        Assert.True(File.Exists(c) && File.Exists(post));
        Assert.True(purged.IsPurged(_friend, FeedName.AudienceOf("close"), $"media/2026/10/{second}/b.mp4"));
    }

    [Fact]
    public async Task WhoPostsMostMakesRoomFirstWhateverTheDatesTheyClaim()
    {
        // Mallory fills the cap with media dated in the future: before TODO 5.43, everyone else's went instead.
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(_root, _me);
        IdentityKey mallory = Identity(3);
        Ulid photo = Ulid.New(Now.AddDays(-30));
        string alices = Write(layout, _friend, FeedName.Main, $"media/2026/10/{photo}/a.jpg", 1000);
        List<string> flood = [];
        for (int day = 1; day <= 4; day++)
        {
            flood.Add(Write(layout, mallory, FeedName.Main, $"media/2099/01/{Ulid.New(Now.AddYears(70).AddDays(day))}/{day}.mp4", 1000));
        }

        (Retention retention, _) = New();
        Assert.Equal(new RetentionResult(0, 2), await retention.RunAsync(_me, months: 6, capBytes: 3000, ct));
        Assert.True(File.Exists(alices));
        Assert.Equal(2, flood.Count(File.Exists));

        // And what's dated in the future gets older all the same, from the day it came.
        foreach (string file in flood.Where(File.Exists))
        {
            File.SetLastWriteTimeUtc(file, Now.AddMonths(-7).UtcDateTime);
        }

        Assert.Equal(new RetentionResult(2, 0), await retention.RunAsync(_me, months: 6, capBytes: 3000, ct));
        Assert.True(File.Exists(alices));
    }

    [Fact]
    public async Task FilesOfKindsNotKnownHereCountToo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FolderLayout layout = new(_root, _me);
        string old = Write(layout, _friend, FeedName.Main, "x/poll/old.bin", 1000);
        string recent = Write(layout, _friend, FeedName.Main, "x/poll/new.bin", 1000);
        File.SetLastWriteTimeUtc(old, Now.AddMonths(-7).UtcDateTime);
        (Retention retention, PurgeList purged) = New();
        Assert.Equal(new RetentionResult(1, 0), await retention.RunAsync(_me, months: 6, capBytes: long.MaxValue, ct));
        Assert.Equal((false, true), (File.Exists(old), File.Exists(recent)));
        Assert.True(purged.IsPurged(_friend, FeedName.Main, "x/poll/old.bin"));
        Assert.Equal(new RetentionResult(0, 1), await retention.RunAsync(_me, months: 6, capBytes: 500, ct));
    }

    private (Retention, PurgeList) New()
    {
        DaemonOptions options = new(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536));
        FeedWriter writer = new(_root, TimeProvider.System);
        PurgeList purged = new(_root);
        FeedIndexer indexer = new(options, writer, purged, NullLogger<FeedIndexer>.Instance);
        return (new Retention(options, writer, purged, indexer, new FixedClock(Now), NullLogger<Retention>.Instance), purged);
    }

    private static string Write(FolderLayout layout, IdentityKey owner, FeedName feed, string path, int bytes)
    {
        string full = layout.FileInFeed(owner, feed, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    private static IdentityKey Identity(byte seed)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(Enumerable.Repeat(seed, 32).ToArray());
        return new IdentityKey(key.PublicKey);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
