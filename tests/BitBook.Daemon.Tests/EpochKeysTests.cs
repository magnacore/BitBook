// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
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

    private static DeviceEntry Entry(IdentityKey owner, DeviceRole role)
    {
        using DeviceSecrets device = DeviceSecrets.Generate();
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(device.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(device.SigningSeed);
        KemKey kem = new(X25519.PublicKeyFromSecret(device.KemSecret));
        return new DeviceEntry("device", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, role, DateTimeOffset.UnixEpoch, DeviceClaim.Create(owner, endpoint, signing, kem), null);
    }
}
