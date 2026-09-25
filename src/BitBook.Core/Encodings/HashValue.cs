// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;

namespace BitBook.Core.Encodings;

/// <summary>A BLAKE3 hash, written <c>blake3:</c> + 64 lowercase hex characters (SPEC §2.2).</summary>
/// <param name="Bytes">The raw 32-byte hash.</param>
public readonly record struct HashValue(Key32 Bytes)
{
    private const string Prefix = "blake3:";

    /// <summary>Parses strictly: the prefix, then exactly 64 lowercase hex characters.</summary>
    /// <exception cref="FormatException">The text isn't a valid hash string.</exception>
    public static HashValue Parse(string text)
    {
        return TryParse(text, out HashValue value) ? value : throw new FormatException("Not a valid blake3: hash string.");
    }

    /// <summary>Parses strictly.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out HashValue value)
    {
        value = default;
        if (text is null || text.Length != Prefix.Length + 64 || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> hex = text.AsSpan(Prefix.Length);
        foreach (char c in hex)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        value = new HashValue(new Key32(Convert.FromHexString(hex)));
        return true;
    }

    /// <summary>Lowercase hex without the prefix.</summary>
    public string ToHex()
    {
        return Bytes.ToHex();
    }

    /// <summary>The <c>blake3:</c> form.</summary>
    public override string ToString()
    {
        return Prefix + Bytes.ToHex();
    }
}
