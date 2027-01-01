// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Tests;
using Grpc.Core;
using DeviceRole = BitBook.Contracts.Daemon.V1.DeviceRole;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Pairing a new device into an account (SPEC §3.5, TODO 2.16a), with real daemons on one in-memory network: the
/// codes both screens show, the new device's confirmation, the signed device list on both devices and at a friend's.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class PairingFlowTests : IAsyncLifetime
{
    private const string LaptopPassphrase = "the laptop's own passphrase";
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ALaptopJoinsAfterBothCodesWereComparedAndEveryoneLearnsAboutIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        RunningDaemon laptop = await _world.StartAsync("alice-laptop");
        Status pairing = await laptop.Client.StartJoinAsync(new StartJoinRequest { Passphrase = LaptopPassphrase, DeviceName = "Work laptop" }, cancellationToken: ct);
        Assert.Equal(DaemonState.Pairing, pairing.State);
        Assert.StartsWith("bitbook:pair?d=", pairing.Pairing.Uri, StringComparison.Ordinal);
        Assert.Empty(pairing.Pairing.Code);

        DevicePreview preview = await alice.Client.PreviewDeviceAsync(new PreviewDeviceRequest { PairingUri = pairing.Pairing.Uri }, cancellationToken: ct);
        Assert.Equal(("Work laptop", pairing.Endpoint), (preview.Name, preview.Endpoint));

        // Alice compared nothing yet on the laptop: AddDevice waits for the laptop's user.
        Task<AddDeviceResponse> adding = alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
        Status scanned = await WaitForCodeAsync(laptop, ct);
        Assert.Equal((aliceStatus.Identity, preview.Code), (scanned.Pairing.Identity, scanned.Pairing.Code));
        Assert.False(adding.IsCompleted);

        await laptop.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        DeviceInfo added = (await adding).Device;
        Assert.Equal((DeviceRole.Full, "Work laptop", false), (added.Role, added.Name, added.ThisDevice));

        await World.EventuallyAsync(async () => (await laptop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);
        Status joined = await laptop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        Assert.Equal((aliceStatus.Identity, pairing.Endpoint), (joined.Identity, joined.Endpoint));

        // Both devices hold the same list, version 2, with the laptop.
        foreach ((RunningDaemon device, string self) in new[] { (alice, aliceStatus.Endpoint), (laptop, pairing.Endpoint) })
        {
            DeviceListResponse list = await device.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
            Assert.Equal(2UL, list.Seq);
            Assert.Equal([aliceStatus.Endpoint, pairing.Endpoint], list.Devices.Select(d => d.Endpoint));
            Assert.Equal(self, Assert.Single(list.Devices, d => d.ThisDevice).Endpoint);
            Assert.True(list.Devices[0].Primary);
        }

        // Bob, Alice's friend, gets the new list through Alice's feed.
        IdentityKey aliceIdentity = IdentityKey.Parse(aliceStatus.Identity);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(
            Core.Feeds.FeedLoader.TryLoadDevices(new FolderLayout(bob.Options.Folder, bob.Core.GetStatus().Identity is { } b ? IdentityKey.Parse(b) : default), aliceIdentity, out DeviceList? held, out _)
            && held.Seq == 2), ct);

        // The laptop didn't get the identity key (the default), so it can't add devices, and its keys open with its own passphrase.
        Assert.False(File.Exists(Path.Combine(laptop.Options.Folder, "identity", "identity.key.enc")));
        RpcException cannotAdd = await Assert.ThrowsAsync<RpcException>(async () => await laptop.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = LaptopPassphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.AlreadyExists, cannotAdd.StatusCode); // it's in the list already, which is checked first
        laptop = await _world.RestartAsync(laptop, "alice-laptop", LaptopPassphrase);
        Assert.Equal(DaemonState.Running, (await laptop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
    }

    [Fact]
    public async Task ANodeCanBeGivenTheIdentityKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        RunningDaemon node = await _world.StartAsync("alice-node");
        Status pairing = await node.Client.StartJoinAsync(new StartJoinRequest { Passphrase = LaptopPassphrase, DeviceName = "Pi" }, cancellationToken: ct);
        Task<AddDeviceResponse> adding = alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase, Role = DeviceRole.Node, CanAddDevices = true }, cancellationToken: ct).ResponseAsync;
        await WaitForCodeAsync(node, ct);
        await node.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        Assert.Equal(DeviceRole.Node, (await adding).Device.Role);

        await World.EventuallyAsync(async () => (await node.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);
        Assert.True(File.Exists(Path.Combine(node.Options.Folder, "identity", "identity.key.enc")));
        DeviceListResponse list = await node.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
        Assert.Equal(DeviceRole.Node, Assert.Single(list.Devices, d => d.ThisDevice).Role);

        // The node's passphrase opens the identity key there.
        node = await _world.RestartAsync(node, "alice-node", LaptopPassphrase);
        Assert.Equal(aliceStatus.Identity, (await node.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Identity);
    }

    [Fact]
    public async Task CodesThatDontMatchWithdrawThePairingCodeAndNothingIsWritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        RunningDaemon laptop = await _world.StartAsync("alice-laptop");
        Status pairing = await laptop.Client.StartJoinAsync(new StartJoinRequest { Passphrase = LaptopPassphrase }, cancellationToken: ct);
        Task<AddDeviceResponse> adding = alice.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
        await WaitForCodeAsync(laptop, ct);

        Status refused = await laptop.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = false }, cancellationToken: ct);
        Assert.Equal(DaemonState.NoIdentity, refused.State);
        RpcException failed = await Assert.ThrowsAsync<RpcException>(() => adding);
        Assert.Contains(failed.StatusCode, new[] { StatusCode.FailedPrecondition, StatusCode.Unavailable });

        Assert.False(Directory.Exists(Path.Combine(laptop.Options.Folder, "identity")));
        Assert.Equal(1UL, (await alice.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Seq);
    }

    [Fact]
    public async Task APhotographedPairingCodeShowsTheImpostorsAccountAndTheRealOneCantUseIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon mallory, Status malloryStatus) = await _world.PersonAsync("mallory", "Mallory");
        RunningDaemon laptop = await _world.StartAsync("alice-laptop");
        Status pairing = await laptop.Client.StartJoinAsync(new StartJoinRequest { Passphrase = LaptopPassphrase }, cancellationToken: ct);

        // Mallory scans first: the laptop shows Mallory's account and a code Alice's screen doesn't show.
        Task<AddDeviceResponse> stealing = mallory.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
        Status scanned = await WaitForCodeAsync(laptop, ct);
        Assert.Equal(malloryStatus.Identity, scanned.Pairing.Identity);
        DevicePreview alicePreview = await alice.Client.PreviewDeviceAsync(new PreviewDeviceRequest { PairingUri = pairing.Pairing.Uri }, cancellationToken: ct);
        Assert.NotEqual(alicePreview.Code, scanned.Pairing.Code);

        RpcException taken = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, taken.StatusCode);

        await laptop.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = false }, cancellationToken: ct);
        await Assert.ThrowsAsync<RpcException>(() => stealing);
        Assert.Equal(1UL, (await mallory.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Seq);
    }

    [Fact]
    public async Task AWrongPassphraseOrAStorageRoleIsRefusedBeforeAnythingIsSent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        RunningDaemon laptop = await _world.StartAsync("alice-laptop");
        Status pairing = await laptop.Client.StartJoinAsync(new StartJoinRequest { Passphrase = LaptopPassphrase }, cancellationToken: ct);

        RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = "not it" }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        // A storage device may be paired (TODO 5.1d), but never given the identity key.
        RpcException storage = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase, Role = DeviceRole.Storage, CanAddDevices = true }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, storage.StatusCode);
        RpcException garbage = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.PreviewDeviceAsync(
            new PreviewDeviceRequest { PairingUri = "bitbook:invite?d=x" }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, garbage.StatusCode);
        Assert.Empty((await laptop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing.Code);

        // Cancelling goes back to no identity.
        Assert.Equal(DaemonState.NoIdentity, (await laptop.Client.CancelJoinAsync(new CancelJoinRequest(), cancellationToken: ct)).State);
        RpcException tooLate = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.AddDeviceAsync(
            new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.Unavailable, tooLate.StatusCode);
    }

    private static async Task<Status> WaitForCodeAsync(RunningDaemon device, CancellationToken ct)
    {
        Status status = new();
        await World.EventuallyAsync(async () => (status = await device.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing?.Code.Length > 0, ct);
        return status;
    }

    [Fact]
    public async Task TwoDevicesThatAddDevicesApartAreWarnedAndMergeTheirLists()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, RunningDaemon laptop, Status phone, Status tablet) = await AddDevicesApartAsync(ct);

        DeviceListResponse merged = await desktop.Client.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Equal(4UL, merged.Seq);
        Assert.Contains(merged.Devices, d => d.Endpoint == phone.Endpoint);
        Assert.Contains(merged.Devices, d => d.Endpoint == tablet.Endpoint);
        await World.EventuallyAsync(async () => (await laptop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Seq == 4UL, ct);

        // Agreeing lists need nothing more.
        Assert.Equal(4UL, (await desktop.Client.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = World.Passphrase }, cancellationToken: ct)).Seq);
    }

    /// <summary>
    /// The user comes to the warning later: every device took the winning list long ago, and some were switched off. The
    /// other list is in nobody's feed any more, only where the warning put it (TODO 5.39: the merge said it worked, and a
    /// device was missing for good).
    /// </summary>
    [Fact]
    public async Task ListsAreMergedLongAfterTheOtherOneIsGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, RunningDaemon laptop, Status phone, Status tablet) = await AddDevicesApartAsync(ct);
        await World.EventuallyAsync(
            async () =>
            {
                await laptop.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return ListOf(laptop).AsSpan().SequenceEqual(ListOf(desktop));
            },
            ct);
        foreach (RunningDaemon device in _world.Daemons.ToList())
        {
            await _world.StopAsync(device);
        }

        // Signed without it, as BitBook did before: the set-aside list is then older than the current one.
        string aside = Path.Combine(desktop.Options.Folder, ".local", "quarantine", "sync");
        Directory.Move(aside, aside + "-away");
        desktop = await _world.StartAgainAsync("alice");
        (_, Status watch) = await _world.PairAsync(desktop, "alice-watch", "Watch");
        Assert.Equal((4UL, 4), await CountAsync(desktop, ct));
        await _world.StopAsync(desktop);
        Directory.Move(aside + "-away", aside);

        desktop = await _world.StartAgainAsync("alice");
        DeviceListResponse merged = await desktop.Client.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Equal(5UL, merged.Seq);
        Assert.Superset(new HashSet<string> { phone.Endpoint, tablet.Endpoint, watch.Endpoint }, merged.Devices.Select(d => d.Endpoint).ToHashSet());

        // Once: the set-aside list has nothing more to give.
        await desktop.Client.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Equal((5UL, 5), await CountAsync(desktop, ct));
    }

    /// <summary>
    /// SPEC §3.2 convergence: the desktop and the laptop (both hold the identity key) each add a device while they can't
    /// reach each other, so both sign version 3. Once they meet, the tie-break hides one new device, and both warn.
    /// </summary>
    private async Task<(RunningDaemon Desktop, RunningDaemon Laptop, Status Phone, Status Tablet)> AddDevicesApartAsync(CancellationToken ct)
    {
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, Status laptopStatus) = await _world.PairAsync(desktop, "alice-laptop", "Laptop", canAddDevices: true);
        _world.Network.Separate(EndpointKey.Parse(aliceStatus.Endpoint), EndpointKey.Parse(laptopStatus.Endpoint));
        (_, Status phone) = await _world.PairAsync(desktop, "alice-phone", "Phone");
        (_, Status tablet) = await _world.PairAsync(laptop, "alice-tablet", "Tablet");
        Assert.Equal((3UL, 3), await CountAsync(desktop, ct));
        Assert.Equal((3UL, 3), await CountAsync(laptop, ct));

        _world.Network.Rejoin(EndpointKey.Parse(aliceStatus.Endpoint), EndpointKey.Parse(laptopStatus.Endpoint));
        string warnings = Path.Combine(desktop.Options.Folder, ".local", "quarantine", "sync", aliceStatus.Identity, "main");
        await World.EventuallyAsync(async () =>
        {
            await desktop.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
            return Directory.Exists(warnings) && Directory.EnumerateDirectories(warnings, "devicesdiverged-*").Any();
        }, ct);
        return (desktop, laptop, phone, tablet);
    }

    private static async Task<(ulong Seq, int Devices)> CountAsync(RunningDaemon device, CancellationToken ct)
    {
        DeviceListResponse list = await device.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
        return (list.Seq, list.Devices.Count);
    }

    private static byte[] ListOf(RunningDaemon device) => File.ReadAllBytes(Path.Combine(device.Options.Folder, "feeds", "main", "devices.json"));
}
