// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;

namespace BitBook.Core.Encodings;

/// <summary>A 32-byte public key with its own bech32m HRP (SPEC §2.2). The type decides which HRP is accepted.</summary>
/// <typeparam name="TSelf">The implementing key type.</typeparam>
public interface IBitBookKey<TSelf>
    where TSelf : struct, IBitBookKey<TSelf>
{
    /// <summary>The bech32m human-readable part of this key type.</summary>
    public static abstract string Hrp { get; }

    /// <summary>The raw 32 bytes.</summary>
    public Key32 Key { get; }

    /// <summary>Wraps raw key bytes.</summary>
    public static abstract TSelf FromKey(Key32 key);
}

/// <summary>Parsing shared by the typed keys.</summary>
public static class BitBookKey
{
    /// <summary>Parses a bech32m key of type <typeparamref name="T"/>, strictly (SPEC §2.2).</summary>
    public static bool TryParse<T>(string? text, out T value)
        where T : struct, IBitBookKey<T>
    {
        if (Bech32m.TryDecodeKey(text, T.Hrp, out Key32 key, out _))
        {
            value = T.FromKey(key);
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Parses a bech32m key of type <typeparamref name="T"/>.</summary>
    /// <exception cref="FormatException">The text isn't a valid key of this type.</exception>
    public static T Parse<T>(string text)
        where T : struct, IBitBookKey<T>
    {
        if (!Bech32m.TryDecodeKey(text, T.Hrp, out Key32 key, out string? error))
        {
            throw new FormatException($"Not a valid '{T.Hrp}' key: {error}.");
        }

        return T.FromKey(key);
    }
}

/// <summary>A user's identity public key, <c>bb1…</c> (SPEC §3.1).</summary>
/// <param name="Key">The raw Ed25519 public key.</param>
public readonly record struct IdentityKey(Key32 Key) : IBitBookKey<IdentityKey>
{
    /// <inheritdoc />
    public static string Hrp => "bb";

    /// <inheritdoc />
    public static IdentityKey FromKey(Key32 key)
    {
        return new IdentityKey(key);
    }

    /// <inheritdoc cref="BitBookKey.Parse{T}(string)" />
    public static IdentityKey Parse(string text)
    {
        return BitBookKey.Parse<IdentityKey>(text);
    }

    /// <inheritdoc cref="BitBookKey.TryParse{T}(string?, out T)" />
    public static bool TryParse([NotNullWhen(true)] string? text, out IdentityKey key)
    {
        return BitBookKey.TryParse(text, out key);
    }

    /// <summary>The bech32m form.</summary>
    public override string ToString()
    {
        return Bech32m.Encode(Hrp, Key.Span);
    }
}

/// <summary>A device's content-signing public key, <c>bbs1…</c> (SPEC §3.3).</summary>
/// <param name="Key">The raw Ed25519 public key.</param>
public readonly record struct SigningKey(Key32 Key) : IBitBookKey<SigningKey>
{
    /// <inheritdoc />
    public static string Hrp => "bbs";

    /// <inheritdoc />
    public static SigningKey FromKey(Key32 key)
    {
        return new SigningKey(key);
    }

    /// <inheritdoc cref="BitBookKey.Parse{T}(string)" />
    public static SigningKey Parse(string text)
    {
        return BitBookKey.Parse<SigningKey>(text);
    }

    /// <inheritdoc cref="BitBookKey.TryParse{T}(string?, out T)" />
    public static bool TryParse([NotNullWhen(true)] string? text, out SigningKey key)
    {
        return BitBookKey.TryParse(text, out key);
    }

    /// <summary>The bech32m form.</summary>
    public override string ToString()
    {
        return Bech32m.Encode(Hrp, Key.Span);
    }
}

/// <summary>A device's Iroh endpoint public key, <c>bbe1…</c>. Its bytes are the Iroh <c>EndpointId</c> (SPEC §2.2).</summary>
/// <param name="Key">The raw Ed25519 public key.</param>
public readonly record struct EndpointKey(Key32 Key) : IBitBookKey<EndpointKey>
{
    /// <inheritdoc />
    public static string Hrp => "bbe";

    /// <inheritdoc />
    public static EndpointKey FromKey(Key32 key)
    {
        return new EndpointKey(key);
    }

    /// <inheritdoc cref="BitBookKey.Parse{T}(string)" />
    public static EndpointKey Parse(string text)
    {
        return BitBookKey.Parse<EndpointKey>(text);
    }

    /// <inheritdoc cref="BitBookKey.TryParse{T}(string?, out T)" />
    public static bool TryParse([NotNullWhen(true)] string? text, out EndpointKey key)
    {
        return BitBookKey.TryParse(text, out key);
    }

    /// <summary>The bech32m form.</summary>
    public override string ToString()
    {
        return Bech32m.Encode(Hrp, Key.Span);
    }
}

/// <summary>A device's X25519 key-encapsulation public key, <c>bbk1…</c> (SPEC §3.3, §12.2).</summary>
/// <param name="Key">The raw X25519 public key.</param>
public readonly record struct KemKey(Key32 Key) : IBitBookKey<KemKey>
{
    /// <inheritdoc />
    public static string Hrp => "bbk";

    /// <inheritdoc />
    public static KemKey FromKey(Key32 key)
    {
        return new KemKey(key);
    }

    /// <inheritdoc cref="BitBookKey.Parse{T}(string)" />
    public static KemKey Parse(string text)
    {
        return BitBookKey.Parse<KemKey>(text);
    }

    /// <inheritdoc cref="BitBookKey.TryParse{T}(string?, out T)" />
    public static bool TryParse([NotNullWhen(true)] string? text, out KemKey key)
    {
        return BitBookKey.TryParse(text, out key);
    }

    /// <summary>The bech32m form.</summary>
    public override string ToString()
    {
        return Bech32m.Encode(Hrp, Key.Span);
    }
}
