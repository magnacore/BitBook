// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Core.Settings;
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

    /// <summary>Every daemon running now.</summary>
    public IReadOnlyList<RunningDaemon> Daemons => _daemons;

    /// <summary>
    /// How long to wait for an answer that's repeated every 100 ms: a stranger may knock five times a minute (SPEC §9.3), so
    /// on a machine slow to unlock the other side, the tries are used up before it listens, and the next comes a minute later.
    /// The app repeats once a minute and never gets there.
    /// </summary>
    public static readonly TimeSpan RepeatedAnswer = TimeSpan.FromSeconds(90);

    /// <summary>Test timings: quick hand-change checks and anti-entropy rounds.</summary>
    public static DaemonTimings Fast { get; } = DaemonTimings.Default with
    {
        WatchQuiet = TimeSpan.FromMilliseconds(200),
        AntiEntropy = TimeSpan.FromSeconds(2),
        AntiEntropyJitter = TimeSpan.FromMilliseconds(200),
        PresenceInterval = TimeSpan.FromSeconds(1),
        AfterFailure = TimeSpan.FromMilliseconds(500),

        // File-system events are only a trigger; the full check is the guarantee, so tests hold even without events.
        FullCheck = TimeSpan.FromSeconds(5),
    };

    /// <summary>
    /// People on one in-memory network (the default), or each daemon with its real <c>bitbook-net</c> sidecar on loopback:
    /// no relays, no DHT, no mDNS (TODO 2.17).
    /// </summary>
    public World(bool realNetwork = false)
    {
        RealNetwork = realNetwork;
    }

    public bool RealNetwork { get; }

    /// <summary>
    /// Whether a restarted device asks for its last port, as BitBook does (TODO 5.34). Off: every restart is a new address,
    /// so the tests also cover a device whose port was taken, or that moved to another network.
    /// </summary>
    public bool KeepPorts { get; init; }

    /// <summary>Whether daemons make real thumbnails with FFmpeg (TODO 3.1); off unless a test needs them.</summary>
    public bool Thumbnails { get; init; }

    /// <summary>Daemons whose clock runs off the real one by this much (TODO 3.6: a friend's post that's months old).</summary>
    public Dictionary<string, TimeSpan> ClockOffsets { get; } = new(StringComparer.Ordinal);

    /// <summary>The OS keyring each daemon sees (TODO 4.10); without one, it has none.</summary>
    public Dictionary<string, IKeyring> Keyrings { get; } = new(StringComparer.Ordinal);

    private sealed class OffsetClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }

    /// <summary>The free space daemons see on their folder's disk, when a test fakes it (TODO 3.5); the real count otherwise.</summary>
    public long? FreeBytes { get; set; }

    private sealed class FixedSpace(long free) : Daemon.Media.IDiskSpace
    {
        public long FreeBytes(string path) => free;
    }

    private sealed class NoThumbnails : Daemon.Media.IThumbnails
    {
        public Task<bool> MakeAsync(string source, string mime, string target, CancellationToken cancellationToken) => Task.FromResult(false);
    }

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
        await AcceptAsync(alice, aliceStatus, bob, bobStatus, ct);
        return (alice, aliceStatus, bob, bobStatus);
    }

    /// <summary><paramref name="inviter"/> invites <paramref name="invitee"/> face to face, and accepts.</summary>
    public static async Task MakeFriendsAsync(RunningDaemon inviter, RunningDaemon invitee, Status inviteeStatus, CancellationToken ct)
    {
        InviteInfo invite = await inviter.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await invitee.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        await AcceptAsync(inviter, await inviter.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct), invitee, inviteeStatus, ct);
    }

    /// <summary>
    /// The inviter accepts. FRIEND_ACCEPT usually arrives at once; when it doesn't (real QUIC under load), the daemon retries
    /// it, so the friendship is awaited on the invitee's side instead.
    /// </summary>
    private static async Task AcceptAsync(RunningDaemon inviter, Status inviterStatus, RunningDaemon invitee, Status inviteeStatus, CancellationToken ct)
    {
        if (!(await inviter.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = inviteeStatus.Identity }, cancellationToken: ct)).Delivered)
        {
            await EventuallyAsync(async () => (await invitee.Client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct)).Friends.Any(f => f.Identity == inviterStatus.Identity), ct, TimeSpan.FromSeconds(60));
        }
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
        RunningDaemon existing, string who, string deviceName, string passphrase = Passphrase, DaemonTimings? timings = null, bool canAddDevices = false,
        Contracts.Daemon.V1.DeviceRole role = Contracts.Daemon.V1.DeviceRole.Full)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        _timings[who] = timings ?? Fast;
        RunningDaemon device = await StartAsync(who);
        Status pairing = await device.Client.StartJoinAsync(new StartJoinRequest { Passphrase = passphrase, DeviceName = deviceName }, cancellationToken: ct);
        Task<AddDeviceResponse> adding = existing.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = Passphrase, CanAddDevices = canAddDevices, Role = role }, cancellationToken: ct).ResponseAsync;
        await EventuallyAsync(async () => (await device.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing?.Code.Length > 0, ct);
        await device.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        await adding;
        Status status = new();
        await EventuallyAsync(async () => (status = await device.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);

        if (role == Contracts.Daemon.V1.DeviceRole.Storage)
        {
            // A storage device holds mirrors only: no main feed ever comes (SPEC §11.4).
            return (device, status);
        }

        // Usable once its first own-device sync brought main's audience (before that it can't post, SPEC §3.5 step 7).
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        string audience = new FolderLayout(device.Options.Folder, identity).FileInFeed(identity, FeedName.Main, "audience.json");
        await EventuallyAsync(() => Task.FromResult(File.Exists(audience)), ct);
        return (device, status);
    }

    /// <summary>The timings <paramref name="who"/>'s daemon starts with from now on (a restart picks them up).</summary>
    public void SetTimings(string who, DaemonTimings timings) => _timings[who] = timings;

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
    public async Task<RunningDaemon> StartAsync(string who, string? machine = null, bool headless = false)
    {
        string folder = Path.Combine(Root, who);
        DaemonOptions options = new(folder, Path.Combine(Root, "r"), RealNetwork ? TestHost.SidecarBinary() : "bitbook-net", Path.Combine(Root, $"{machine ?? who}.id"), FastKdf)
        {
            BindAddresses = RealNetwork ? ["127.0.0.1:0"] : [],
            Headless = headless,
        };
        string settings = Path.Combine(folder, "bitbook.toml");
        string port = Path.Combine(folder, ".local", "port");
        if (!KeepPorts && File.Exists(port))
        {
            File.Delete(port);
        }

        if (RealNetwork && !File.Exists(settings))
        {
            // Nothing leaves the machine: no relays, no DHT, no mDNS (invariant 7).
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(settings, SettingsFile.DefaultText
                .Replace("dht = true", "dht = false", StringComparison.Ordinal)
                .Replace("dht_publish = true", "dht_publish = false", StringComparison.Ordinal)
                .Replace("dht_public_bootstrap = true", "dht_public_bootstrap = false", StringComparison.Ordinal)
                .Replace("mdns = \"trusted\"", "mdns = \"off\"", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        }

        WebApplication app = DaemonHost.Build(options, services =>
        {
            if (!RealNetwork)
            {
                services.AddSingleton<INetworkFactory>(new InMemoryNetworkFactory(Network, folder));
            }

            services.AddSingleton(_timings.GetValueOrDefault(who, Fast));
            services.AddSingleton(Keyrings.TryGetValue(who, out IKeyring? keyring) ? keyring : new NoKeyring());
            if (ClockOffsets.TryGetValue(who, out TimeSpan offset))
            {
                services.AddSingleton<TimeProvider>(new OffsetClock(offset));
            }

            if (FreeBytes is long free)
            {
                services.AddSingleton<Daemon.Media.IDiskSpace>(new FixedSpace(free));
            }

            if (!Thumbnails)
            {
                // Most tests attach made-up bytes: running FFmpeg on each would only add load.
                services.AddSingleton<Daemon.Media.IThumbnails>(new NoThumbnails());
            }
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        RunningDaemon daemon = new(app);
        _daemons.Add(daemon);
        return daemon;
    }

    /// <summary>
    /// The audience of <c>main</c>, once the whole feed verifies: while the daemon writes, a file can be in place a moment
    /// before its batch.
    /// </summary>
    public static async Task<AudienceDocument> MainAudienceAsync(RunningDaemon daemon, Status status, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        LoadedFeed main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        for (int tries = 1; main.Problems.Count > 0 && tries < 50; tries++)
        {
            await Task.Delay(100, ct);
            main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        }

        Assert.Empty(main.Problems.Select(p => $"{p.Path}: {p.Reason}"));
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Main, "audience.json"), ct), out AudienceDocument? audience, out error), error);
        return audience;
    }

    /// <summary>
    /// The epoch of <c>main</c>, from its <c>audience.json</c> alone (replaced atomically, so always whole). Unlike
    /// <see cref="MainAudienceAsync"/> it doesn't verify the feed, so it's quick to ask again and again.
    /// </summary>
    public static long MainEpoch(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        string path = new FolderLayout(daemon.Options.Folder, identity).FileInFeed(identity, FeedName.Main, "audience.json");
        Assert.True(AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out string? error), error);
        return audience.Epoch;
    }

    public static Introduction Introduce(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out _));
        Assert.True(RecordReader.TryRead(File.ReadAllBytes(layout.FileInFeed(identity, FeedName.Main, "profile.md")), out CoreRecord? profile, out _));
        return new Introduction(devices, (ProfileRecord)profile);
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken ct, TimeSpan? within = null)
    {
        DateTime deadline = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(15));
        while (!await HoldsAsync(condition))
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition never became true");
            await Task.Delay(50, ct);
        }
    }

    /// <summary>The condition now; on Windows a file it reads can be in the middle of being replaced: not yet, then.</summary>
    private static async Task<bool> HoldsAsync(Func<Task<bool>> condition)
    {
        try
        {
            return await condition();
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return false;
        }
    }
}

/// <summary>A machine without an OS keyring.</summary>
internal sealed class NoKeyring : IKeyring
{
    public bool IsAvailable(out string? why)
    {
        why = "No OS keyring here.";
        return false;
    }

    public byte[]? Read(string name) => null;

    public bool Store(string name, ReadOnlySpan<byte> secret) => false;
}

/// <summary>An OS keyring in memory: what it holds can be taken away, as when a user locks or clears theirs.</summary>
internal sealed class MemoryKeyring : IKeyring
{
    public Dictionary<string, byte[]> Entries { get; } = new(StringComparer.Ordinal);

    public bool IsAvailable(out string? why)
    {
        why = null;
        return true;
    }

    public byte[]? Read(string name) => Entries.TryGetValue(name, out byte[]? secret) ? [.. secret] : null;

    public bool Store(string name, ReadOnlySpan<byte> secret)
    {
        Entries[name] = secret.ToArray();
        return true;
    }
}
