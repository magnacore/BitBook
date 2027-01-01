// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>Kept sync warnings (SPEC §7.1, §8.3, §8.4): raised once, and read back for the sync screen (TODO 4.1).</summary>
public sealed class SyncQuarantineTests : IDisposable
{
    private static readonly DateTimeOffset Now = Rfc3339.Parse("2026-11-04T08:00:00Z");
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AKeptWarningIsRaisedOnceAndReadBackNewestFirst()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        using Ed25519KeyPair device = Ed25519KeyPair.Generate();
        IdentityKey friend = new(key.PublicKey);
        Clock clock = new(Now);
        SyncQuarantine quarantine = new(new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536)), clock);
        List<SyncAlarm> raised = [];
        quarantine.Raised += (_, alarm) => raised.Add(alarm);

        SyncAlarm fork = new(SyncAlarmKind.Fork, friend, FeedName.Main, new SigningKey(device.PublicKey), "two histories");
        Assert.True(quarantine.Keep(fork, [("batch-3.json", new byte[] { 1, 2, 3 }, null)]));
        Assert.False(quarantine.Keep(fork, [("batch-3.json", new byte[] { 1, 2, 3 }, null)])); // the same evidence: once
        clock.Now = Now.AddMinutes(1);
        Assert.True(quarantine.Keep(new SyncAlarm(SyncAlarmKind.Conflict, friend, FeedName.AudienceOf("close"), null, "two versions"), [("a.md", new byte[] { 4 }, null)]));

        Assert.Equal(2, raised.Count);
        Assert.Equal(Now, raised[0].Time);
        IReadOnlyList<SyncAlarm> kept = quarantine.List();
        Assert.Equal([SyncAlarmKind.Conflict, SyncAlarmKind.Fork], kept.Select(a => a.Kind));
        SyncAlarm read = kept[1];
        Assert.Equal((friend, FeedName.Main.Name, fork.Device, "two histories", Now), (read.Owner, read.Feed.Name, read.Device, read.Detail, read.Time));
        Assert.Equal(raised[0].Evidence, read.Evidence);
        Assert.True(File.Exists(Path.Combine(_root, read.Evidence, "batch-3.json")));
    }

    [Fact]
    public void AFriendCausesOnlySoManyWarnings()
    {
        // Forking one's own chain again and again costs nothing (TODO 5.43): the disk and the user's patience have a limit.
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        IdentityKey friend = new(key.PublicKey);
        Clock clock = new(Now);
        SyncQuarantine quarantine = new(new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536)), clock);
        int raised = 0;
        quarantine.Raised += (_, _) => raised++;
        string video = Path.Combine(_root, "video.mp4");
        File.WriteAllBytes(video, new byte[2 * 1024 * 1024]);
        for (byte i = 0; i < 100; i++)
        {
            FeedName feed = i % 2 == 0 ? FeedName.Main : FeedName.AudienceOf("close");
            quarantine.Keep(new SyncAlarm(SyncAlarmKind.Conflict, friend, feed, null, "two versions"), [("a.json", new byte[] { i }, null), ("video.mp4", null, video)], friends: true);
        }

        Assert.Equal(SyncQuarantine.AlarmsPerFriend, raised);
        Assert.Equal(SyncQuarantine.AlarmsPerFriend, quarantine.List().Count);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, ".local", "quarantine"), "video.mp4", SearchOption.AllDirectories));

        // Others, own feeds, and the same friend much later are heard.
        Assert.True(quarantine.Keep(new SyncAlarm(SyncAlarmKind.Conflict, new IdentityKey(other.PublicKey), FeedName.Main, null, "two versions"), [("a.json", new byte[] { 1 }, null)], friends: true));
        Assert.True(quarantine.Keep(new SyncAlarm(SyncAlarmKind.DevicesDiverged, friend, FeedName.Main, null, "disagree"), [("b.json", new byte[] { 2 }, null)]));
        clock.Now = Now + SyncQuarantine.AlarmWindow + TimeSpan.FromMinutes(1);
        Assert.True(quarantine.Keep(new SyncAlarm(SyncAlarmKind.Fork, friend, FeedName.Main, null, "two histories"), [("c.json", new byte[] { 3 }, null)], friends: true));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
