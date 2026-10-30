// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The same device keys running on two machines (SPEC §3.7, TODO 2.16f): a device that finds a batch of its own chain it
/// didn't write, through another own device or a friend, stops publishing, stays stopped across restarts, and re-keys.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class DuplicateDeviceTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AnotherOwnDeviceRevealsTheTwinAndTheDeviceReKeysByPairingAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon laptop, _) = await _world.PairAsync(desktop, "alice-laptop", "Laptop", canAddDevices: true);
        await TwinWritesAsync(desktop, laptop, ct);

        // The original starts again: the laptop holds a batch of its chain it never wrote.
        desktop = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(async () => (await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.DuplicateDevice, ct);
        Assert.Null(desktop.Core.Network);
        Assert.Contains("in use on another machine", (await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Problem, StringComparison.Ordinal);

        // It stays stopped across a restart: these keys never publish again.
        await _world.StopAsync(desktop);
        desktop = await _world.StartAsync("alice");
        Assert.Equal(DaemonState.DuplicateDevice, (await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
        await Assert.ThrowsAsync<RpcException>(async () => await desktop.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct));

        // Re-keyed: new keys, paired again by the laptop, history kept.
        RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await desktop.Client.ResolveDuplicateAsync(new ResolveDuplicateRequest { Passphrase = "not it" }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        Status pairing = await desktop.Client.ResolveDuplicateAsync(new ResolveDuplicateRequest { Passphrase = World.Passphrase, DeviceName = "Desktop, re-keyed" }, cancellationToken: ct);
        Assert.Equal(DaemonState.Pairing, pairing.State);
        Assert.NotEqual(aliceStatus.Endpoint, pairing.Endpoint);
        Task<AddDeviceResponse> adding = laptop.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
        await World.EventuallyAsync(async () => (await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing?.Code.Length > 0, ct);
        await desktop.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        await adding;
        await World.EventuallyAsync(async () => (await desktop.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);
        Assert.Equal(3, (await laptop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices.Count);
    }

    [Fact]
    public async Task AFriendsCopyRevealsTheTwin()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        await TwinWritesAsync(alice, bob, ct);

        alice = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(async () => (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.DuplicateDevice, ct);
        Assert.Null(alice.Core.Network);
    }

    /// <summary>
    /// The device stops; a copy of its folder runs on the same machine binding (a restored snapshot: nothing tells them
    /// apart at start) and posts, which <paramref name="witness"/> receives; then the copy stops.
    /// </summary>
    private async Task TwinWritesAsync(RunningDaemon device, RunningDaemon witness, CancellationToken ct)
    {
        await _world.StopAsync(device);
        string from = Path.Combine(_world.Root, "alice"), to = Path.Combine(_world.Root, "alice-twin");
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("daemon.lock", StringComparison.Ordinal)))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        RunningDaemon twin = await _world.StartAgainAsync("alice-twin", machine: "alice");
        Assert.Equal(DaemonState.Running, (await twin.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
        CreatePostResponse post = await twin.Client.CreatePostAsync(new CreatePostRequest { Body = "Written by the twin" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await witness.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        await _world.StopAsync(twin);
    }
}
