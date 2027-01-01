// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.State;
using BitBook.Daemon.Encryption;

namespace BitBook.Daemon.Tests;

/// <summary>Who receives an epoch key (SPEC §12.2, TODO 5.1b): reading devices only.</summary>
public sealed class EpochKeysTests
{
    [Fact]
    public void OnlyNonRevokedFullAndNodeDevicesReceiveTheEpochKey()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.Generate();
        IdentityKey owner = new(identity.PublicKey);
        DeviceEntry full = Entry(owner, DeviceRole.Full);
        DeviceEntry node = Entry(owner, DeviceRole.Node);
        DeviceEntry storage = Entry(owner, DeviceRole.Storage);
        DeviceEntry revoked = Entry(owner, DeviceRole.Full) with { Revoked = new DeviceRevocation(DateTimeOffset.UnixEpoch, new Dictionary<Key32, long>()) };

        IReadOnlyList<KemKey> readers = EpochKeys.ReaderKems([full, node, storage, revoked, full]);

        // A storage device holds ciphertext only (THREAT_MODEL A8): it must never be able to open the key.
        Assert.Equal([.. new[] { full.Kem, node.Kem }.OrderBy(k => k.ToString(), StringComparer.Ordinal)], readers);
    }

    /// <summary>A friend can put any 32 bytes into their list as a device's KEM key (TODO 5.43).</summary>
    [Fact]
    public void AKeyNothingCanBeEncryptedToDoesntKeepTheOthersFromTheirs()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.Generate();
        IdentityKey owner = new(identity.PublicKey);
        DeviceEntry laptop = Entry(owner, DeviceRole.Full);
        byte[] one = new byte[32];
        one[0] = 1;
        IReadOnlyList<KemKey> readers = EpochKeys.ReaderKems([laptop, Entry(owner, DeviceRole.Full) with { Kem = new KemKey(new Key32(new byte[32])) }, Entry(owner, DeviceRole.Full) with { Kem = new KemKey(new Key32(one)) }]);
        Assert.Equal([laptop.Kem], readers);
        Assert.Single(EpochKeysDocument.Create("main", owner, 1, 1, new Key32(new byte[32]), readers, identity).Recipients);
    }

    [Fact]
    public void ARevokedDeviceThatHoldsTheKeyCallsForANewEpochAndOthersDont()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.Generate();
        IdentityKey owner = new(identity.PublicKey);
        DeviceEntry laptop = Entry(owner, DeviceRole.Full);
        DeviceEntry phone = Entry(owner, DeviceRole.Full);
        DeviceEntry storage = Entry(owner, DeviceRole.Storage);
        DeviceRevocation lost = new(DateTimeOffset.UnixEpoch, new Dictionary<Key32, long>());
        EpochKeysDocument keys = EpochKeysDocument.Create("main", owner, 1, 1, new Key32(new byte[32]), EpochKeys.ReaderKems([laptop, phone, storage]), identity);

        // The phone could open this epoch's key; revoked, it mustn't read what comes next (SPEC §12.1).
        Assert.True(EpochKeys.HoldsRevoked(keys, [laptop, phone with { Revoked = lost }, storage]));

        // Nothing revoked, or a revoked storage device that never had the key: the epoch stays.
        Assert.False(EpochKeys.HoldsRevoked(keys, [laptop, phone, storage]));
        Assert.False(EpochKeys.HoldsRevoked(keys, [laptop, phone, storage with { Revoked = lost }]));
    }

    private static DeviceEntry Entry(IdentityKey owner, DeviceRole role)
    {
        using DeviceSecrets device = DeviceSecrets.Generate();
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(device.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(device.SigningSeed);
        KemKey kem = new(X25519.PublicKeyFromSecret(device.KemSecret));
        return new DeviceEntry("device", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, role, DateTimeOffset.UnixEpoch, DeviceClaim.Create(owner, endpoint, signing, kem), null);
    }
}
