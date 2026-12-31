// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Messages;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Where this account's other devices were last seen from here (TODO 5.10a): the address each one's own request came from.
/// A <c>storage</c> device needs it, because it never gets the presence documents that tell where the owner's devices are
/// (SPEC §11.4); without a relay it would never find them again after pairing. The owner's devices use it for a storage
/// device whose address changed. Kept in <c>.local/sightings.json</c> (a cache: lost, it's learned again), newest first.
/// Thread-safe.
/// </summary>
/// <param name="options">The folder.</param>
public sealed class OwnSightings(DaemonOptions options)
{
    /// <summary>The most addresses kept for one device.</summary>
    public const int MaxPerDevice = 8;

    private readonly Lock _gate = new();
    private Dictionary<EndpointKey, List<string>>? _seen;

    private string StorePath => Path.Combine(options.Folder, ".local", "sightings.json");

    /// <summary>
    /// Notes that <paramref name="device"/> (one of the own devices, over its authenticated connection) was seen at
    /// <paramref name="address"/>. Returns whether that address is new; nothing usable is no news.
    /// </summary>
    public bool Note(EndpointKey device, string? address)
    {
        if (string.IsNullOrEmpty(address) || AddressRules.CheckAddress(address) is not null)
        {
            return false;
        }

        lock (_gate)
        {
            Dictionary<EndpointKey, List<string>> seen = _seen ??= Read();
            if (!seen.TryGetValue(device, out List<string>? addresses))
            {
                addresses = seen[device] = [];
            }

            if (addresses.Count > 0 && addresses[0] == address)
            {
                return false;
            }

            bool known = addresses.Remove(address);
            addresses.Insert(0, address);
            if (addresses.Count > MaxPerDevice)
            {
                addresses.RemoveRange(MaxPerDevice, addresses.Count - MaxPerDevice);
            }

            Write(seen);
            return !known;
        }
    }

    /// <summary>Where <paramref name="device"/> was seen, the latest address first.</summary>
    public IReadOnlyList<string> Of(EndpointKey device)
    {
        lock (_gate)
        {
            return (_seen ??= Read()).TryGetValue(device, out List<string>? addresses) ? [.. addresses] : [];
        }
    }

    private Dictionary<EndpointKey, List<string>> Read()
    {
        Dictionary<EndpointKey, List<string>> seen = [];
        try
        {
            foreach ((string name, List<string> addresses) in File.Exists(StorePath) ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllBytes(StorePath)) ?? [] : [])
            {
                if (EndpointKey.TryParse(name, out EndpointKey device) && addresses is not null)
                {
                    seen[device] = [.. addresses.Where(a => a is not null && AddressRules.CheckAddress(a) is null).Take(MaxPerDevice)];
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // Only a cache: it fills again as the devices ask.
        }

        return seen;
    }

    private void Write(Dictionary<EndpointKey, List<string>> seen)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            string temporary = StorePath + ".new";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(seen.ToDictionary(s => s.Key.ToString(), s => s.Value, StringComparer.Ordinal)));
            PatientFile.Move(temporary, StorePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Held in memory for this run.
        }
    }
}
