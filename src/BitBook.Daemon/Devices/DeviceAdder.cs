// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Daemon.Publishing;
using BitBook.Net;

namespace BitBook.Daemon.Devices;

/// <summary>
/// The existing device's side of pairing (SPEC §3.5): with the user's go-ahead after comparing the code, it asks the
/// new device for its claim (again while the new device's user hasn't confirmed yet), signs <c>devices.json</c> at
/// <c>seq + 1</c> with the identity key, delivers it in <c>DEVICE_PAIR</c>, and publishes it in <c>main</c> once the
/// new device acknowledged it. The identity key is opened for this only, and zeroed after.
/// </summary>
public sealed partial class DeviceAdder(KeyStore keys, FeedWriter writer, OwnDevices own, TimeProvider clock, ILogger<DeviceAdder> logger)
{
    /// <summary>How long one claim request may take: the new device holds it for <see cref="JoinSession.ClaimWait"/>.</summary>
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromSeconds(55);

    private static readonly TimeSpan PairTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(1);

    /// <summary>Adds the device that shows <paramref name="offer"/>. Returns its entry in the new list.</summary>
    /// <exception cref="DaemonRefusedException">A wrong passphrase, no identity key, an expired or refused offer, or an unreachable device.</exception>
    public async Task<DeviceEntry> AddAsync(
        INetworkTransport network, DeviceSecrets secrets, IdentityKey identity, PairOffer offer, DeviceRole role, string passphrase, bool transferIdentity, CancellationToken cancellationToken,
        IReadOnlyList<DeviceList>? rivals = null)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(offer);
        if (role == DeviceRole.Storage && transferIdentity)
        {
            // A storage device is semi-trusted (SPEC §12, THREAT_MODEL A8): it never holds the identity key.
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A storage device can't add devices: it never holds the identity key.");
        }

        MergedDeviceList current = own.ToSign(rivals ?? []);
        if (current.Devices.Any(d => d.Endpoint == offer.Endpoint || d.Signing == offer.Signing || d.Kem == offer.Kem))
        {
            throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, "That device is already in this account's device list.");
        }

        if (!keys.HoldsIdentityKey)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device doesn't hold the identity key, so it can't add devices. Use a device that can.");
        }

        // Argon2id is CPU-heavy: keep it off the request thread.
        byte[] seed = await Task.Run(() => keys.OpenIdentitySeed(passphrase ?? string.Empty), cancellationToken).ConfigureAwait(false)
            ?? throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
        Ed25519KeyPair? identityKey = null;
        try
        {
            identityKey = Ed25519KeyPair.FromSeed(seed);
            if (new IdentityKey(identityKey.PublicKey) != identity)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "identity.key.enc holds another identity's key.");
            }

            AddressHints hints = new(offer.Addresses, null);
            DeviceClaim claim = await ClaimAsync(network, identity, offer, hints, cancellationToken).ConfigureAwait(false);
            DeviceEntry entry = new(offer.Name, offer.Endpoint, offer.Signing, offer.Kem, role, DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds()), claim, null);
            DeviceList next = DeviceList.Create(identityKey, current.HighestSeq + 1, current.Primary, current.FormerPrimaries, [.. current.Devices, entry]);
            await DeliverAsync(network, new DevicePair(offer.Token, identity, next, role, transferIdentity ? seed : null), offer.Endpoint, hints, cancellationToken).ConfigureAwait(false);

            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", next.StoredBytes)], cancellationToken).ConfigureAwait(false);
            LogAdded(logger, offer.Name, offer.Endpoint, role);
            return entry;
        }
        finally
        {
            identityKey?.Dispose();
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>Asks for the claim until the new device's user decided, the offer expires, or the device can't be reached.</summary>
    private async Task<DeviceClaim> ClaimAsync(INetworkTransport network, IdentityKey identity, PairOffer offer, AddressHints hints, CancellationToken cancellationToken)
    {
        byte[] request = new DeviceClaimRequest(offer.Token, identity).ToBytes();
        while (true)
        {
            if (offer.IsExpired(clock.GetUtcNow()))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "The pairing code expired. Show a new one on the new device.");
            }

            JsonObject reply = await RequestAsync(network, offer.Endpoint, request, hints, ClaimTimeout, cancellationToken).ConfigureAwait(false);
            if (reply.GetString("type") == MessageTypes.DeviceClaim)
            {
                return DeviceClaimReply.TryRead(reply, out DeviceClaimReply? claim, out string? error) && claim.Claim.Verify(identity, offer.Endpoint, offer.Signing, offer.Kem)
                    ? claim.Claim
                    : throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The new device's claim isn't valid for its pairing code{(error is null ? "" : $": {error}")}.");
            }

            (string code, string text) = Message.ReadError(reply);
            if (code != ErrorCodes.NotAllowed)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The new device refused: {text}");
            }

            // Its user hasn't confirmed the code yet: ask again.
            await Task.Delay(RetryPause, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DeliverAsync(INetworkTransport network, DevicePair pair, EndpointKey to, AddressHints hints, CancellationToken cancellationToken)
    {
        JsonObject reply = await RequestAsync(network, to, pair.ToBytes(), hints, PairTimeout, cancellationToken).ConfigureAwait(false);
        if (reply.GetString("type") != MessageTypes.PairAck)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The new device refused the device list: {Message.ReadError(reply).Text}");
        }
    }

    private static async Task<JsonObject> RequestAsync(INetworkTransport network, EndpointKey to, byte[] message, AddressHints hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await network.RequestAsync(to, message, hints, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"The new device couldn't be reached ({e.Message}). Is it still showing its pairing code?");
        }

        return Message.TryParse(bytes, out JsonObject? reply, out _, out string? error)
            ? reply
            : throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The new device answered something unreadable: {error}");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Added the device {Name} ({Endpoint}) as {Role}.")]
    private static partial void LogAdded(ILogger logger, string name, EndpointKey endpoint, DeviceRole role);
}
