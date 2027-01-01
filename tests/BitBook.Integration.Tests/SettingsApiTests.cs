// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;

namespace BitBook.Integration.Tests;

/// <summary>
/// Settings through the API (SPEC §15, TODO 4.1): read and changed one at a time, applied at once where they can be,
/// and shared ones followed by every own device through the self feed and written back to its <c>bitbook.toml</c>.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class SettingsApiTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task SettingsChangeHereAtOnceOrAtTheNextUnlockAndSharedOnesReachEveryOwnDevice()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, _) = await _world.PersonAsync("laptop", "Alice");
        (RunningDaemon desktop, _) = await _world.PairAsync(laptop, "desktop", "Desktop");

        // Every key, with its value and rule.
        SettingsResponse all = await laptop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct);
        Assert.Equal(17, all.Settings.Count);
        Setting months = all.Settings.Single(s => s.Key == "retention.months");
        Assert.Equal((6L, true, true, "an integer from 1 to 1200"), (months.Value.Integer, months.Shared, months.Live, months.Rule));

        // Media settings apply at once: a lower attachment limit refuses the next post.
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = laptop.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed
        SetSettingResponse limited = await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "media.max_attachment_mb", Value = new SettingValue { Integer = 1 } }, cancellationToken: ct);
        Assert.Equal((1L, true), (limited.Setting.Value.Integer, limited.AppliesNow));
        string photo = Path.Combine(_world.Root, "photo.jpg");
        await File.WriteAllBytesAsync(photo, new byte[(2 * 1024 * 1024) + 1], ct);
        RpcException tooLarge = await Assert.ThrowsAsync<RpcException>(async () => await laptop.Client.CreatePostAsync(new CreatePostRequest { Body = "Big", AttachmentFiles = { photo } }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, tooLarge.StatusCode);
        SettingsChanged? announced = null;
        while (announced is null && await events.ResponseStream.MoveNext(ct))
        {
            announced = events.ResponseStream.Current.Settings;
        }

        await watching.CancelAsync();
        Assert.Contains("media.max_attachment_mb", announced!.Keys);

        // A shared setting reaches the desktop through the self feed, and is written back to its bitbook.toml.
        await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "retention.months", Value = new SettingValue { Integer = 12 } }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await desktop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.Single(s => s.Key == "retention.months").Value.Integer == 12, ct, TimeSpan.FromSeconds(30));
        string desktopFile = Path.Combine(desktop.Options.Folder, "bitbook.toml");
        await World.EventuallyAsync(async () => (await File.ReadAllTextAsync(desktopFile, ct)).Contains("months = 12", StringComparison.Ordinal), ct);

        // The theme (SPEC 1.1) is shared too, and applies at once.
        SetSettingResponse dark = await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "ui.theme", Value = new SettingValue { Text = "dark" } }, cancellationToken: ct);
        Assert.Equal(("dark", true, true), (dark.Setting.Value.Text, dark.Setting.Shared, dark.AppliesNow));
        await World.EventuallyAsync(async () => (await desktop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.Single(s => s.Key == "ui.theme").Value.Text == "dark", ct, TimeSpan.FromSeconds(30));

        // The self feed wins over a hand edit of a shared key, from the moment the daemon unlocks (before any sync).
        await _world.StopAsync(desktop);
        await File.WriteAllTextAsync(desktopFile, (await File.ReadAllTextAsync(desktopFile, ct)).Replace("months = 12", "months = 6", StringComparison.Ordinal), ct);
        desktop = await _world.StartAgainAsync("desktop");
        Assert.Equal(12, (await desktop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.Single(s => s.Key == "retention.months").Value.Integer);
        Assert.Contains("months = 12", await File.ReadAllTextAsync(desktopFile, ct), StringComparison.Ordinal);

        // Network settings take effect at the next unlock; values break rules; a device-local one stays on this device.
        SetSettingResponse mdns = await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "network.mdns", Value = new SettingValue { Text = "off" } }, cancellationToken: ct);
        Assert.Equal(("off", false), (mdns.Setting.Value.Text, mdns.AppliesNow));
        RpcException invalid = await Assert.ThrowsAsync<RpcException>(async () => await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "retention.months", Value = new SettingValue { Integer = 0 } }, cancellationToken: ct));
        Assert.Contains("1 to 1200", invalid.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "retention.forever", Value = new SettingValue { Integer = 1 } }, cancellationToken: ct))).StatusCode);
        Assert.Equal("trusted", (await desktop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.Single(s => s.Key == "network.mdns").Value.Text);

        // Locked: device-local settings can still change; shared ones need the self feed.
        await laptop.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.False((await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "media.auto_download_mb", Value = new SettingValue { Integer = 10 } }, cancellationToken: ct)).AppliesNow);
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(async () => await laptop.Client.SetSettingAsync(new SetSettingRequest { Key = "retention.months", Value = new SettingValue { Integer = 3 } }, cancellationToken: ct))).StatusCode);
        Assert.Equal(10, (await laptop.Client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.Single(s => s.Key == "media.auto_download_mb").Value.Integer);
    }

    [Fact]
    public async Task ThePassphraseChangesOnlyWithTheCurrentOneAndThenAloneUnlocks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.ChangePassphraseAsync(new ChangePassphraseRequest { Current = "guess", Next = "new one" }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        await alice.Client.ChangePassphraseAsync(new ChangePassphraseRequest { Current = World.Passphrase, Next = "a new passphrase" }, cancellationToken: ct);

        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct))).StatusCode);
        Assert.Equal(DaemonState.Running, (await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = "a new passphrase" }, cancellationToken: ct)).State);
    }
}
