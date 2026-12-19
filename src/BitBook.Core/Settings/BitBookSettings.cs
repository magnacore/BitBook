// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core.Settings;

/// <summary>When mDNS announces this device (SPEC §10.1).</summary>
public enum MdnsMode
{
    /// <summary>Browse everywhere; announce only on networks the user marked as trusted (the default).</summary>
    Trusted,

    /// <summary>Browse and announce on every network.</summary>
    Always,

    /// <summary>No mDNS at all.</summary>
    Off,
}

/// <summary>How the device key is unlocked at start (SPEC §3.4).</summary>
public enum UnlockMode
{
    /// <summary>A passphrase typed at start (the default).</summary>
    Passphrase,

    /// <summary>The operating system keyring.</summary>
    Keyring,

    /// <summary>Unencrypted on disk: for headless nodes only.</summary>
    Plaintext,
}

/// <summary>The apps' colour theme (SPEC §15, 1.1).</summary>
public enum ThemeMode
{
    /// <summary>Follow the operating system's light or dark mode, live (the default).</summary>
    System,

    /// <summary>Always light.</summary>
    Light,

    /// <summary>Always dark.</summary>
    Dark,
}

/// <summary><c>[retention]</c>.</summary>
/// <param name="Months">How long received records and media are kept (shared).</param>
/// <param name="SnapshotIntervalDays">How often this device snapshots its chains (device-local).</param>
public sealed record RetentionSettings(int Months = 6, int SnapshotIntervalDays = 30);

/// <summary><c>[storage]</c>.</summary>
/// <param name="DiskCapGb">The disk budget for received media, in GB.</param>
/// <param name="TrashMonths">How many months removed files wait in <c>.local/trash/</c> before they're deleted for good (SPEC 1.4); 0 deletes them at the next run.</param>
public sealed record StorageSettings(int DiskCapGb = 50, int TrashMonths = 6);

/// <summary><c>[media]</c>.</summary>
/// <param name="AutoDownloadMb">Media from friends up to this size downloads automatically.</param>
/// <param name="CloseFriendsAutoDownloadMb">The same for friends in <c>aud-close</c>.</param>
/// <param name="MaxAttachmentMb">The largest attachment this user posts (shared).</param>
/// <param name="SeedingWindowDays">How long received media is served to others.</param>
/// <param name="DownscaleVideo1080p">Whether posted videos are downscaled to 1080p (shared).</param>
public sealed record MediaSettings(
    int AutoDownloadMb = 50, int CloseFriendsAutoDownloadMb = 500, int MaxAttachmentMb = 2048, int SeedingWindowDays = 14, bool DownscaleVideo1080p = false);

/// <summary><c>[network]</c>.</summary>
/// <param name="Relays">The relays to use (shared). None by default: never a third-party relay (invariant 7).</param>
/// <param name="Dht">Whether Mainline DHT lookup is used.</param>
/// <param name="DhtPublish">Whether this device publishes itself to the DHT.</param>
/// <param name="DhtPublicBootstrap">Whether public Mainline bootstrap servers are a fallback.</param>
/// <param name="Mdns">When mDNS announces this device.</param>
/// <param name="MdnsTrusted">Fingerprints of trusted networks.</param>
public sealed record NetworkSettings(
    IReadOnlyList<string> Relays, bool Dht, bool DhtPublish, bool DhtPublicBootstrap, MdnsMode Mdns, IReadOnlyList<string> MdnsTrusted)
{
    /// <summary>The defaults.</summary>
    public static NetworkSettings Default { get; } = new([], true, true, true, MdnsMode.Trusted, []);

    /// <inheritdoc />
    public bool Equals(NetworkSettings? other)
    {
        return other is not null && Relays.SequenceEqual(other.Relays) && Dht == other.Dht && DhtPublish == other.DhtPublish
            && DhtPublicBootstrap == other.DhtPublicBootstrap && Mdns == other.Mdns && MdnsTrusted.SequenceEqual(other.MdnsTrusted);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(Relays.Count, Dht, DhtPublish, DhtPublicBootstrap, Mdns, MdnsTrusted.Count);
    }
}

/// <summary><c>[unlock]</c>.</summary>
/// <param name="Mode">How the device key is unlocked.</param>
public sealed record UnlockSettings(UnlockMode Mode = UnlockMode.Passphrase);

/// <summary><c>[ui]</c> (SPEC 1.1).</summary>
/// <param name="Theme">The apps' colour theme (shared).</param>
public sealed record UiSettings(ThemeMode Theme = ThemeMode.System);

/// <summary>The settings of <c>bitbook.toml</c> (SPEC §15), with every default filled in.</summary>
/// <param name="Retention"><c>[retention]</c>.</param>
/// <param name="Storage"><c>[storage]</c>.</param>
/// <param name="Media"><c>[media]</c>.</param>
/// <param name="Network"><c>[network]</c>.</param>
/// <param name="Unlock"><c>[unlock]</c>.</param>
/// <param name="Ui"><c>[ui]</c>.</param>
public sealed record BitBookSettings(RetentionSettings Retention, StorageSettings Storage, MediaSettings Media, NetworkSettings Network, UnlockSettings Unlock, UiSettings Ui)
{
    /// <summary>Every default (SPEC §15).</summary>
    public static BitBookSettings Default { get; } = new(new(), new(), new(), NetworkSettings.Default, new(), new());
}
