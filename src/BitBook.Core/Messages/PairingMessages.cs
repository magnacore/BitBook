// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Messages;

/// <summary><c>DEVICE_CLAIM_REQUEST</c>: an existing device asks the new device to claim this identity (SPEC §3.5, §9.3).</summary>
/// <param name="Token">The pairing offer's token (16 bytes).</param>
/// <param name="Identity">The identity the new device is asked to join.</param>
public sealed record DeviceClaimRequest(ReadOnlyMemory<byte> Token, IdentityKey Identity)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        return Message.Write(MessageTypes.DeviceClaimRequest, PairingFields.Token(Token), new("identity", new JsonString(Identity.ToString())));
    }

    /// <summary>Reads a <c>DEVICE_CLAIM_REQUEST</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out DeviceClaimRequest? request, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        request = null;
        if (!PairingFields.TryReadToken(message, out byte[]? token, out error) || !PairingFields.TryReadIdentity(message, out IdentityKey identity, out error))
        {
            return false;
        }

        request = new DeviceClaimRequest(token, identity);
        return true;
    }
}

/// <summary><c>DEVICE_CLAIM</c>: the new device's claim to the requested identity (SPEC §3.2, §3.5).</summary>
/// <param name="Claim">The claim, signed by the new device's signing and endpoint keys.</param>
public sealed record DeviceClaimReply(DeviceClaim Claim)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Claim);
        return Message.Write(MessageTypes.DeviceClaim, new KeyValuePair<string, JsonValue>("claim", Claim.ToJson()));
    }

    /// <summary>Reads a <c>DEVICE_CLAIM</c>. The caller verifies the claim against the scanned offer's keys.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out DeviceClaimReply? reply, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        reply = null;
        if (!message.TryGet("claim", out JsonValue? value) || !DeviceClaim.TryRead(value, out DeviceClaim? claim))
        {
            error = "claim must hold two signatures";
            return false;
        }

        reply = new DeviceClaimReply(claim);
        error = null;
        return true;
    }
}

/// <summary>
/// <c>DEVICE_PAIR</c>: the new identity-signed <c>devices.json</c> that lists the new device, its role, and the identity
/// seed only if the user chose "this device can add devices" (SPEC §3.5, §9.3).
/// </summary>
/// <param name="Token">The pairing offer's token (16 bytes).</param>
/// <param name="Identity">The identity.</param>
/// <param name="Devices">The new device list, including the new device.</param>
/// <param name="Role">The new device's role, as in <paramref name="Devices"/>.</param>
/// <param name="IdentitySeed">The 32-byte identity seed, or <see langword="null"/> (the default).</param>
public sealed record DevicePair(ReadOnlyMemory<byte> Token, IdentityKey Identity, DeviceList Devices, DeviceRole Role, byte[]? IdentitySeed)
{
    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Devices);
        List<KeyValuePair<string, JsonValue>> fields =
        [
            PairingFields.Token(Token),
            new("identity", new JsonString(Identity.ToString())),
            new("devices", StrictJson.Parse(Devices.StoredBytes.Span)),
            new("role", new JsonString(DeviceList.RoleName(Role))),
        ];
        if (IdentitySeed is { } seed)
        {
            fields.Add(new("identity_key", new JsonString(Base64Url.Encode(seed))));
        }

        return Message.Write(MessageTypes.DevicePair, fields);
    }

    /// <summary>
    /// Reads and verifies a <c>DEVICE_PAIR</c>: the device list is signed by <c>identity</c>, and an identity seed, if
    /// sent, is that identity's. Whether the list names the receiving device with this role is the receiver's check.
    /// </summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out DevicePair? pair, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        pair = null;
        if (!PairingFields.TryReadToken(message, out byte[]? token, out error) || !PairingFields.TryReadIdentity(message, out IdentityKey identity, out error)
            || !FriendFields.TryReadDevices(message, out DeviceList? devices, out error))
        {
            return false;
        }

        if (devices.Identity != identity)
        {
            error = "the devices belong to another identity";
            return false;
        }

        if (DeviceList.ParseRole(message.GetString("role")) is not DeviceRole role)
        {
            error = "role must be full, node or storage";
            return false;
        }

        byte[]? seed = null;
        if (message.TryGet("identity_key", out JsonValue? keyValue))
        {
            if (keyValue is not JsonString keyText || !Base64Url.TryDecode(keyText.Value, out seed) || seed.Length != Key32.Length || !IsSeedOf(seed, identity))
            {
                error = "identity_key isn't this identity's 32-byte seed";
                return false;
            }
        }

        pair = new DevicePair(token, identity, devices, role, seed);
        return true;
    }

    private static bool IsSeedOf(byte[] seed, IdentityKey identity)
    {
        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(seed);
        bool matches = new IdentityKey(key.PublicKey) == identity;
        if (!matches)
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        return matches;
    }
}

/// <summary>Fields shared by the pairing messages.</summary>
internal static class PairingFields
{
    public static KeyValuePair<string, JsonValue> Token(ReadOnlyMemory<byte> token)
    {
        return new("token", new JsonString(Base64Url.Encode(token.Span)));
    }

    public static bool TryReadToken(JsonObject message, [NotNullWhen(true)] out byte[]? token, [NotNullWhen(false)] out string? error)
    {
        if (!Base64Url.TryDecode(message.GetString("token"), out token) || token.Length != 16)
        {
            token = null;
            error = "the token must be 16 bytes";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryReadIdentity(JsonObject message, out IdentityKey identity, [NotNullWhen(false)] out string? error)
    {
        error = IdentityKey.TryParse(message.GetString("identity"), out identity) ? null : "a missing or malformed identity";
        return error is null;
    }
}
