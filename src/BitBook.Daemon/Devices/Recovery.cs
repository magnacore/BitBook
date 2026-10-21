// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Messages;
using BitBook.Net;

namespace BitBook.Daemon.Devices;

/// <summary>What a friend's device answered to <c>DEVICE_ANNOUNCE</c>.</summary>
public enum AnnounceOutcome
{
    /// <summary>The list was newer: their user decides about this device.</summary>
    Accepted,

    /// <summary>They hold the same or a higher <c>seq</c>: merge it and announce again.</summary>
    Current,

    /// <summary>They refused (not a friend, a list that drops entries, …).</summary>
    Refused,

    /// <summary>No device of theirs answered.</summary>
    Unreachable,
}

/// <summary>
/// The recovered device's side of SPEC §3.6: it holds the identity key from the recovery phrase, so it signs the
/// device list itself, as the new primary (§3.2.1), from every version it knows merged (§3.2), and presents it to
/// friends with <c>DEVICE_ANNOUNCE</c>. A list is never signed at a guessed <c>seq</c>: without a backup, the first
/// announcement only asks for the friend's held list (<c>DEVICES_CURRENT</c>), and the signed one follows it.
/// </summary>
public static class Recovery
{
    private static readonly TimeSpan AnnounceTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The recovered list: every version in <paramref name="known"/> merged, plus this device as a <c>full</c> device and
    /// the primary (the previous primary appended to <c>former_primaries</c>), at the next <c>seq</c>.
    /// </summary>
    public static DeviceList Sign(Ed25519KeyPair identityKey, IReadOnlyCollection<DeviceList> known, DeviceEntry self)
    {
        ArgumentNullException.ThrowIfNull(identityKey);
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(self);
        if (known.Count == 0)
        {
            return DeviceList.Create(identityKey, 1, self.Endpoint, [], [self]);
        }

        MergedDeviceList merged = DeviceListRules.Merge(known);
        List<EndpointKey> former = [.. merged.FormerPrimaries];
        if (merged.Primary != self.Endpoint && !former.Contains(merged.Primary))
        {
            former.Add(merged.Primary);
        }

        IEnumerable<DeviceEntry> devices = merged.Devices.Any(d => d.Endpoint == self.Endpoint) ? merged.Devices : [.. merged.Devices, self];
        return DeviceList.Create(identityKey, merged.HighestSeq + 1, self.Endpoint, former, devices);
    }

    /// <summary>
    /// The next version of every version in <paramref name="known"/> merged, keeping their primary (SPEC §3.2
    /// convergence): for a device that isn't taking over, only telling a friend its account's devices again.
    /// </summary>
    public static DeviceList Merge(Ed25519KeyPair identityKey, IReadOnlyCollection<DeviceList> known)
    {
        ArgumentNullException.ThrowIfNull(identityKey);
        MergedDeviceList merged = DeviceListRules.Merge(known);
        return DeviceList.Create(identityKey, merged.HighestSeq + 1, merged.Primary, merged.FormerPrimaries, merged.Devices);
    }

    /// <summary>This device's entry, claimed by its own keys for <paramref name="identity"/>.</summary>
    public static DeviceEntry Entry(DeviceSecrets secrets, IdentityKey identity, string name, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
        KemKey kem = new(X25519.PublicKeyFromSecret(secrets.KemSecret));
        return new DeviceEntry(
            Publishing.Genesis.DeviceName(name), new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, DeviceRole.Full,
            DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()), DeviceClaim.Create(identity, endpoint, signing, kem), null);
    }

    /// <summary>
    /// Presents <paramref name="list"/> to one friend (SPEC §9.3): the first of their devices that answers decides.
    /// The returned list is their held one when the outcome is <see cref="AnnounceOutcome.Current"/>.
    /// </summary>
    public static async Task<(AnnounceOutcome Outcome, DeviceList? Current, string Detail)> AnnounceAsync(
        INetworkTransport network, DeviceList list, IdentityKey friend, IReadOnlyList<EndpointKey> endpoints, AddressHints? hints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(endpoints);
        byte[] message = new DeviceAnnounce(list).ToBytes();
        string detail = "no device answered";
        foreach (EndpointKey endpoint in endpoints)
        {
            byte[] bytes;
            try
            {
                bytes = await network.RequestAsync(endpoint, message, hints, AnnounceTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (NetworkException e)
            {
                detail = e.Message;
                continue;
            }

            if (!Message.TryParse(bytes, out JsonObject? reply, out string? type, out string? error))
            {
                return (AnnounceOutcome.Refused, null, error);
            }

            switch (type)
            {
                case MessageTypes.Ok:
                    return (AnnounceOutcome.Accepted, null, string.Empty);
                case MessageTypes.DevicesCurrent when DevicesCurrent.TryRead(reply, out DevicesCurrent? current, out _) && current.Devices.Identity == list.Identity:
                    return (AnnounceOutcome.Current, current.Devices, string.Empty);
                default:
                    return (AnnounceOutcome.Refused, null, type == MessageTypes.Error ? Message.ReadError(reply).Text : $"{friend} answered {type}");
            }
        }

        return (AnnounceOutcome.Unreachable, null, detail);
    }
}

/// <summary>
/// The identity key of a restore or a re-announcement, in memory only while needed (zeroed on dispose), and what the
/// restored device needs to finish: its passphrase, whether the identity key stays offline, and its own entry.
/// </summary>
public sealed class RestoreSession : IDisposable
{
    /// <summary>Takes ownership of <paramref name="seed"/> (zeroed on dispose).</summary>
    public RestoreSession(byte[] seed, string passphrase, bool identityOffline, bool takesPrimary = true)
    {
        ArgumentNullException.ThrowIfNull(seed);
        Seed = seed;
        Passphrase = passphrase;
        IdentityOffline = identityOffline;
        TakesPrimary = takesPrimary;
        IdentityKey = Ed25519KeyPair.FromSeed(seed);
        Identity = new IdentityKey(IdentityKey.PublicKey);
    }

    /// <summary>The identity seed.</summary>
    public byte[] Seed { get; }

    /// <summary>The identity key pair.</summary>
    public Ed25519KeyPair IdentityKey { get; }

    /// <summary>The identity.</summary>
    public IdentityKey Identity { get; }

    /// <summary>The passphrase for this device's keys.</summary>
    public string Passphrase { get; }

    /// <summary>Whether only the recovery phrase keeps the identity key (it isn't stored here).</summary>
    public bool IdentityOffline { get; }

    /// <summary>Whether this device becomes the primary (a recovery) or keeps the current one (a re-announcement).</summary>
    public bool TakesPrimary { get; }

    /// <summary>This device's entry.</summary>
    public DeviceEntry? Entry { get; set; }

    /// <summary>The next list after merging <paramref name="known"/>, as this session signs it.</summary>
    public DeviceList Next(IReadOnlyCollection<DeviceList> known)
    {
        return TakesPrimary ? Recovery.Sign(IdentityKey, known, Entry ?? throw new InvalidOperationException("No entry for this device.")) : Recovery.Merge(IdentityKey, known);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(Seed);
        IdentityKey.Dispose();
    }
}
