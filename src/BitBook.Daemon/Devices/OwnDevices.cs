// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Devices;

/// <summary>
/// The user's current <c>devices.json</c> (SPEC §3.2) while running: loaded at unlock, and read again whenever a batch
/// of <c>main</c> carries a new one (a paired or revoked device), so every service verifies and connects with the
/// same, newest list. <see cref="Changed"/> tells the services that follow it (peers, grants, topics).
/// </summary>
public sealed class OwnDevices
{
    private readonly DaemonOptions _options;
    private readonly Lock _lock = new();
    private (IdentityKey Identity, DeviceList Devices)? _current;

    /// <summary>Creates the provider; own <c>devices.json</c> publications reload it.</summary>
    public OwnDevices(DaemonOptions options, FeedWriter writer)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        (writer ?? throw new ArgumentNullException(nameof(writer))).Subscribe((published, _) =>
        {
            if (_current is { } current && published.Owner == current.Identity && published.Feed.Kind == FeedKind.Main && published.Files.Any(f => f.Path == "devices.json"))
            {
                Reload();
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>The own device list changed (after <see cref="Reload"/> found a newer one).</summary>
    public event EventHandler<DeviceList>? Changed;

    /// <summary>The current list.</summary>
    /// <exception cref="InvalidOperationException">Not running.</exception>
    public DeviceList Current => _current?.Devices ?? throw new InvalidOperationException("The own device list is loaded only while running.");

    /// <summary>
    /// What an identity-key holder signs on (SPEC §3.2 "Writers"): <see cref="Current"/> merged with every other version at
    /// its <c>seq</c> (<paramref name="rivals"/>, which lost the tie-break), and with an older one that holds something it
    /// lacks (a list signed without the loser of an earlier tie): every entry, the tightest revocations, all former primaries. The next version goes at <see cref="MergedDeviceList.HighestSeq"/> + 1.
    /// </summary>
    public MergedDeviceList ToSign(IReadOnlyList<DeviceList> rivals)
    {
        ArgumentNullException.ThrowIfNull(rivals);
        DeviceList current = Current;
        return DeviceListRules.Merge([current, .. rivals.Where(r => r.Identity == current.Identity && (r.Seq == current.Seq || (r.Seq < current.Seq && DeviceListRules.Diverges(current, r))))]);
    }

    /// <summary>Loads the list of <paramref name="identity"/> at unlock.</summary>
    /// <exception cref="InvalidOperationException">The folder has no valid own <c>devices.json</c>.</exception>
    public DeviceList Load(IdentityKey identity)
    {
        FolderLayout layout = new(_options.Folder, identity);
        if (!TryRead(layout, identity, out DeviceList? devices, out string? error))
        {
            throw new InvalidOperationException($"feeds/main/devices.json can't be used: {error}");
        }

        lock (_lock)
        {
            _current = (identity, devices);
        }

        return devices;
    }

    /// <summary>
    /// Reads <c>devices.json</c> again (after an own or a synced batch of <c>main</c>), and raises <see cref="Changed"/>
    /// if it's another version. An unreadable file keeps the list held.
    /// </summary>
    public void Reload()
    {
        DeviceList? changed = null;
        lock (_lock)
        {
            if (_current is { } current && TryRead(new FolderLayout(_options.Folder, current.Identity), current.Identity, out DeviceList? devices, out _)
                && devices.PayloadHash != current.Devices.PayloadHash)
            {
                _current = (current.Identity, devices);
                changed = devices;
            }
        }

        if (changed is not null)
        {
            Changed?.Invoke(this, changed);
        }
    }

    /// <summary>
    /// A storage device's own copy of the list (TODO 5.1d): it may sign nothing but its presence (SPEC §3.2), so the list
    /// it joined with, and newer ones from the mirrors it holds, are kept at <c>.local/devices.json</c>. The list is signed by
    /// the identity key, so the copy proves itself, and it's rebuilt from the owner's devices or any mirror.
    /// </summary>
    public static string LocalCopyPath(string folder) => Path.Combine(folder, ".local", "devices.json");

    /// <summary>Keeps <paramref name="devices"/> as this storage device's list if it's newer than the one held, and reloads.</summary>
    public void KeepLocalCopy(DeviceList devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        string path = LocalCopyPath(_options.Folder);
        if (File.Exists(path) && DeviceList.TryParse(File.ReadAllBytes(path), out DeviceList? held, out _) && held.Identity == devices.Identity && !DeviceListRules.Replaces(held, devices))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, devices.StoredBytes.ToArray());
        PatientFile.Move(temporary, path, overwrite: true);
        Reload();
    }

    /// <summary>The list from <c>feeds/main/devices.json</c>, or (a storage device) the local copy.</summary>
    private bool TryRead(FolderLayout layout, IdentityKey identity, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DeviceList? devices, out string? error)
    {
        if (FeedLoader.TryLoadDevices(layout, identity, out devices, out error))
        {
            return true;
        }

        string local = LocalCopyPath(_options.Folder);
        if (File.Exists(local) && DeviceList.TryParse(File.ReadAllBytes(local), out DeviceList? copy, out _) && copy.Identity == identity)
        {
            devices = copy;
            error = null;
            return true;
        }

        return false;
    }

    /// <summary>Forgets the list (locked).</summary>
    public void Unload()
    {
        lock (_lock)
        {
            _current = null;
        }
    }
}
