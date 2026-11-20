// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.State;

namespace BitBook.Daemon.Publishing;

/// <summary>
/// The first batches of a new identity, published while its keys are still in memory (Init): <c>devices.json</c>
/// (version 1, this device as the primary <c>full</c> device, signed by the identity key), <c>main</c>'s and
/// <c>self</c>'s <c>audience.json</c> with no members, and <c>profile.md</c> if a name was given (SPEC §3.2, §6.5,
/// §7.3). The identity key may go offline right after, so this is the only moment it can sign the list.
/// </summary>
public static class Genesis
{
    /// <summary>The longest device name kept, in UTF-8 bytes.</summary>
    public const int MaxDeviceNameBytes = 64;

    /// <summary>Publishes the first batches of <paramref name="identity"/>.</summary>
    public static async Task<DeviceList> PublishAsync(FeedWriter writer, PendingIdentity identity, string deviceName, string? profileName, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(identity);
        using Ed25519KeyPair endpointKey = Ed25519KeyPair.FromSeed(identity.Device.EndpointSeed);
        using Ed25519KeyPair signingKey = Ed25519KeyPair.FromSeed(identity.Device.SigningSeed);
        KemKey kem = new(X25519.PublicKeyFromSecret(identity.Device.KemSecret));
        EndpointKey endpoint = new(endpointKey.PublicKey);
        DeviceEntry device = new(
            DeviceName(deviceName), endpoint, new SigningKey(signingKey.PublicKey), kem, DeviceRole.Full, now,
            DeviceClaim.Create(identity.Identity, endpointKey, signingKey, kem), null);
        DeviceList devices = DeviceList.Create(identity.IdentityKeyPair, 1, endpoint, [], [device]);

        List<FileWrite> main =
        [
            new("devices.json", "state", devices.StoredBytes),
            new("audience.json", "state", Audience(FeedName.Main, identity.Identity, now, mesh: true, signingKey)),
        ];
        if (!string.IsNullOrWhiteSpace(profileName))
        {
            main.Add(new("profile.md", "profile", RecordWriter.Profile(new RecordHeader(Ulid.New(now), identity.Identity, now), 1, profileName.Trim(), null, string.Empty, signingKey)));
        }

        await writer.PublishAsync(identity.Identity, FeedName.Main, signingKey, main, cancellationToken).ConfigureAwait(false);
        await writer.PublishAsync(identity.Identity, FeedName.Self, signingKey, [new("audience.json", "state", Audience(FeedName.Self, identity.Identity, now, mesh: false, signingKey))], cancellationToken).ConfigureAwait(false);
        return devices;
    }

    /// <summary>The device's display name: trimmed and cut to 64 bytes of UTF-8 on a character boundary.</summary>
    public static string DeviceName(string? name)
    {
        string trimmed = string.IsNullOrWhiteSpace(name) ? "This computer" : name.Trim();
        while (Encoding.UTF8.GetByteCount(trimmed) > MaxDeviceNameBytes)
        {
            trimmed = trimmed[..^(char.IsLowSurrogate(trimmed[^1]) ? 2 : 1)];
        }

        return trimmed;
    }

    private static byte[] Audience(FeedName feed, IdentityKey owner, DateTimeOffset now, bool mesh, Ed25519KeyPair signer)
    {
        // main starts at epoch 1, so it can have epoch keys; self stays at 0, never mirrored (SPEC §7.3, 1.2).
        long epoch = feed.Kind == FeedKind.Main ? 1 : 0;
        return AudienceDocument.Create(feed.Name, owner, 1, now, [], mesh, epoch, new Key32(RandomNumberGenerator.GetBytes(Key32.Length)), signer).State.StoredBytes;
    }
}
