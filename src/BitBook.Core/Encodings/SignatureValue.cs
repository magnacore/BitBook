// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;

namespace BitBook.Core.Encodings;

/// <summary>An Ed25519 signature, written <c>ed25519:</c> + base64url of 64 bytes (SPEC §2.2).</summary>
public readonly struct SignatureValue : IEquatable<SignatureValue>
{
    /// <summary>The length of an Ed25519 signature in bytes.</summary>
    public const int Length = 64;

    private const string Prefix = "ed25519:";

    private readonly byte[]? _bytes;

    /// <summary>Wraps exactly 64 signature bytes (copied).</summary>
    /// <exception cref="ArgumentException">The input isn't 64 bytes long.</exception>
    public SignatureValue(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Length)
        {
            throw new ArgumentException($"Expected {Length} bytes, got {bytes.Length}.", nameof(bytes));
        }

        _bytes = bytes.ToArray();
    }

    /// <summary>The raw 64 bytes.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes ?? throw new InvalidOperationException("SignatureValue is uninitialized.");

    /// <summary>Parses strictly (canonical base64url, exactly 64 bytes).</summary>
    /// <exception cref="FormatException">The text isn't a valid signature string.</exception>
    public static SignatureValue Parse(string text)
    {
        return TryParse(text, out SignatureValue value) ? value : throw new FormatException("Not a valid ed25519: signature string.");
    }

    /// <summary>Parses strictly.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out SignatureValue value)
    {
        value = default;
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal)
            || !Base64Url.TryDecode(text[Prefix.Length..], out byte[]? bytes) || bytes.Length != Length)
        {
            return false;
        }

        value = new SignatureValue(bytes);
        return true;
    }

    /// <summary>The <c>ed25519:</c> form.</summary>
    public override string ToString()
    {
        return _bytes is null ? "(uninitialized)" : Prefix + Base64Url.Encode(_bytes);
    }

    /// <inheritdoc />
    public bool Equals(SignatureValue other)
    {
        return _bytes is null ? other._bytes is null : other._bytes is not null && _bytes.AsSpan().SequenceEqual(other._bytes);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is SignatureValue other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.AddBytes(_bytes);
        return hash.ToHashCode();
    }

    /// <summary>Value equality.</summary>
    public static bool operator ==(SignatureValue left, SignatureValue right)
    {
        return left.Equals(right);
    }

    /// <summary>Value inequality.</summary>
    public static bool operator !=(SignatureValue left, SignatureValue right)
    {
        return !left.Equals(right);
    }
}
