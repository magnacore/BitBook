// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Tests;
using BitBook.Net.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using CoreRecord = BitBook.Core.Records.Record;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// People on one in-memory network: real daemons (host, socket, API), each in its own folder under one scratch
/// directory that's deleted afterwards.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class World : IAsyncDisposable
{
    public const string Passphrase = "correct horse battery staple";
    private static readonly KdfSettings FastKdf = new(2, 65536);
    private readonly List<RunningDaemon> _daemons = [];
    private readonly Dictionary<string, DaemonTimings> _timings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _phrases = new(StringComparer.Ordinal);

    /// <summary>Test timings: quick hand-change checks and anti-entropy rounds.</summary>
    public static DaemonTimings Fast { get; } = DaemonTimings.Default with
    {
        WatchQuiet = TimeSpan.FromMilliseconds(200),
        AntiEntropy = TimeSpan.FromSeconds(2),
        AntiEntropyJitter = TimeSpan.FromMilliseconds(200),
        PresenceInterval = TimeSpan.FromSeconds(1),

        // File-system events are only a trigger; the full check is the guarantee, so tests hold even without events.
        FullCheck = TimeSpan.FromSeconds(5),
    };

    public string Root { get; } = TestHost.NewScratch();

    public InMemoryNetwork Network { get; } = new();

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (RunningDaemon daemon in _daemons)
            {
                await daemon.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    public async Task<(RunningDaemon Alice, Status AliceStatus, RunningDaemon Bob, Status BobStatus)> BefriendAsync(CancellationToken ct)
    {
        (RunningDaemon alice, Status aliceStatus) = await PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await PersonAsync("bob", "Bob");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.True((await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        return (alice, aliceStatus, bob, bobStatus);
    }

    /// <summary><paramref name="inviter"/> invites <paramref name="invitee"/> face to face, and accepts.</summary>
    public static async Task MakeFriendsAsync(RunningDaemon inviter, RunningDaemon invitee, Status inviteeStatus, CancellationToken ct)
    {
        InviteInfo invite = await inviter.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await invitee.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.True((await inviter.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = inviteeStatus.Identity }, cancellationToken: ct)).Delivered);
    }

    public async Task<(RunningDaemon Daemon, Status Status)> PersonAsync(string who, string? name, string? deviceName = null, TimeSpan? retry = null, DaemonTimings? timings = null)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        _timings[who] = (timings ?? Fast) with { FriendRetry = retry ?? (timings ?? Fast).FriendRetry };
        RunningDaemon daemon = await StartAsync(who);
        InitResponse init = await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase, Name = name ?? string.Empty, DeviceName = deviceName ?? string.Empty }, cancellationToken: ct);
        _phrases[who] = init.RecoveryPhrase;
        Status status = await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, status.State);
        return (daemon, status);
    }

    /// <summary><paramref name="existing"/>'s user pairs a new device <paramref name="who"/> (SPEC §3.5), confirming both codes.</summary>
    public async Task<(RunningDaemon Daemon, Status Status)> PairAsync(
        RunningDaemon existing, string who, string deviceName, string passphrase = Passphrase, DaemonTimings? timings = null, bool canAddDevices = false)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        _timings[who] = timings ?? Fast;
        RunningDaemon device = await StartAsync(who);
        Status pairing = await device.Client.StartJoinAsync(new StartJoinRequest { Passphrase = passphrase, DeviceName = deviceName }, cancellationToken: ct);
        Task<AddDeviceResponse> adding = existing.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = Passphrase, CanAddDevices = canAddDevices }, cancellationToken: ct).ResponseAsync;
        await EventuallyAsync(async () => (await device.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing?.Code.Length > 0, ct);
        await device.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        await adding;
        Status status = new();
        await EventuallyAsync(async () => (status = await device.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);

        // Usable once its first own-device sync brought main's audience (before that it can't post, SPEC §3.5 step 7).
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        string audience = new FolderLayout(device.Options.Folder, identity).FileInFeed(identity, FeedName.Main, "audience.json");
        await EventuallyAsync(() => Task.FromResult(File.Exists(audience)), ct);
        return (device, status);
    }

    /// <summary>The recovery phrase <paramref name="who"/>'s Init returned.</summary>
    public string PhraseOf(string who) => _phrases[who];

    /// <summary>Stops a daemon (its folder stays): the device is offline until <see cref="RestartAsync"/>.</summary>
    public async Task StopAsync(RunningDaemon daemon)
    {
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);
    }

    /// <summary>Starts a stopped device again and unlocks it.</summary>
    public async Task<RunningDaemon> StartAgainAsync(string who, string passphrase = Passphrase, string? machine = null)
    {
        RunningDaemon restarted = await StartAsync(who, machine);
        await restarted.Client.UnlockAsync(new UnlockRequest { Passphrase = passphrase }, cancellationToken: TestContext.Current.CancellationToken);
        return restarted;
    }

    public async Task<RunningDaemon> RestartAsync(RunningDaemon daemon, string who, string passphrase = Passphrase)
    {
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);
        RunningDaemon restarted = await StartAsync(who);
        await restarted.Client.UnlockAsync(new UnlockRequest { Passphrase = passphrase }, cancellationToken: TestContext.Current.CancellationToken);
        return restarted;
    }

    /// <summary>Starts <paramref name="who"/>'s daemon; <paramref name="machine"/> names another installation (a move or copy, SPEC §3.7).</summary>
    public async Task<RunningDaemon> StartAsync(string who, string? machine = null)
    {
        string folder = Path.Combine(Root, who);
        DaemonOptions options = new(folder, Path.Combine(Root, "r"), "bitbook-net", Path.Combine(Root, $"{machine ?? who}.id"), FastKdf);
        WebApplication app = DaemonHost.Build(options, services =>
        {
            services.AddSingleton<INetworkFactory>(new InMemoryNetworkFactory(Network, folder));
            services.AddSingleton(_timings.GetValueOrDefault(who, Fast));
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        RunningDaemon daemon = new(app);
        _daemons.Add(daemon);
        return daemon;
    }

    public static async Task<AudienceDocument> MainAudienceAsync(RunningDaemon daemon, Status status, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        LoadedFeed main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        Assert.Empty(main.Problems.Select(p => $"{p.Path}: {p.Reason}"));
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Main, "audience.json"), ct), out AudienceDocument? audience, out error), error);
        return audience;
    }

    public static Introduction Introduce(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out _));
        Assert.True(RecordReader.TryRead(File.ReadAllBytes(layout.FileInFeed(identity, FeedName.Main, "profile.md")), out CoreRecord? profile, out _));
        return new Introduction(devices, (ProfileRecord)profile);
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition never became true");
            await Task.Delay(50, ct);
        }
    }
}
