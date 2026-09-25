// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using NSec.Cryptography;

namespace BitBook.Core.Crypto;

/// <summary>X25519 for device KEM keys (SPEC §3.3), through NSec (libsodium).</summary>
public static class X25519
{
    /// <summary>The public key of a 32-byte X25519 secret (clamped, as libsodium does).</summary>
    /// <exception cref="ArgumentException">The secret isn't 32 bytes long.</exception>
    public static Key32 PublicKeyFromSecret(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != 32)
        {
            throw new ArgumentException("An X25519 secret is 32 bytes.", nameof(secret));
        }

        using Key key = Key.Import(KeyAgreementAlgorithm.X25519, secret, KeyBlobFormat.RawPrivateKey);
        return new Key32(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
    }
}
