// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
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
