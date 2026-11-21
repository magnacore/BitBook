// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// Epoch keys (SPEC §12.1–§12.2, TODO 5.1b). The primary keeps one <c>keys/&lt;epoch&gt;.json</c> per audience feed
/// (<c>main</c>, <c>aud-*</c>) for its current epoch: a random epoch key wrapped with HPKE for every reader device (each
/// member's non-revoked <c>full</c> and <c>node</c> devices, and the owner's own). A new device of a member or of the
/// owner gets an entry in the next <c>seq</c>, with the same key; a new epoch gets a new key. Any device that's a
/// recipient opens the key with its KEM secret. <c>storage</c> devices are never recipients: they hold ciphertext only
/// (SPEC §12, THREAT_MODEL A8).
/// </summary>
/// <param name="writer">The single writer.</param>
/// <param name="contacts">Friends' device lists.</param>
/// <param name="logger">The log.</param>
public sealed partial class EpochKeys(FeedWriter writer, ContactStore contacts, ILogger<EpochKeys> logger) : IDisposable
{
    private readonly Lock _gate = new();
    private byte[]? _kemSecret;

    /// <summary>This device's KEM secret while unlocked (a copy, zeroed by <see cref="Stop"/>).</summary>
    public void Start(DeviceSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        lock (_gate)
        {
            Clear();
            _kemSecret = secrets.KemSecret.ToArray();
        }
    }

    /// <summary>Forgets the KEM secret (lock).</summary>
    public void Stop()
    {
        lock (_gate)
        {
            Clear();
        }
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    /// <summary>The path of an epoch's keys in its feed.</summary>
    public static string PathOf(long epoch) => "keys/" + epoch.ToString(CultureInfo.InvariantCulture) + ".json";

    /// <summary>
    /// The devices that read an audience feed: every member's non-revoked <c>full</c> and <c>node</c> devices (as their
    /// held device lists say) and the owner's own. A member whose device list isn't held yet is added when it arrives.
    /// </summary>
    public IReadOnlyList<KemKey> Recipients(DeviceList own, IEnumerable<IdentityKey> members)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(members);
        IEnumerable<DeviceEntry> devices = own.Devices;
        foreach (IdentityKey member in members)
        {
            if (contacts.Get(member) is { } contact)
            {
                devices = devices.Concat(contact.Devices.Devices);
            }
        }

        return ReaderKems(devices);
    }

    /// <summary>The KEM keys that receive an epoch key: non-revoked <c>full</c> and <c>node</c> devices, sorted, once each.</summary>
    internal static IReadOnlyList<KemKey> ReaderKems(IEnumerable<DeviceEntry> devices) =>
        [.. devices.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Kem).Distinct().OrderBy(k => k.ToString(), StringComparer.Ordinal)];

    /// <summary>
    /// The primary's part (SPEC §3.2.1): brings every audience feed's current-epoch keys in line with its readers. Feeds
    /// at epoch 0 have none (they aren't mirrored, SPEC §7.3). Returns the feeds whose keys were written.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReconcileAsync(FolderLayout layout, IdentityKey owner, DeviceList own, IEnumerable<FeedName> feeds, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feeds);
        ArgumentNullException.ThrowIfNull(signer);
        List<string> written = [];
        foreach (FeedName feed in feeds.Where(f => f.Kind is FeedKind.Main or FeedKind.Audience))
        {
            string audiencePath = layout.FileInFeed(owner, feed, "audience.json");
            if (!File.Exists(audiencePath) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(audiencePath, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _)
                || audience.Epoch < 1)
            {
                continue;
            }

            IReadOnlyList<KemKey> recipients = Recipients(own, audience.Members);
            EpochKeysDocument? held = Read(layout, owner, feed, audience.Epoch);
            if (held is not null && held.Recipients.Select(r => r.Kem).SequenceEqual(recipients))
            {
                continue;
            }

            // The same key for the same epoch: a new reader device must read what was mirrored before it came.
            Key32 epochKey;
            if (held is null)
            {
                epochKey = new Key32(RandomNumberGenerator.GetBytes(Key32.Length));
            }
            else if (!TryOpen(held, out epochKey))
            {
                LogCantOpen(logger, feed.Name, audience.Epoch);
                continue;
            }

            EpochKeysDocument next = EpochKeysDocument.Create(feed.Name, owner, audience.Epoch, (held?.State.Seq ?? 0) + 1, epochKey, recipients, signer);
            await writer.PublishAsync(owner, feed, signer, [new FileWrite(PathOf(audience.Epoch), "state", next.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
            written.Add(feed.Name);
        }

        return written;
    }

    /// <summary>
    /// The epoch key of <paramref name="owner"/>'s <paramref name="feed"/> at <paramref name="epoch"/>, from the copy of
    /// its keys held here, if this device is a recipient. False while locked.
    /// </summary>
    public bool TryGet(FolderLayout layout, IdentityKey owner, FeedName feed, long epoch, out Key32 epochKey)
    {
        ArgumentNullException.ThrowIfNull(layout);
        epochKey = default;
        return Read(layout, owner, feed, epoch) is { } keys && TryOpen(keys, out epochKey);
    }

    private static EpochKeysDocument? Read(FolderLayout layout, IdentityKey owner, FeedName feed, long epoch)
    {
        string path = layout.FileInFeed(owner, feed, PathOf(epoch));
        return File.Exists(path) && EpochKeysDocument.TryParse(File.ReadAllBytes(path), out EpochKeysDocument? keys, out _)
            && keys.Feed == feed.Name && keys.Owner == owner && keys.Epoch == epoch ? keys : null;
    }

    /// <summary>Opens <paramref name="keys"/> with this device's KEM secret (false if it isn't a recipient, or while locked).</summary>
    internal bool TryOpen(EpochKeysDocument keys, out Key32 epochKey)
    {
        lock (_gate)
        {
            epochKey = default;
            return _kemSecret is not null && keys.TryOpen(_kemSecret, out epochKey);
        }
    }

    private void Clear()
    {
        if (_kemSecret is not null)
        {
            CryptographicOperations.ZeroMemory(_kemSecret);
            _kemSecret = null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The epoch {Epoch} keys of {Feed} don't open with this device's key: left as they are.")]
    private static partial void LogCantOpen(ILogger logger, string feed, long epoch);
}
