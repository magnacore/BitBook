// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Publishing;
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
        long epoch = MainEpoch(alice, a);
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
        long next = await NextEpochAsync(alice, a, epoch, ct);
        Assert.Equal(Kems(alice, a).ToHashSet(), Keys(alice, a, next)!.Recipients.Select(r => r.Kem).ToHashSet());
        Assert.NotEqual(key, Open(alice, a, a, next));
        EpochKeysDocument newer = Keys(alice, a, next)!;
        Assert.False(bob.App.Services.GetRequiredService<EpochKeys>().TryOpen(newer, out _));

        // The old epoch's keys stay as they were: Bob already had what was published then.
        Assert.Equal(key, Open(alice, a, a, epoch));
    }

    [Fact]
    public async Task RevokingADeviceThatHoldsTheKeyStartsANewEpochItCantOpen()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey a = IdentityKey.Parse(aliceStatus.Identity);
        IdentityKey b = IdentityKey.Parse(bobStatus.Identity);

        // Bob's phone holds the key of Alice's main; then Bob revokes it (lost).
        (RunningDaemon phone, Status phoneStatus) = await _world.PairAsync(bob, "bob-phone", "Bob's phone");
        long epoch = MainEpoch(alice, a);
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(phone, b, a, epoch, out _)), ct, TimeSpan.FromSeconds(60));
        await bob.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = phoneStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);

        // Alice's primary, once it has Bob's new list, starts a new epoch keyed without the phone.
        long afterBob = await NextEpochAsync(alice, a, epoch, ct);
        Assert.Equal(Kems(alice, a).Concat(Kems(bob, b)).ToHashSet(), Keys(alice, a, afterBob)!.Recipients.Select(r => r.Kem).ToHashSet());
        Assert.False(phone.App.Services.GetRequiredService<EpochKeys>().TryOpen(Keys(alice, a, afterBob)!, out _));
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(bob, b, a, afterBob, out _)), ct, TimeSpan.FromSeconds(60));

        // The same when Alice revokes one of her own devices.
        (RunningDaemon tablet, Status tabletStatus) = await _world.PairAsync(alice, "alice-tablet", "Alice's tablet");
        await World.EventuallyAsync(() => Task.FromResult(Keys(alice, a, afterBob) is { } k && Kems(tablet, a).All(m => k.Recipients.Any(r => r.Kem == m))), ct, TimeSpan.FromSeconds(60));
        await alice.Client.RevokeDeviceAsync(new RevokeDeviceRequest { Endpoint = tabletStatus.Endpoint, Passphrase = World.Passphrase }, cancellationToken: ct);
        long afterAlice = await NextEpochAsync(alice, a, afterBob, ct);
        Assert.False(tablet.App.Services.GetRequiredService<EpochKeys>().TryOpen(Keys(alice, a, afterAlice)!, out _));
        Assert.True(alice.App.Services.GetRequiredService<EpochKeys>().TryOpen(Keys(alice, a, afterAlice)!, out _));
    }

    [Fact]
    public async Task AFeedWrittenBeforeSpec12MovesFromEpochZeroToOneAndGetsItsKeys()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Alice's account as a version before SPEC 1.2 left it: main at epoch 0, which can have no keys. Made, never unlocked.
        RunningDaemon made = await _world.StartAsync("alice");
        IdentityKey a = IdentityKey.Parse((await made.Client.InitAsync(new InitRequest { Passphrase = World.Passphrase, Name = "Alice", DeviceName = "Laptop" }, cancellationToken: ct)).Identity);
        DaemonOptions options = made.Options;
        await _world.StopAsync(made);
        FolderLayout layout = new(options.Folder, a);
        string path = layout.FileInFeed(a, FeedName.Main, "audience.json");
        Assert.False(File.Exists(layout.FileInFeed(a, FeedName.Main, EpochKeys.PathOf(1))));
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, ct), out AudienceDocument? first, out string? error), error);
        Assert.True(new KeyStore(options).TryUnlock(World.Passphrase, out DeviceSecrets? secrets, out _));
        AudienceDocument old;
        using (secrets)
        using (Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets!.SigningSeed))
        using (FeedWriter writer = new(options.Folder, TimeProvider.System))
        {
            old = AudienceDocument.Create("main", a, first.State.Seq + 1, TimeProvider.System.GetUtcNow(), [], mesh: true, 0, first.TopicKey, signer);
            await writer.PublishAsync(a, FeedName.Main, signer, [new FileWrite("audience.json", "state", old.State.StoredBytes)], ct);
        }

        // Unlocked by this version, its primary moves the feed to epoch 1, with a new topic key and an epoch key it can open.
        RunningDaemon alice = await _world.StartAgainAsync("alice");
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(alice, a, a, 1, out _)), ct, TimeSpan.FromSeconds(60));
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, ct), out AudienceDocument? moved, out error), error);
        Assert.Equal((1L, old.State.Seq + 1), (moved.Epoch, moved.State.Seq));
        Assert.NotEqual(old.TopicKey, moved.TopicKey);
        Assert.Equal(Kems(alice, a).ToHashSet(), Keys(alice, a, 1)!.Recipients.Select(r => r.Kem).ToHashSet());

        // From here it's a feed like any other: Bob becomes a friend, and opens the same key. The epoch doesn't move again.
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob");
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        IdentityKey b = IdentityKey.Parse(bobStatus.Identity);
        Key32 key = Open(alice, a, a, 1);
        await World.EventuallyAsync(() => Task.FromResult(TryOpen(bob, b, a, 1, out Key32 bobs) && bobs == key), ct, TimeSpan.FromSeconds(60));
        Assert.Equal(1, MainEpoch(alice, a));
    }

    /// <summary>
    /// Waits for Alice's main to pass <paramref name="epoch"/> and its keys to be written; returns the new epoch. It reads
    /// <c>audience.json</c> alone: verifying the whole feed while the primary writes could see a file just before its batch.
    /// </summary>
    private static async Task<long> NextEpochAsync(RunningDaemon alice, IdentityKey a, long epoch, CancellationToken ct)
    {
        long next = 0;
        await World.EventuallyAsync(() => Task.FromResult((next = MainEpoch(alice, a)) > epoch), ct, TimeSpan.FromSeconds(60));
        await World.EventuallyAsync(() => Task.FromResult(Keys(alice, a, next) is not null), ct);
        return next;
    }

    /// <summary>The epoch in Alice's own <c>main</c> <c>audience.json</c> (replaced atomically, so always whole).</summary>
    private static long MainEpoch(RunningDaemon alice, IdentityKey a)
    {
        string path = new FolderLayout(alice.Options.Folder, a).FileInFeed(a, FeedName.Main, "audience.json");
        Assert.True(AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out string? error), error);
        return audience.Epoch;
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
