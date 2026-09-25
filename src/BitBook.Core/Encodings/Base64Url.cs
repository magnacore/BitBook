// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;

namespace BitBook.Core.Encodings;

/// <summary>
/// base64url without padding (SPEC §2.2). Decoding is strict, so every value has exactly one encoding: no <c>=</c>,
/// no characters outside the URL-safe alphabet, no whitespace, and no non-zero trailing bits.
/// </summary>
public static class Base64Url
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Encodes bytes without padding.</summary>
    public static string Encode(ReadOnlySpan<byte> data)
    {
        return System.Buffers.Text.Base64Url.EncodeToString(data);
    }

    /// <summary>Decodes strictly.</summary>
    /// <exception cref="FormatException">The text isn't canonical base64url.</exception>
    public static byte[] Decode(string text)
    {
        return TryDecode(text, out byte[]? bytes) ? bytes : throw new FormatException("Not canonical base64url.");
    }

    /// <summary>Decodes strictly.</summary>
    public static bool TryDecode([NotNullWhen(true)] string? text, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (text is null || text.Length % 4 == 1)
        {
            return false;
        }

        byte[] result = new byte[text.Length * 6 / 8];
        int accumulator = 0;
        int bits = 0;
        int written = 0;
        foreach (char c in text)
        {
            int value = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                return false;
            }

            accumulator = ((accumulator << 6) | value) & 0xfff;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                result[written++] = (byte)(accumulator >> bits);
            }
        }

        if ((accumulator & ((1 << bits) - 1)) != 0)
        {
            return false;
        }

        bytes = result;
        return true;
    }
}
