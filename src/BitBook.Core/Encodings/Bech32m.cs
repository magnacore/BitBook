// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace BitBook.Core.Encodings;

/// <summary>
/// bech32m (BIP-350) as BitBook uses it for keys (SPEC §2.2): the 32 key bytes regrouped into 5-bit values, most
/// significant bit first, with the last group zero-padded and no version prefix. Lowercase only.
/// </summary>
public static class Bech32m
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const uint Bech32mConstant = 0x2bc830a3;
    private const int ChecksumLength = 6;
    private const int MaxLength = 90;
    private static readonly uint[] Generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];

    /// <summary>Encodes bytes under a human-readable part (for keys: <c>bb</c>, <c>bbs</c>, <c>bbe</c>, <c>bbk</c>).</summary>
    /// <exception cref="ArgumentException">The HRP isn't lowercase printable ASCII.</exception>
    public static string Encode(string hrp, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(hrp);
        if (hrp.Length == 0 || hrp.Any(c => c is < '!' or > '~' || char.IsAsciiLetterUpper(c)))
        {
            throw new ArgumentException("The HRP must be lowercase printable ASCII.", nameof(hrp));
        }

        byte[] values = ToFiveBit(data);
        byte[] checksum = Checksum(hrp, values);
        StringBuilder text = new(hrp.Length + 1 + values.Length + ChecksumLength);
        text.Append(hrp).Append('1');
        foreach (byte v in values)
        {
            text.Append(Charset[v]);
        }

        foreach (byte v in checksum)
        {
            text.Append(Charset[v]);
        }

        return text.ToString();
    }

    /// <summary>
    /// Decodes a BitBook key string strictly: lowercase only, the expected HRP, a valid bech32m checksum, zero
    /// padding, and exactly 32 bytes.
    /// </summary>
    /// <returns><see langword="true"/> on success. On failure, <paramref name="error"/> says why.</returns>
    public static bool TryDecodeKey(string? text, string expectedHrp, out Key32 key, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(expectedHrp);
        key = default;
        error = Validate(text, expectedHrp, out byte[]? bytes);
        if (error is not null)
        {
            return false;
        }

        if (bytes!.Length != Key32.Length)
        {
            error = $"expected {Key32.Length} bytes, got {bytes.Length}";
            return false;
        }

        key = new Key32(bytes);
        return true;
    }

    /// <summary>Checks only the bech32m checksum of any string, case-insensitively (for the BIP-350 vectors).</summary>
    internal static bool ChecksumIsValid(string text)
    {
        string lower = text.ToLowerInvariant();
        int separator = lower.LastIndexOf('1');
        if (separator < 1 || lower.Length - separator - 1 < ChecksumLength)
        {
            return false;
        }

        List<byte> values = [];
        foreach (char c in lower[(separator + 1)..])
        {
            int index = Charset.IndexOf(c, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            values.Add((byte)index);
        }

        return PolyMod([.. ExpandHrp(lower[..separator]), .. values]) == Bech32mConstant;
    }

    private static string? Validate(string? text, string expectedHrp, out byte[]? bytes)
    {
        bytes = null;
        if (text is null)
        {
            return "null";
        }

        if (text.Length > MaxLength)
        {
            return "longer than 90 characters";
        }

        if (text.Any(char.IsAsciiLetterUpper))
        {
            return "uppercase characters (BitBook keys are lowercase only)";
        }

        int separator = text.LastIndexOf('1');
        if (separator < 1)
        {
            return "no separator";
        }

        string hrp = text[..separator];
        if (!string.Equals(hrp, expectedHrp, StringComparison.Ordinal))
        {
            return $"wrong HRP '{hrp}', expected '{expectedHrp}'";
        }

        string rest = text[(separator + 1)..];
        if (rest.Length < ChecksumLength)
        {
            return "too short";
        }

        byte[] values = new byte[rest.Length];
        for (int i = 0; i < rest.Length; i++)
        {
            int index = Charset.IndexOf(rest[i], StringComparison.Ordinal);
            if (index < 0)
            {
                return $"invalid character '{rest[i]}'";
            }

            values[i] = (byte)index;
        }

        if (PolyMod([.. ExpandHrp(hrp), .. values]) != Bech32mConstant)
        {
            return "bad checksum";
        }

        return FromFiveBit(values.AsSpan(0, values.Length - ChecksumLength), out bytes);
    }

    private static byte[] ToFiveBit(ReadOnlySpan<byte> data)
    {
        List<byte> result = new((data.Length * 8 + 4) / 5);
        int accumulator = 0;
        int bits = 0;
        foreach (byte b in data)
        {
            accumulator = (accumulator << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                result.Add((byte)((accumulator >> bits) & 31));
            }
        }

        if (bits > 0)
        {
            result.Add((byte)((accumulator << (5 - bits)) & 31));
        }

        return [.. result];
    }

    private static string? FromFiveBit(ReadOnlySpan<byte> values, out byte[]? bytes)
    {
        bytes = null;
        List<byte> result = new(values.Length * 5 / 8);
        int accumulator = 0;
        int bits = 0;
        foreach (byte v in values)
        {
            accumulator = ((accumulator << 5) | v) & 0xfff;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                result.Add((byte)((accumulator >> bits) & 0xff));
            }
        }

        if (bits >= 5 || (accumulator & ((1 << bits) - 1)) != 0)
        {
            return "non-zero or excess padding";
        }

        bytes = [.. result];
        return null;
    }

    private static byte[] ExpandHrp(string hrp)
    {
        byte[] result = new byte[hrp.Length * 2 + 1];
        for (int i = 0; i < hrp.Length; i++)
        {
            result[i] = (byte)(hrp[i] >> 5);
            result[hrp.Length + 1 + i] = (byte)(hrp[i] & 31);
        }

        return result;
    }

    private static byte[] Checksum(string hrp, byte[] values)
    {
        uint mod = PolyMod([.. ExpandHrp(hrp), .. values, .. new byte[ChecksumLength]]) ^ Bech32mConstant;
        byte[] checksum = new byte[ChecksumLength];
        for (int i = 0; i < ChecksumLength; i++)
        {
            checksum[i] = (byte)((mod >> (5 * (5 - i))) & 31);
        }

        return checksum;
    }

    private static uint PolyMod(ReadOnlySpan<byte> values)
    {
        uint chk = 1;
        foreach (byte v in values)
        {
            uint top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ v;
            for (int i = 0; i < Generator.Length; i++)
            {
                if (((top >> i) & 1) == 1)
                {
                    chk ^= Generator[i];
                }
            }
        }

        return chk;
    }
}
