// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace BitBook.Integration.Tests;

/// <summary>
/// Self-feed compaction across devices (SPEC §7.5, TODO 4.10a): every own device keeps a progress document, the primary
/// writes <c>state.json</c> and prunes what everyone holds once it's 30 days old, and every device, including one paired
/// afterwards, folds the same friends from what's left.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class SelfCompactionTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ThePrimaryCompactsAndPrunesAndEveryDeviceFoldsTheSameFriends()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DaemonTimings timings = World.Fast with { SelfCompactionThreshold = 3 };
        (RunningDaemon laptop, Status annStatus) = await _world.PersonAsync("ann", "Ann", timings: timings);
        (RunningDaemon desktop, _) = await _world.PairAsync(laptop, "ann-desktop", "Desktop", timings: timings);
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        (RunningDaemon carol, Status carolStatus) = await _world.PersonAsync("carol", "Carol");
        await World.MakeFriendsAsync(laptop, bob, bobStatus, ct);
        await World.MakeFriendsAsync(laptop, carol, carolStatus, ct);

        // Decisions that later ones override: blocked, then unblocked (losers that pruning may drop).
        await laptop.Client.BlockIdentityAsync(new FriendActionRequest { Identity = carolStatus.Identity }, cancellationToken: ct);
        await laptop.Client.UnblockIdentityAsync(new FriendActionRequest { Identity = carolStatus.Identity }, cancellationToken: ct);
        string before = await FriendsAsync(laptop, ct);
        await World.EventuallyAsync(async () => await FriendsAsync(desktop, ct) == before, ct, TimeSpan.FromSeconds(30));
        string events = Path.Combine(laptop.Options.Folder, "feeds", "self", "events");
        int written = Directory.EnumerateFiles(events, "*.json", SearchOption.AllDirectories).Count();

        // Nothing is pruned while it's younger than 30 days, though state.json may already be written.
        await MaintainAsync(laptop, ct);
        Assert.Equal(written, Directory.EnumerateFiles(events, "*.json", SearchOption.AllDirectories).Count());

        // 40 days on: both devices hold everything and say so; the primary prunes.
        _world.ClockOffsets["ann"] = TimeSpan.FromDays(40);
        _world.ClockOffsets["ann-desktop"] = TimeSpan.FromDays(40);
        await _world.StopAsync(desktop);
        await _world.StopAsync(laptop);
        laptop = await _world.StartAgainAsync("ann");
        desktop = await _world.StartAgainAsync("ann-desktop");
        string progress = Path.Combine(laptop.Options.Folder, "feeds", "self", "progress");
        await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(progress) && Directory.EnumerateFiles(progress).Count() == 2), ct, TimeSpan.FromSeconds(30));
        await World.EventuallyAsync(
            async () =>
            {
                await MaintainAsync(laptop, ct);
                return Directory.EnumerateFiles(events, "*.json", SearchOption.AllDirectories).Count() < written;
            },
            ct,
            TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(Path.Combine(laptop.Options.Folder, "feeds", "self", "state.json")));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(laptop.Options.Folder, ".local", "trash"), "*", SearchOption.AllDirectories));

        // The removals travel with the state.json that carries what they decided: one batch, so no device ever holds one
        // without the other.
        string[] pruneBatches = [.. Directory.EnumerateFiles(Path.Combine(laptop.Options.Folder, "feeds", "self", ".manifest"), "*.json", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "batches")
            .Select(File.ReadAllText)
            .Where(t => t.Contains("\"remove\"", StringComparison.Ordinal))];
        Assert.NotEmpty(pruneBatches);
        Assert.All(pruneBatches, t => Assert.Contains("\"state.json\"", t, StringComparison.Ordinal));
        string afterPrune = await FriendsAsync(laptop, ct);
        Assert.True(before == afterPrune, $"BEFORE {before}\nAFTER  {afterPrune}");

        // The desktop receives state.json and the removals, and folds the same friends, also after a restart.
        string desktopEvents = Path.Combine(desktop.Options.Folder, "feeds", "self", "events");
        await World.EventuallyAsync(
            () => Task.FromResult(File.Exists(Path.Combine(desktop.Options.Folder, "feeds", "self", "state.json"))
                && Directory.EnumerateFiles(desktopEvents, "*.json", SearchOption.AllDirectories).Count() < written),
            ct,
            TimeSpan.FromSeconds(30));
        desktop = await _world.RestartAsync(desktop, "ann-desktop");
        string atDesktop = await FriendsAsync(desktop, ct);
        Assert.True(before == atDesktop, $"BEFORE {before}\nDESKTOP {atDesktop}\nDESKTOP EVENTS {Dump(desktop.Options.Folder)}\nLAPTOP EVENTS {Dump(laptop.Options.Folder)}");

        // A device paired after the pruning learns the friends from state.json.
        _world.ClockOffsets["ann-tablet"] = TimeSpan.FromDays(40);
        (RunningDaemon tablet, _) = await _world.PairAsync(laptop, "ann-tablet", "Tablet");
        await World.EventuallyAsync(async () => await FriendsAsync(tablet, ct) == before, ct, TimeSpan.FromSeconds(30));
        Assert.NotEqual(annStatus.Identity, string.Empty);
    }

    [Fact]
    public async Task OwnDevicesStopWritingProgressOnceTheyHoldTheSame()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, _) = await _world.PersonAsync("ann", "Ann");
        (RunningDaemon desktop, _) = await _world.PairAsync(laptop, "ann-desktop", "Desktop");
        string progress = Path.Combine(laptop.Options.Folder, "feeds", "self", "progress");
        await World.EventuallyAsync(() => Task.FromResult(Directory.Exists(progress) && Directory.EnumerateFiles(progress).Count() == 2), ct, TimeSpan.FromSeconds(30));

        // Each progress document is news to the other device, but carries no events: it mustn't call for another one, back
        // and forth for ever. Once both hold the same, the self feed rests.
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        int settled = SelfBatches(laptop);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(settled, SelfBatches(laptop));
        Assert.Equal(settled, SelfBatches(desktop));
    }

    /// <summary>Every self-feed batch a device holds, of every own chain.</summary>
    private static int SelfBatches(RunningDaemon daemon) =>
        Directory.EnumerateFiles(Path.Combine(daemon.Options.Folder, "feeds", "self", ".manifest"), "*.json", SearchOption.AllDirectories)
            .Count(f => Path.GetFileName(Path.GetDirectoryName(f)) == "batches");

    private static string Dump(string folder)
    {
        string self = Path.Combine(folder, "feeds", "self");
        List<string> lines = [];
        if (File.Exists(Path.Combine(self, "state.json"))
            && BitBook.Core.State.SelfStateDocument.TryParse(File.ReadAllBytes(Path.Combine(self, "state.json")), out BitBook.Core.State.SelfStateDocument? state, out _))
        {
            lines.Add($"state seq {state.State.Seq} held {string.Join(",", state.Held.Select(h => $"{h.Key.ToString()[..10]}={h.Value}"))}");
            lines.AddRange(state.Events.Select(e => $"  S {e.OriginSigner.ToString()[..10]}/{e.OriginSeq} {e.Event.GetString("id")} {e.Event.GetString("event")} {(e.Event.TryGet("data", out BitBook.Core.Formats.JsonValue? d) ? d : null)}"));
        }

        string[] files = Directory.Exists(Path.Combine(self, "events")) ? [.. Directory.EnumerateFiles(Path.Combine(self, "events"), "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal)] : [];
        foreach (string file in files)
        {
            if (BitBook.Core.SelfFeed.SelfEvent.TryParse(File.ReadAllBytes(file), out BitBook.Core.SelfFeed.SelfEvent? e, out _))
            {
                lines.Add($"  F {e.Signer.ToString()[..10]} {e.Id} {e.Name} {e.Data}");
            }
        }

        return string.Join("\n", lines);
    }

    private static async Task MaintainAsync(RunningDaemon daemon, CancellationToken ct)
    {
        await daemon.App.Services.GetRequiredService<FriendService>().MaintainSelfFeedAsync(ct);
    }

    private static async Task<string> FriendsAsync(RunningDaemon daemon, CancellationToken ct)
    {
        FriendList list = await daemon.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct);
        return string.Join("|", list.Friends.OrderBy(f => f.Identity, StringComparer.Ordinal).Select(f => $"{f.Identity}:{string.Join(",", f.Audiences)}"))
            + "#" + string.Join("|", list.Blocked.Order(StringComparer.Ordinal));
    }
}
