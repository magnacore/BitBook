// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core.Encodings;

/// <summary>
/// An immutable 32-byte value: a public key, a hash or a derived key. The bytes are copied on construction, so a
/// <see cref="Key32"/> never aliases a caller's buffer.
/// </summary>
public readonly struct Key32 : IEquatable<Key32>
{
    /// <summary>The length in bytes.</summary>
    public const int Length = 32;

    private readonly byte[]? _bytes;

    /// <summary>Creates a value from exactly 32 bytes.</summary>
    /// <exception cref="ArgumentException">The input isn't 32 bytes long.</exception>
    public Key32(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Length)
        {
            throw new ArgumentException($"Expected {Length} bytes, got {bytes.Length}.", nameof(bytes));
        }

        _bytes = bytes.ToArray();
    }

    /// <summary>The bytes. Throws for a default-initialized value.</summary>
    public ReadOnlySpan<byte> Span => _bytes ?? throw new InvalidOperationException("Key32 is uninitialized.");

    /// <summary>A copy of the bytes.</summary>
    public byte[] ToArray()
    {
        return Span.ToArray();
    }

    /// <summary>Lowercase hex, as used for feed IDs and hash strings (SPEC §2.2, §5.1).</summary>
    public string ToHex()
    {
        return Convert.ToHexStringLower(Span);
    }

    /// <inheritdoc />
    public bool Equals(Key32 other)
    {
        return _bytes is null ? other._bytes is null : other._bytes is not null && _bytes.AsSpan().SequenceEqual(other._bytes);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is Key32 other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.AddBytes(_bytes);
        return hash.ToHashCode();
    }

    /// <summary>The lowercase hex form.</summary>
    public override string ToString()
    {
        return _bytes is null ? "(uninitialized)" : ToHex();
    }

    /// <summary>Value equality.</summary>
    public static bool operator ==(Key32 left, Key32 right)
    {
        return left.Equals(right);
    }

    /// <summary>Value inequality.</summary>
    public static bool operator !=(Key32 left, Key32 right)
    {
        return !left.Equals(right);
    }
}
