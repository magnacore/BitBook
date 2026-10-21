// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// A folder whose keys are bound to another computer (SPEC §3.7, TODO 2.16e): nothing runs until the user says whether
/// it was moved (the same device, rebound) or copied (a new device that pairs, the original's keys never used).
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class MoveOrCopyTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task AMovedFolderIsTheSameDeviceOnceTheUserSaysSo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, _) = await _world.BefriendAsync(ct);
        await _world.StopAsync(alice);

        // The same folder on another computer: unlocking stops before any network, and asks.
        alice = await _world.StartAsync("alice", machine: "other-computer");
        RpcException asks = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, asks.StatusCode);
        Assert.Equal(DaemonState.MovedOrCopied, (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
        Assert.Null(alice.Core.Network);

        RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.ResolveMoveOrCopyAsync(
            new ResolveMoveOrCopyRequest { Origin = FolderOrigin.Moved, Passphrase = "not it" }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        RpcException unsaid = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.ResolveMoveOrCopyAsync(
            new ResolveMoveOrCopyRequest { Passphrase = World.Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, unsaid.StatusCode);

        Status moved = await alice.Client.ResolveMoveOrCopyAsync(new ResolveMoveOrCopyRequest { Origin = FolderOrigin.Moved, Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Equal((DaemonState.Running, aliceStatus.Endpoint), (moved.State, moved.Endpoint));

        // Friends know it as before, and here it now unlocks directly.
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "From the new desk" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        await _world.StopAsync(alice);
        alice = await _world.StartAgainAsync("alice", machine: "other-computer");
        Assert.Equal(DaemonState.Running, (await alice.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
    }

    [Fact]
    public async Task ACopiedFolderPairsAsANewDeviceAndNeverUsesTheOriginalsKeys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse old = await desktop.Client.CreatePostAsync(new CreatePostRequest { Body = "Copied along" }, cancellationToken: ct);
        await desktop.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);

        // The whole folder, keys and all, copied to another computer while the original keeps running.
        CopyFolder(Path.Combine(_world.Root, "alice"), Path.Combine(_world.Root, "alice-copy"));
        RunningDaemon copy = await _world.StartAsync("alice-copy", machine: "second-computer");
        await Assert.ThrowsAsync<RpcException>(async () => await copy.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct));

        Status pairing = await copy.Client.ResolveMoveOrCopyAsync(
            new ResolveMoveOrCopyRequest { Origin = FolderOrigin.Copied, Passphrase = World.Passphrase, DeviceName = "Second computer" }, cancellationToken: ct);
        Assert.Equal(DaemonState.Pairing, pairing.State);
        Assert.NotEqual(aliceStatus.Endpoint, pairing.Endpoint);
        Assert.False(File.Exists(Path.Combine(copy.Options.Folder, "identity", "device-key.enc")));
        Assert.Single(Directory.GetDirectories(Path.Combine(copy.Options.Folder, ".local", "quarantine"), "copied-keys-*"));
        Assert.Empty((await copy.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct)).Invites);

        // The original adds it like any new device.
        Task<AddDeviceResponse> adding = desktop.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = pairing.Pairing.Uri, Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
        await World.EventuallyAsync(async () => (await copy.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Pairing?.Code.Length > 0, ct);
        await copy.Client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = true }, cancellationToken: ct);
        Assert.Equal("Second computer", (await adding).Device.Name);
        await World.EventuallyAsync(async () => (await copy.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);

        // It kept the copied history (not set aside as feeds without keys), and the two devices sync as own devices.
        Assert.Empty(Directory.GetDirectories(Path.Combine(copy.Options.Folder, ".local", "quarantine"), "feeds-without-keys-*"));
        await World.EventuallyAsync(async () => (await copy.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == old.Id), ct);
        CreatePostResponse fromCopy = await copy.Client.CreatePostAsync(new CreatePostRequest { Body = "From the copy" }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await desktop.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == fromCopy.Id), ct);
        DeviceListResponse devices = await desktop.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
        Assert.Equal(2, devices.Devices.Count);
        Assert.True(Assert.Single(devices.Devices, d => d.ThisDevice).Primary);
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!file.EndsWith("daemon.lock", StringComparison.Ordinal))
            {
                File.Copy(file, target);
            }
        }
    }
}
