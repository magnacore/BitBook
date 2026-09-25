// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace BitBook.Core.Encodings;

/// <summary>
/// A ULID in canonical form (SPEC §2.2): 48-bit Unix milliseconds, then 80 random bits, as 26 uppercase Crockford
/// base32 characters. Ordering by value equals ordinal ordering of the strings.
/// </summary>
public readonly struct Ulid : IEquatable<Ulid>, IComparable<Ulid>
{
    /// <summary>The zero ULID, <c>00000000000000000000000000</c>.</summary>
    public static readonly Ulid Zero;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int TextLength = 26;
    private const long MaxTime = (1L << 48) - 1;

    private readonly UInt128 _value;

    private Ulid(UInt128 value)
    {
        _value = value;
    }

    /// <summary>The Unix time in milliseconds.</summary>
    public long UnixTimeMilliseconds => (long)(ulong)(_value >> 80);

    /// <summary>The time as a UTC <see cref="DateTimeOffset"/>.</summary>
    public DateTimeOffset Time => DateTimeOffset.FromUnixTimeMilliseconds(UnixTimeMilliseconds);

    /// <summary>Builds a ULID from its time and 10 bytes of randomness.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The time doesn't fit in 48 bits.</exception>
    /// <exception cref="ArgumentException">The random part isn't 10 bytes.</exception>
    public static Ulid FromParts(long unixTimeMilliseconds, ReadOnlySpan<byte> random)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unixTimeMilliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(unixTimeMilliseconds, MaxTime);
        if (random.Length != 10)
        {
            throw new ArgumentException("The random part is 10 bytes.", nameof(random));
        }

        UInt128 value = (UInt128)(ulong)unixTimeMilliseconds << 80;
        for (int i = 0; i < 10; i++)
        {
            value |= (UInt128)random[i] << (8 * (9 - i));
        }

        return new Ulid(value);
    }

    /// <summary>A new ULID for the given time with 80 bits from the OS CSPRNG.</summary>
    public static Ulid New(DateTimeOffset time)
    {
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        return FromParts(time.ToUnixTimeMilliseconds(), random);
    }

    /// <summary>Parses the canonical form strictly.</summary>
    /// <exception cref="FormatException">The text isn't a canonical ULID.</exception>
    public static Ulid Parse(string text)
    {
        return TryParse(text, out Ulid value) ? value : throw new FormatException("Not a canonical ULID.");
    }

    /// <summary>
    /// Parses strictly: 26 characters of <c>0-9A-HJKMNP-TV-Z</c>, first <c>0</c>–<c>7</c>. Lowercase and the Crockford
    /// aliases <c>I</c>, <c>L</c>, <c>O</c> and <c>U</c> are rejected.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out Ulid value)
    {
        value = default;
        if (text is null || text.Length != TextLength || text[0] > '7')
        {
            return false;
        }

        UInt128 result = UInt128.Zero;
        foreach (char c in text)
        {
            int digit = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (digit < 0)
            {
                return false;
            }

            result = (result << 5) | (uint)digit;
        }

        value = new Ulid(result);
        return true;
    }

    /// <summary>The canonical 26-character form.</summary>
    public override string ToString()
    {
        Span<char> text = stackalloc char[TextLength];
        for (int i = 0; i < TextLength; i++)
        {
            text[i] = Alphabet[(int)(uint)((_value >> (125 - 5 * i)) & 31)];
        }

        return new string(text);
    }

    /// <inheritdoc />
    public int CompareTo(Ulid other)
    {
        return _value.CompareTo(other._value);
    }

    /// <inheritdoc />
    public bool Equals(Ulid other)
    {
        return _value == other._value;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is Ulid other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return _value.GetHashCode();
    }

    /// <summary>Value equality.</summary>
    public static bool operator ==(Ulid left, Ulid right)
    {
        return left.Equals(right);
    }

    /// <summary>Value inequality.</summary>
    public static bool operator !=(Ulid left, Ulid right)
    {
        return !left.Equals(right);
    }

    /// <summary>Earlier than.</summary>
    public static bool operator <(Ulid left, Ulid right)
    {
        return left.CompareTo(right) < 0;
    }

    /// <summary>Later than.</summary>
    public static bool operator >(Ulid left, Ulid right)
    {
        return left.CompareTo(right) > 0;
    }

    /// <summary>Earlier than or equal.</summary>
    public static bool operator <=(Ulid left, Ulid right)
    {
        return left.CompareTo(right) <= 0;
    }

    /// <summary>Later than or equal.</summary>
    public static bool operator >=(Ulid left, Ulid right)
    {
        return left.CompareTo(right) >= 0;
    }
}
