// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Tests;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Epoch keys between real daemons (SPEC §12.1–§12.2, TODO 5.1b): the primary keeps <c>keys/&lt;epoch&gt;.json</c> for
/// each audience feed, every reader device (members' and own <c>full</c>/<c>node</c> devices, never <c>storage</c>) opens
/// the same key from its synced copy, a new device is added with the same key, and removing a member starts a new epoch
/// with a new key they can't open.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class EpochKeyFlowTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task EveryReaderDeviceOpensTheEpochKeyAndItFollowsDevicesAndMembers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey b = IdentityKey.Parse(bobStatus.Identity);

        // Alice's main is at epoch 1 or later, with keys for her laptop and Bob's, which both open to the same key.
        long epoch = (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch;
        Assert.True(epoch >= 1);
        await World.EventuallyAsync(() => Task.FromResult(Keys(alice, a, epoch) is { } k && k.Recipients.Select(r => r.Kem).ToHashSet().SetEquals(Kems(alice, a).Concat(Kems(bob, b)))), ct);
        Key32 key = Open(alice, a, a, epoch);
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(bob, b, a, epoch, out _)), ct, TimeSpan.FromSeconds(30));
        Assert.Equal(key, Open(bob, b, a, epoch));

        // The self feed and chat outboxes have no epoch keys: they're never mirrored.
        Assert.False(Directory.Exists(new FolderLayout(alice.Options.Folder, a).FileInFeed(a, FeedName.Self, "keys")));

        // Bob pairs a phone: Alice adds it with the same key (what's mirrored before it came stays readable).
        (RunningDaemon phone, _) = await _world.PairAsync(bob, "bob-phone", "Bob's phone");
        await World.EventuallyAsync(() => Task.FromResult(Keys(alice, a, epoch) is { } k && Kems(phone, b).All(m => k.Recipients.Any(r => r.Kem == m))), ct, TimeSpan.FromSeconds(60));
        Assert.Equal(key, Open(alice, a, a, epoch));
        Assert.True(Keys(alice, a, epoch)!.State.Seq >= 2);
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(phone, b, a, epoch, out Key32 phones) && phones == key), ct, TimeSpan.FromSeconds(60));

        // Alice removes Bob: a new epoch, keyed for her own devices only; Bob's devices can't open it.
        await alice.Client.RemoveFriendAsync(new FriendActionRequest { Identity = bobStatus.Identity }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch > epoch, ct);
        long next = (await World.MainAudienceAsync(alice, aliceStatus, ct)).Epoch;
        await World.EventuallyAsync(() => Task.FromResult(Keys(alice, a, next) is not null), ct);
        Assert.Equal(Kems(alice, a).ToHashSet(), Keys(alice, a, next)!.Recipients.Select(r => r.Kem).ToHashSet());
        Assert.NotEqual(key, Open(alice, a, a, next));
        EpochKeysDocument newer = Keys(alice, a, next)!;
        Assert.False(bob.App.Services.GetRequiredService<EpochKeys>().TryOpen(newer, out _));

        // The old epoch's keys stay as they were: Bob already had what was published then.
        Assert.Equal(key, Open(alice, a, a, epoch));
    }

    private static EpochKeysDocument? Keys(RunningDaemon holder, IdentityKey owner, long epoch)
    {
        IdentityKey self = IdentityKey.Parse(holder.Core.GetStatus().Identity);
        string path = new FolderLayout(holder.Options.Folder, self).FileInFeed(owner, FeedName.Main, EpochKeys.PathOf(epoch));
        return File.Exists(path) && EpochKeysDocument.TryParse(File.ReadAllBytes(path), out EpochKeysDocument? keys, out _) ? keys : null;
    }

    /// <summary>A person's reading devices' KEM keys, from their own <c>devices.json</c>.</summary>
    private static IEnumerable<KemKey> Kems(RunningDaemon daemon, IdentityKey identity)
    {
        Assert.True(FeedLoader.TryLoadDevices(new FolderLayout(daemon.Options.Folder, identity), identity, out DeviceList? devices, out string? error), error);
        return devices.Devices.Where(d => !d.IsRevoked && d.Role is Core.Devices.DeviceRole.Full or Core.Devices.DeviceRole.Node).Select(d => d.Kem);
    }

    private static bool TryOpen(RunningDaemon holder, IdentityKey holderIdentity, IdentityKey owner, long epoch, out Key32 key) =>
        holder.App.Services.GetRequiredService<EpochKeys>().TryGet(new FolderLayout(holder.Options.Folder, holderIdentity), owner, FeedName.Main, epoch, out key);

    private static Key32 Open(RunningDaemon holder, IdentityKey holderIdentity, IdentityKey owner, long epoch)
    {
        Assert.True(TryOpen(holder, holderIdentity, owner, epoch, out Key32 key));
        return key;
    }
}
