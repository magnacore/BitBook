// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Tests;
using Grpc.Core;

namespace BitBook.Integration.Tests;

/// <summary>
/// Headless nodes (TODO 4.10, SPEC §3.4): an always-on device that unlocks by itself (its device key in a 0600 file, or
/// in the OS keyring), never with the identity key, and goes back to a passphrase when told.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HeadlessNodeTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private static SetSettingRequest Mode(string mode) => new() { Key = "unlock.mode", Value = new SettingValue { Text = mode } };

    [Fact]
    public async Task ANodeUnlocksByItselfFromAFileOrTheKeyringAndBackToAPassphrase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon desktop, _) = await _world.PersonAsync("ann", "Ann");
        (RunningDaemon node, _) = await _world.PairAsync(desktop, "node", "Home server", role: DeviceRole.Node);
        string keyFile = Path.Combine(node.Options.Folder, "identity", "device-key.enc");

        // The desktop holds the identity key: an unattended device mustn't (SPEC §3.4).
        RpcException holdsIdentity = await Assert.ThrowsAsync<RpcException>(async () => await desktop.Client.SetSettingAsync(Mode("plaintext"), cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, holdsIdentity.StatusCode);
        Assert.Contains("identity key", holdsIdentity.Status.Detail, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(node.Options.Folder, "identity", "identity.key.enc")));

        // No keyring on this machine: refused before it's saved.
        Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(async () => await node.Client.SetSettingAsync(Mode("keyring"), cancellationToken: ct))).StatusCode);

        // Plaintext: the next unlock rewrites the key file without encryption (0600), and from then on it starts unlocked.
        Assert.False((await node.Client.SetSettingAsync(Mode("plaintext"), cancellationToken: ct)).AppliesNow);
        await node.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await node.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);
        Assert.Contains("\"alg\":\"none\"", await File.ReadAllTextAsync(keyFile, ct), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        }

        node = await RestartHeadlessAsync(node, ct);

        // The keyring: a random key there wraps the device key; without the keyring's entry, it stays locked.
        MemoryKeyring keyring = new();
        _world.Keyrings["node"] = keyring;
        node = await RestartHeadlessAsync(node, ct);
        await node.Client.SetSettingAsync(Mode("keyring"), cancellationToken: ct);
        await node.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        await node.Client.UnlockAsync(new UnlockRequest(), cancellationToken: ct);
        Assert.Contains("\"alg\":\"keyring\"", await File.ReadAllTextAsync(keyFile, ct), StringComparison.Ordinal);
        KeyValuePair<string, byte[]> entry = Assert.Single(keyring.Entries);
        Assert.StartsWith("bitbook-device-key-", entry.Key, StringComparison.Ordinal);
        node = await RestartHeadlessAsync(node, ct);

        keyring.Entries.Clear();
        await _world.StopAsync(node);
        node = await _world.StartAsync("node", headless: true);
        Assert.Equal(DaemonState.Locked, (await node.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
        RpcException noKey = await Assert.ThrowsAsync<RpcException>(async () => await node.Client.UnlockAsync(new UnlockRequest(), cancellationToken: ct));
        Assert.Contains("keyring", noKey.Status.Detail, StringComparison.Ordinal);

        // Back to a passphrase: the passphrase given at the next unlock protects the key again.
        keyring.Entries[entry.Key] = entry.Value;
        await node.Client.SetSettingAsync(Mode("passphrase"), cancellationToken: ct);
        await node.Client.UnlockAsync(new UnlockRequest { Passphrase = "the node's new passphrase" }, cancellationToken: ct);
        Assert.Contains("\"alg\":\"argon2id\"", await File.ReadAllTextAsync(keyFile, ct), StringComparison.Ordinal);
        await node.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () => await node.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct))).StatusCode);
        await node.Client.UnlockAsync(new UnlockRequest { Passphrase = "the node's new passphrase" }, cancellationToken: ct);

        // Headless with a passphrase-protected key: it waits, locked, for `bitbook unlock`.
        await _world.StopAsync(node);
        node = await _world.StartAsync("node", headless: true);
        Assert.Equal(DaemonState.Locked, (await node.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);
    }

    private async Task<RunningDaemon> RestartHeadlessAsync(RunningDaemon node, CancellationToken ct)
    {
        await _world.StopAsync(node);
        RunningDaemon started = await _world.StartAsync("node", headless: true);
        await World.EventuallyAsync(async () => (await started.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.Running, ct);
        return started;
    }
}
