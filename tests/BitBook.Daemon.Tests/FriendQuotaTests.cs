// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>Per-friend quotas (SPEC §16, TODO 3.5): stored bytes per feed, batches per hour, and the media asked for.</summary>
public sealed class FriendQuotaTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;
    private readonly ManualClock _clock = new(Rfc3339.Parse("2026-11-02T08:00:00Z"));
    private readonly IdentityKey _me = Identity(1);
    private readonly IdentityKey _friend = Identity(2);

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AFeedOverItsBytesPausesOnceAndMediaAskedForDoesntCount()
    {
        FolderLayout layout = new(_root, _me);
        FriendQuotas quotas = New();
        List<string> told = [];
        quotas.Paused += (_, p) => told.Add(p.Reason);
        Write(layout, "posts/2026/11/a.md", 600);
        Write(layout, "media/2026/11/x/video.mp4", 600);
        Assert.Equal(1200, quotas.StoredBytes(layout, _friend, FeedName.Main));

        Assert.Equal(0, quotas.Room(layout, _friend, FeedName.Main, feedBytes: 1000));
        Assert.Equal(0, quotas.Room(layout, _friend, FeedName.Main, feedBytes: 1000));
        Assert.Single(told);
        Assert.Contains("paused", told[0], StringComparison.Ordinal);
        Assert.Equal(long.MaxValue, quotas.Room(layout, _me, FeedName.Main, feedBytes: 0)); // own feeds have no quota

        quotas.Requested(_friend, FeedName.Main, "media/2026/11/x/video.mp4");
        Assert.Equal(600, New().StoredBytes(layout, _friend, FeedName.Main));
        Assert.Equal(400, quotas.Room(layout, _friend, FeedName.Main, feedBytes: 1000));
    }

    [Fact]
    public void AFeedThatDoesntFitStaysPausedUntilASyncThatFits()
    {
        FolderLayout layout = new(_root, _me);
        FriendQuotas quotas = New();
        List<string> told = [];
        quotas.Paused += (_, p) => told.Add(p.Reason);

        // Room is left, but not for what comes: one pause, told once, however often it's tried.
        for (int sync = 0; sync < 3; sync++)
        {
            Assert.Equal(1000, quotas.Room(layout, _friend, FeedName.Main, feedBytes: 1000));
            quotas.Synced(_friend, FeedName.Main, full: true, feedBytes: 1000);
            Assert.Single(quotas.CurrentPauses());
        }

        Assert.Single(told);
        quotas.Synced(_friend, FeedName.Main, full: false, feedBytes: 1000);
        Assert.Empty(quotas.CurrentPauses());
    }

    [Fact]
    public void TooManyBatchesInAnHourPauseUntilTheHourPasses()
    {
        FolderLayout layout = new(_root, _me);
        FriendQuotas quotas = New();
        quotas.Arrived(_friend, 400);
        _clock.Now += TimeSpan.FromMinutes(30);
        Assert.NotEqual(0, quotas.Room(layout, _friend, FeedName.Main));
        quotas.Arrived(_friend, 200);
        Assert.Equal(0, quotas.Room(layout, _friend, FeedName.Main));

        _clock.Now += TimeSpan.FromMinutes(31);
        Assert.NotEqual(0, quotas.Room(layout, _friend, FeedName.Main));
    }

    private FriendQuotas New()
    {
        return new FriendQuotas(new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536)), _clock);
    }

    private void Write(FolderLayout layout, string path, int bytes)
    {
        string full = layout.FileInFeed(_friend, FeedName.Main, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
    }

    private static IdentityKey Identity(byte seed)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(Enumerable.Repeat(seed, 32).ToArray());
        return new IdentityKey(key.PublicKey);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
