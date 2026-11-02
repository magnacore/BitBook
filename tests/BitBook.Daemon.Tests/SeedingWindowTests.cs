// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>The seeding window's record (SPEC §14, TODO 3.4): when large files arrived, and when their parts go.</summary>
public sealed class SeedingWindowTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromDays(14);
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;
    private readonly ManualClock _clock = new(Rfc3339.Parse("2026-11-02T08:00:00Z"));

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void PartsAreServedWithinTheWindowAndDroppedOnceAfter()
    {
        SeedingWindow seeding = New();
        HashValue video = Hashing.Blake3("video"u8);
        HashValue film = Hashing.Blake3("film"u8);
        Assert.True(seeding.Hold("feeds/peers/x/main/media/a.mp4", video, Window));
        _clock.Now += TimeSpan.FromDays(10);
        Assert.True(seeding.Hold("feeds/peers/x/main/media/b.mp4", film, Window));
        Assert.Empty(seeding.Expire(Window));

        // Day 14 of the first: its parts go, once; the second's window is still open, and the record survives a restart.
        _clock.Now += TimeSpan.FromDays(4);
        Assert.Equal([video], seeding.Expire(Window));
        Assert.Empty(seeding.Expire(Window));
        SeedingWindow again = New();
        Assert.False(again.Hold("feeds/peers/x/main/media/a.mp4", video, Window));
        Assert.True(again.Hold("feeds/peers/x/main/media/b.mp4", film, Window));
        _clock.Now += TimeSpan.FromDays(10);
        Assert.Equal([film], again.Expire(Window));
    }

    [Fact]
    public void AZeroWindowKeepsNoParts()
    {
        SeedingWindow seeding = New();
        HashValue video = Hashing.Blake3("video"u8);
        Assert.False(seeding.Hold("feeds/peers/x/main/media/a.mp4", video, TimeSpan.Zero));
        Assert.Equal([video], seeding.Expire(TimeSpan.Zero));
    }

    private SeedingWindow New()
    {
        return new SeedingWindow(new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536)), _clock);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
