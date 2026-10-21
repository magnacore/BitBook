// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using BitBook.Core.Encodings;

namespace BitBook.Core.Crypto;

/// <summary>The 6-digit codes users compare face to face (SPEC §2.3, §3.5, §9.3).</summary>
public static class ConfirmationCode
{
    /// <summary><c>uint32_be(first 4 bytes) mod 1 000 000</c>, zero-padded to 6 digits.</summary>
    public static string SixDigits(Key32 derived)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(derived.Span) % 1_000_000;
        return value.ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The friend confirmation code (SPEC §9.3, THREAT_MODEL A2): both people compare it before the inviter approves.
    /// </summary>
    public static string Friend(IdentityKey inviter, IdentityKey invitee, ReadOnlySpan<byte> token)
    {
        byte[] input = [.. inviter.Key.Span, .. invitee.Key.Span, .. token];
        return SixDigits(Hashing.DeriveKey(DomainTags.FriendCode, input));
    }
}
