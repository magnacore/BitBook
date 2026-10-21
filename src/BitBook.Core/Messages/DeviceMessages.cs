// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Devices;
using BitBook.Core.Formats;

namespace BitBook.Core.Messages;

/// <summary>
/// <c>DEVICE_ANNOUNCE</c>: a friend's device the receiver doesn't know yet presents its identity-signed
/// <c>devices.json</c> (SPEC §3.6, §9.3). The receiver's user approves it; or the receiver answers
/// <see cref="DevicesCurrent"/> when it holds the same or a higher <c>seq</c>.
/// </summary>
/// <param name="Devices">The announced list, which names the sending device.</param>
public sealed record DeviceAnnounce(DeviceList Devices)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Devices);
        return Message.Write(MessageTypes.DeviceAnnounce, new KeyValuePair<string, JsonValue>("devices", StrictJson.Parse(Devices.StoredBytes.Span)));
    }

    /// <summary>Reads and verifies a <c>DEVICE_ANNOUNCE</c> (the list's identity signature and claims).</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out DeviceAnnounce? announce, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        announce = FriendFields.TryReadDevices(message, out DeviceList? devices, out error) ? new DeviceAnnounce(devices) : null;
        return announce is not null;
    }
}

/// <summary><c>DEVICES_CURRENT</c>: the receiver's held <c>devices.json</c> of the announcing identity (SPEC §9.3).</summary>
/// <param name="Devices">The held list.</param>
public sealed record DevicesCurrent(DeviceList Devices)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Devices);
        return Message.Write(MessageTypes.DevicesCurrent, new KeyValuePair<string, JsonValue>("devices", StrictJson.Parse(Devices.StoredBytes.Span)));
    }

    /// <summary>Reads and verifies a <c>DEVICES_CURRENT</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out DevicesCurrent? current, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        current = FriendFields.TryReadDevices(message, out DeviceList? devices, out error) ? new DevicesCurrent(devices) : null;
        return current is not null;
    }
}
