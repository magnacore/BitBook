// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using NSec.Cryptography;

namespace BitBook.Core.Crypto;

/// <summary>
/// An Ed25519 key pair from a 32-byte RFC 8032 seed, held by NSec (libsodium). The seed isn't kept in managed
/// memory after import. Dispose it as soon as it's no longer needed.
/// </summary>
public sealed class Ed25519KeyPair : IDisposable
{
    private readonly Key _key;

    private Ed25519KeyPair(Key key)
    {
        _key = key;
        PublicKey = new Key32(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
    }

    /// <summary>The raw public key.</summary>
    public Key32 PublicKey { get; }

    /// <summary>Imports a key pair from its 32-byte seed.</summary>
    /// <exception cref="ArgumentException">The seed isn't 32 bytes long.</exception>
    public static Ed25519KeyPair FromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32)
        {
            throw new ArgumentException("An Ed25519 seed is 32 bytes.", nameof(seed));
        }

        return new Ed25519KeyPair(Key.Import(SignatureAlgorithm.Ed25519, seed, KeyBlobFormat.RawPrivateKey));
    }

    /// <summary>A new random key pair (for new devices and identities).</summary>
    public static Ed25519KeyPair Generate()
    {
        return new Ed25519KeyPair(Key.Create(SignatureAlgorithm.Ed25519));
    }

    /// <summary>Signs <c>tag || 0x00 || payload</c> (SPEC §2.3).</summary>
    public SignatureValue Sign(string tag, ReadOnlySpan<byte> payload)
    {
        return new SignatureValue(SignRaw(SigningInput.Build(tag, payload)));
    }

    /// <summary>Signs a raw message without domain separation. Only for published test vectors.</summary>
    internal byte[] SignRaw(ReadOnlySpan<byte> message)
    {
        return SignatureAlgorithm.Ed25519.Sign(_key, message);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _key.Dispose();
    }
}

/// <summary>Strict Ed25519 verification with domain separation (SPEC §2.1, §2.3).</summary>
public static class Ed25519Verifier
{
    /// <summary>
    /// Verifies a signature over <c>tag || 0x00 || payload</c>. Strict: libsodium rejects a non-canonical <c>S</c>,
    /// and a small-order or non-canonical public key or <c>R</c>.
    /// </summary>
    public static bool Verify(Key32 publicKey, string tag, ReadOnlySpan<byte> payload, SignatureValue signature)
    {
        if (!NSec.Cryptography.PublicKey.TryImport(SignatureAlgorithm.Ed25519, publicKey.Span, KeyBlobFormat.RawPublicKey, out NSec.Cryptography.PublicKey? key) || key is null)
        {
            return false;
        }

        return SignatureAlgorithm.Ed25519.Verify(key, SigningInput.Build(tag, payload), signature.Bytes);
    }
}
