// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using Microsoft.Extensions.DependencyInjection;
using DeviceRole = BitBook.Contracts.Daemon.V1.DeviceRole;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// A storage device follows its owner's device list (SPEC §3.2, §12.4, TODO 5.44), which it only ever sees in the mirrors:
/// it once kept the list it was paired with for good.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class StorageDeviceListTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ADevicePairedLaterIsLetInAndARevokedOneIsNot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, Status status) = await _world.PersonAsync("alice", "Alice");
        IdentityKey a = IdentityKey.Parse(status.Identity);
        (RunningDaemon storage, Status storageStatus) = await _world.PairAsync(laptop, "alice-store", "Home storage", role: DeviceRole.Storage);
        EndpointKey storageEndpoint = EndpointKey.Parse(storageStatus.Endpoint);
        (RunningDaemon desktop, Status desktopStatus) = await _world.PairAsync(laptop, "alice-desktop", "Desktop");
        EndpointKey desktopEndpoint = EndpointKey.Parse(desktopStatus.Endpoint);

        await ListedAsync(storage, d => d.FindByEndpoint(desktopEndpoint) is { IsRevoked: false }, ct);
        await World.EventuallyAsync(() => MirrorsAnsweredAsync(desktop, storageEndpoint, a, ct), ct, TimeSpan.FromSeconds(30));

        await laptop.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await ListedAsync(storage, d => d.FindByEndpoint(desktopEndpoint) is { IsRevoked: true }, ct);
        await World.EventuallyAsync(async () => !await MirrorsAnsweredAsync(desktop, storageEndpoint, a, ct), ct, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ANewPrimarysMirrorsAreTaken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, Status status) = await _world.PersonAsync("alice", "Alice");
        IdentityKey a = IdentityKey.Parse(status.Identity);
        (RunningDaemon desktop, Status desktopStatus) = await _world.PairAsync(laptop, "alice-desktop", "Desktop");
        (RunningDaemon storage, _) = await _world.PairAsync(laptop, "alice-store", "Home storage", role: DeviceRole.Storage);
        long epoch = World.MainEpoch(laptop, status);
        await laptop.Client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = desktopStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        await World.EventuallyAsync(() => Task.FromResult(World.MainEpoch(desktop, status) == epoch + 1), ct, TimeSpan.FromSeconds(30));
        await _world.StopAsync(laptop);

        string mirror = new FolderLayout(storage.Options.Folder, a).FeedDirectory(a, Mirrors.MirrorOf(FeedName.Main, epoch + 1));
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return Directory.Exists(Path.Combine(mirror, "index")) && Directory.EnumerateFiles(Path.Combine(mirror, "index")).Any();
            },
            ct, TimeSpan.FromSeconds(60));
        Assert.Equal(EndpointKey.Parse(desktopStatus.Endpoint), storage.App.Services.GetRequiredService<OwnDevices>().Current.Primary);
    }

    private static async Task ListedAsync(RunningDaemon storage, Func<DeviceList, bool> holds, CancellationToken ct)
    {
        StorageNode node = storage.App.Services.GetRequiredService<StorageNode>();
        await World.EventuallyAsync(
            async () =>
            {
                await node.FetchNowAsync(ct);
                return holds(storage.App.Services.GetRequiredService<OwnDevices>().Current);
            },
            ct, TimeSpan.FromSeconds(60));
    }

    private static async Task<bool> MirrorsAnsweredAsync(RunningDaemon who, EndpointKey storage, IdentityKey a, CancellationToken ct)
    {
        try
        {
            byte[] answer = await who.Core.Network!.RequestAsync(storage, new HeadsQuery(a, null).ToBytes(), null, TimeSpan.FromSeconds(5), ct);
            return Message.TryParse(answer, out JsonObject? message, out _, out _) && HeadsReply.TryRead(message, a, out HeadsReply? reply, out _) && reply.Feeds.Any(f => f.Name.Kind == FeedKind.Mirror);
        }
        catch (Net.NetworkException)
        {
            return false;
        }
    }
}
