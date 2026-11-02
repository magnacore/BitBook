// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Devices;

/// <summary>
/// Changes the device list as an identity-key holder: makes another device the primary (SPEC §3.2.1), and revokes a
/// lost device (SPEC §3.2): an identity-key holder signs <c>devices.json</c> at <c>seq + 1</c> with the entry
/// revoked, its <c>last_seq</c> per feed being the last batch of its chain this device had received <b>before</b>
/// <c>lost_at</c>, by this device's own receive times (the batch files' write times), never by the lost device's claimed
/// times. A feed it never wrote in isn't listed, so no batch of it is valid there. Revoking the primary names this
/// device instead. Everything that follows (peers, grants, the index, friends) comes from publishing the list.
/// </summary>
public sealed partial class DeviceRevoker(DaemonOptions options, KeyStore keys, FeedWriter writer, OwnDevices own, TimeProvider clock, ILogger<DeviceRevoker> logger)
{
    /// <summary>Revokes <paramref name="target"/>. Returns its revoked entry.</summary>
    /// <exception cref="DaemonRefusedException">This device itself, an unknown or already revoked device, no identity key, or a wrong passphrase.</exception>
    public async Task<DeviceEntry> RevokeAsync(
        DeviceSecrets secrets, IdentityKey identity, EndpointKey self, EndpointKey target, DateTimeOffset? lostAt, string passphrase, CancellationToken cancellationToken,
        IReadOnlyList<DeviceList>? rivals = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (target == self)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A device can't revoke itself: revoke it from another device.");
        }

        MergedDeviceList current = own.ToSign(rivals ?? []);
        DeviceEntry entry = current.Devices.FirstOrDefault(d => d.Endpoint == target) ?? throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That device isn't in this account's device list.");
        if (entry.IsRevoked)
        {
            throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, "That device is already revoked.");
        }

        DeviceEntry me = current.Devices.FirstOrDefault(d => d.Endpoint == self) ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device isn't in its own device list.");
        if (target == current.Primary && me.Role is not (DeviceRole.Full or DeviceRole.Node))
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Revoking the primary needs a full or node device to become the primary.");
        }

        if (!keys.HoldsIdentityKey)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device doesn't hold the identity key, so it can't revoke devices. Use a device that can.");
        }

        byte[] seed = await Task.Run(() => keys.OpenIdentitySeed(passphrase ?? string.Empty), cancellationToken).ConfigureAwait(false)
            ?? throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
        try
        {
            using Ed25519KeyPair identityKey = Ed25519KeyPair.FromSeed(seed);
            if (new IdentityKey(identityKey.PublicKey) != identity)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "identity.key.enc holds another identity's key.");
            }

            DateTimeOffset now = clock.GetUtcNow();
            DateTimeOffset at = DateTimeOffset.FromUnixTimeSeconds((lostAt is DateTimeOffset l && l < now ? l : now).ToUnixTimeSeconds());
            DeviceRevocation revocation = new(at, LastSeqBefore(identity, entry.Signing, lostAt ?? now));
            DeviceEntry revoked = entry with { Revoked = revocation };
            bool newPrimary = target == current.Primary;
            List<EndpointKey> former = [.. current.FormerPrimaries];
            if (newPrimary && !former.Contains(target))
            {
                former.Add(target);
            }

            DeviceList next = DeviceList.Create(
                identityKey, current.HighestSeq + 1, newPrimary ? self : current.Primary, former, current.Devices.Select(d => d.Endpoint == target ? revoked : d));
            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", next.StoredBytes)], cancellationToken).ConfigureAwait(false);
            LogRevoked(logger, entry.Name, target, revocation.LastSeq.Count);
            return revoked;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Signs the merge of the own device list's versions at its <c>seq</c> (SPEC §3.2 convergence): everything any of
    /// them holds, at the next <c>seq</c>. Returns whether a new version was signed (not if they already agree).
    /// </summary>
    public async Task<bool> MergeAsync(DeviceSecrets secrets, IdentityKey identity, IReadOnlyList<DeviceList> rivals, string passphrase, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(rivals);
        DeviceList held = own.Current;
        MergedDeviceList merged = own.ToSign(rivals);
        if (DeviceListRules.Covers(held, merged))
        {
            return false;
        }

        if (!keys.HoldsIdentityKey)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device doesn't hold the identity key, so it can't merge the device lists. Use a device that can.");
        }

        byte[] seed = await Task.Run(() => keys.OpenIdentitySeed(passphrase ?? string.Empty), cancellationToken).ConfigureAwait(false)
            ?? throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
        try
        {
            using Ed25519KeyPair identityKey = Ed25519KeyPair.FromSeed(seed);
            if (new IdentityKey(identityKey.PublicKey) != identity)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "identity.key.enc holds another identity's key.");
            }

            DeviceList next = DeviceList.Create(identityKey, merged.HighestSeq + 1, merged.Primary, merged.FormerPrimaries, merged.Devices);
            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", next.StoredBytes)], cancellationToken).ConfigureAwait(false);
            LogMerged(logger, next.Seq, rivals.Count);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Makes <paramref name="target"/> the primary (SPEC §3.2.1 "make primary"): an identity-key holder signs
    /// <c>devices.json</c> at <c>seq + 1</c> naming it, the old primary appended to <c>former_primaries</c>. The new
    /// primary takes over the shared state when it sees the list (a new epoch for every audience, its <c>seq</c>
    /// continued); the old one stops writing it.
    /// </summary>
    public async Task<DeviceEntry> MakePrimaryAsync(
        DeviceSecrets secrets, IdentityKey identity, EndpointKey target, string passphrase, CancellationToken cancellationToken, IReadOnlyList<DeviceList>? rivals = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        MergedDeviceList current = own.ToSign(rivals ?? []);
        DeviceEntry entry = current.Devices.FirstOrDefault(d => d.Endpoint == target) ?? throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That device isn't in this account's device list.");
        if (entry.IsRevoked || entry.Role is not (DeviceRole.Full or DeviceRole.Node))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Only a full or node device that isn't revoked can be the primary.");
        }

        if (target == current.Primary)
        {
            throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, "That device is the primary already.");
        }

        if (!keys.HoldsIdentityKey)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device doesn't hold the identity key, so it can't change the primary. Use a device that can.");
        }

        byte[] seed = await Task.Run(() => keys.OpenIdentitySeed(passphrase ?? string.Empty), cancellationToken).ConfigureAwait(false)
            ?? throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
        try
        {
            using Ed25519KeyPair identityKey = Ed25519KeyPair.FromSeed(seed);
            List<EndpointKey> former = [.. current.FormerPrimaries];
            if (!former.Contains(current.Primary))
            {
                former.Add(current.Primary);
            }

            DeviceList next = DeviceList.Create(identityKey, current.HighestSeq + 1, target, former, current.Devices);
            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", next.StoredBytes)], cancellationToken).ConfigureAwait(false);
            LogPromoted(logger, entry.Name, target);
            return entry;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>
    /// Per own feed the lost device wrote in, the highest <c>seq</c> of its chain whose batch file this device wrote before
    /// <paramref name="before"/> (its receive time here), or 0 if none: from there on nothing of that chain is valid.
    /// </summary>
    private Dictionary<Key32, long> LastSeqBefore(IdentityKey identity, SigningKey device, DateTimeOffset before)
    {
        FolderLayout layout = new(options.Folder, identity);
        IReadOnlyDictionary<(Key32 Feed, SigningKey Signer, long Seq), DateTimeOffset> received = ReceiptLog.Read(options.Folder);
        Dictionary<Key32, long> lastSeq = [];
        foreach (FeedName feed in FolderFeeds.Own(layout))
        {
            string batches = Path.Combine(layout.ManifestDirectory(identity, feed, device), "batches");
            if (!Directory.Exists(batches))
            {
                continue;
            }

            long last = 0;
            foreach (string file in Directory.EnumerateFiles(batches, "*.json"))
            {
                // When this device received it: from the receipt log, else (a batch from before the log) the file's date.
                if (long.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
                    && (received.TryGetValue((feed.FeedId(identity), device, seq), out DateTimeOffset at) ? at : new DateTimeOffset(File.GetLastWriteTimeUtc(file))) <= before
                    && seq > last)
                {
                    last = seq;
                }
            }

            lastSeq[feed.FeedId(identity)] = last;
        }

        return lastSeq;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Merged the device list into version {Seq} ({Rivals} other versions).")]
    private static partial void LogMerged(ILogger logger, long seq, int rivals);

    [LoggerMessage(Level = LogLevel.Information, Message = "Made {Name} ({Endpoint}) the primary.")]
    private static partial void LogPromoted(ILogger logger, string name, EndpointKey endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revoked the device {Name} ({Endpoint}); its chains stay valid in {Feeds} feeds up to what was received before it was lost.")]
    private static partial void LogRevoked(ILogger logger, string name, EndpointKey endpoint, int feeds);
}
