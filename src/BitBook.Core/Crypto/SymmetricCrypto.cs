// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Encodings;
using NSec.Cryptography;

namespace BitBook.Core.Crypto;

/// <summary>Argon2id passphrase key derivation, pinned as SPEC §3.4 requires (libsodium <c>crypto_pwhash</c>).</summary>
public static class PassphraseKdf
{
    /// <summary>The salt length in bytes.</summary>
    public const int SaltLength = 16;

    /// <summary>The default number of passes (SPEC §3.4).</summary>
    public const int DefaultOps = 3;

    /// <summary>The default memory in KiB, 256 MiB (SPEC §3.4).</summary>
    public const int DefaultMemKib = 262_144;

    /// <summary>The minimum number of passes a key file may use (SPEC §3.4).</summary>
    public const int MinOps = 2;

    /// <summary>The minimum memory in KiB a key file may use, 64 MiB (SPEC §3.4).</summary>
    public const int MinMemKib = 65_536;

    /// <summary>
    /// Derives a 32-byte wrapping key with Argon2id version 0x13, parallelism 1, from a passphrase and a 16-byte salt.
    /// The passphrase is NFC-normalized first (SPEC §3.4, erratum E2), so the same visible passphrase always gives
    /// the same key on every system.
    /// </summary>
    /// <exception cref="ArgumentException">The salt isn't 16 bytes, or the parameters are below the SPEC minimums.</exception>
    public static Key32 Derive(string passphrase, ReadOnlySpan<byte> salt, int ops, int memKib)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        if (salt.Length != SaltLength)
        {
            throw new ArgumentException($"The salt is {SaltLength} bytes.", nameof(salt));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(ops, MinOps);
        ArgumentOutOfRangeException.ThrowIfLessThan(memKib, MinMemKib);

        Argon2Parameters parameters = new()
        {
            DegreeOfParallelism = 1,
            MemorySize = memKib,
            NumberOfPasses = ops,
        };
        PasswordBasedKeyDerivationAlgorithm argon = PasswordBasedKeyDerivationAlgorithm.Argon2id(parameters);
        // Pass explicit UTF-8 bytes: NSec's string overload hashes the UTF-16 code units, which no other
        // implementation would reproduce (found by the argon2-cffi vector in KeyTests).
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(passphrase.Normalize(System.Text.NormalizationForm.FormC));
        try
        {
            return new Key32(argon.DeriveBytes(utf8, salt, Key32.Length));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(utf8);
        }
    }
}

/// <summary>XChaCha20-Poly1305 (IETF) authenticated encryption, through NSec (SPEC §2.1).</summary>
public static class XChaCha20Poly1305
{
    /// <summary>The nonce length in bytes.</summary>
    public const int NonceLength = 24;

    /// <summary>The authentication tag length in bytes.</summary>
    public const int TagLength = 16;

    /// <summary>Encrypts <paramref name="plaintext"/>. The result is the ciphertext followed by the 16-byte tag.</summary>
    /// <exception cref="ArgumentException">The nonce isn't 24 bytes long.</exception>
    public static byte[] Encrypt(Key32 key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext)
    {
        CheckNonce(nonce);
        using Key aeadKey = Import(key);
        return AeadAlgorithm.XChaCha20Poly1305.Encrypt(aeadKey, nonce, associatedData, plaintext);
    }

    /// <summary>Decrypts and authenticates. Returns <see langword="false"/> if anything was tampered with.</summary>
    /// <exception cref="ArgumentException">The nonce isn't 24 bytes long.</exception>
    public static bool TryDecrypt(Key32 key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext, [NotNullWhen(true)] out byte[]? plaintext)
    {
        CheckNonce(nonce);
        using Key aeadKey = Import(key);
        plaintext = AeadAlgorithm.XChaCha20Poly1305.Decrypt(aeadKey, nonce, associatedData, ciphertext);
        return plaintext is not null;
    }

    private static Key Import(Key32 key)
    {
        return Key.Import(AeadAlgorithm.XChaCha20Poly1305, key.Span, KeyBlobFormat.RawSymmetricKey);
    }

    private static void CheckNonce(ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != NonceLength)
        {
            throw new ArgumentException($"The nonce is {NonceLength} bytes.", nameof(nonce));
        }
    }
}
