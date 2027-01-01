// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

namespace BitBook.Core.Crypto;

/// <summary>
/// HPKE (RFC 9180) base mode with the one suite BitBook uses (SPEC §12.2): DHKEM(X25519, HKDF-SHA256), HKDF-SHA256,
/// ChaCha20-Poly1305 (KEM <c>0x0020</c>, KDF <c>0x0001</c>, AEAD <c>0x0003</c>), single-shot (sequence 0). It's the
/// standard construction composed from NSec's (libsodium's) X25519, HKDF-SHA256 and ChaCha20-Poly1305, verified
/// against RFC 9180 Appendix A.2 (V10); no primitive is implemented here.
/// </summary>
public static class Hpke
{
    /// <summary>The length of the encapsulated key (an X25519 public key).</summary>
    public const int EncLength = 32;

    /// <summary>The AEAD tag length (the ciphertext is this much longer than the plaintext).</summary>
    public const int TagLength = 16;

    private const int SecretLength = 32;
    private const int NonceLength = 12;

    private static readonly byte[] Version = Encoding.ASCII.GetBytes("HPKE-v1");
    private static readonly byte[] KemSuite = [.. "KEM"u8, 0x00, 0x20];
    private static readonly byte[] HpkeSuite = [.. "HPKE"u8, 0x00, 0x20, 0x00, 0x01, 0x00, 0x03];

    /// <summary>
    /// Whether anything can be encrypted to <paramref name="recipient"/>: not to a low-order point, which someone can put into
    /// their device list but nobody has the secret of (RFC 9180 §7.1.4).
    /// </summary>
    public static bool CanSealTo(ReadOnlySpan<byte> recipient)
    {
        if (recipient.Length != EncLength)
        {
            return false;
        }

        using Key ephemeral = Key.Create(KeyAgreementAlgorithm.X25519);
        if (Agree(ephemeral, recipient) is not { } shared)
        {
            return false;
        }

        CryptographicOperations.ZeroMemory(shared);
        return true;
    }

    /// <summary>Encrypts <paramref name="plaintext"/> to the X25519 key <paramref name="recipient"/> with a fresh ephemeral key.</summary>
    /// <returns>The encapsulated key and the ciphertext.</returns>
    public static (byte[] Enc, byte[] Ciphertext) Seal(ReadOnlySpan<byte> recipient, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext)
    {
        byte[] ephemeral = RandomNumberGenerator.GetBytes(SecretLength);
        try
        {
            return Seal(recipient, info, aad, plaintext, ephemeral);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ephemeral);
        }
    }

    /// <summary>
    /// Opens what <see cref="Seal(ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>
    /// made, with the recipient's X25519 secret. False if it wasn't sealed to this key, or was changed.
    /// </summary>
    public static bool TryOpen(ReadOnlySpan<byte> recipientSecret, ReadOnlySpan<byte> enc, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext, [NotNullWhen(true)] out byte[]? plaintext)
    {
        plaintext = null;
        if (recipientSecret.Length != SecretLength || enc.Length != EncLength || ciphertext.Length < TagLength)
        {
            return false;
        }

        using Key recipientKey = Key.Import(KeyAgreementAlgorithm.X25519, recipientSecret, KeyBlobFormat.RawPrivateKey);
        byte[] recipientPublic = recipientKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        if (Agree(recipientKey, enc) is not byte[] dh)
        {
            return false;
        }

        byte[] kemContext = [.. enc, .. recipientPublic];
        (byte[] key, byte[] nonce) = Schedule(dh, kemContext, info);
        try
        {
            using Key aeadKey = Key.Import(AeadAlgorithm.ChaCha20Poly1305, key, KeyBlobFormat.RawSymmetricKey);
            plaintext = AeadAlgorithm.ChaCha20Poly1305.Decrypt(aeadKey, nonce, aad, ciphertext);
            return plaintext is not null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Deterministic sealing with a given ephemeral secret: for test vectors only.</summary>
    internal static (byte[] Enc, byte[] Ciphertext) Seal(ReadOnlySpan<byte> recipient, ReadOnlySpan<byte> info, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> ephemeralSecret)
    {
        if (recipient.Length != EncLength)
        {
            throw new ArgumentException("An X25519 public key is 32 bytes.", nameof(recipient));
        }

        using Key ephemeral = Key.Import(KeyAgreementAlgorithm.X25519, ephemeralSecret, KeyBlobFormat.RawPrivateKey);
        byte[] enc = ephemeral.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        byte[] dh = Agree(ephemeral, recipient) ?? throw new CryptographicException("The recipient's key is a low-order point.");
        byte[] kemContext = [.. enc, .. recipient];
        (byte[] key, byte[] nonce) = Schedule(dh, kemContext, info);
        try
        {
            using Key aeadKey = Key.Import(AeadAlgorithm.ChaCha20Poly1305, key, KeyBlobFormat.RawSymmetricKey);
            return (enc, AeadAlgorithm.ChaCha20Poly1305.Encrypt(aeadKey, nonce, aad, plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// DHKEM's ExtractAndExpand and the base-mode key schedule (RFC 9180 §4.1, §5.1): the AEAD key and base nonce.
    /// The DH output and every intermediate secret are zeroed.
    /// </summary>
    internal static (byte[] Key, byte[] Nonce) Schedule(byte[] dh, ReadOnlySpan<byte> kemContext, ReadOnlySpan<byte> info)
    {
        byte[] eaePrk = LabeledExtract(KemSuite, [], "eae_prk"u8, dh);
        CryptographicOperations.ZeroMemory(dh);
        byte[] shared = LabeledExpand(KemSuite, eaePrk, "shared_secret"u8, kemContext, SecretLength);
        CryptographicOperations.ZeroMemory(eaePrk);

        byte[] context = [0x00, .. LabeledExtract(HpkeSuite, [], "psk_id_hash"u8, []), .. LabeledExtract(HpkeSuite, [], "info_hash"u8, info)];
        byte[] secret = LabeledExtract(HpkeSuite, shared, "secret"u8, []);
        CryptographicOperations.ZeroMemory(shared);
        byte[] key = LabeledExpand(HpkeSuite, secret, "key"u8, context, SecretLength);
        byte[] nonce = LabeledExpand(HpkeSuite, secret, "base_nonce"u8, context, NonceLength);
        CryptographicOperations.ZeroMemory(secret);
        return (key, nonce);
    }

    /// <summary>The raw X25519 output, or null for a low-order point (an all-zero result, which RFC 9180 refuses).</summary>
    private static byte[]? Agree(Key key, ReadOnlySpan<byte> otherPublic)
    {
        if (!PublicKey.TryImport(KeyAgreementAlgorithm.X25519, otherPublic, KeyBlobFormat.RawPublicKey, out PublicKey? other) || other is null)
        {
            return null;
        }

        using SharedSecret? shared = KeyAgreementAlgorithm.X25519.Agree(key, other, new SharedSecretCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        return shared?.Export(SharedSecretBlobFormat.RawSharedSecret);
    }

    private static byte[] LabeledExtract(ReadOnlySpan<byte> suite, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> label, ReadOnlySpan<byte> ikm)
    {
        byte[] labeled = [.. Version, .. suite, .. label, .. ikm];
        try
        {
            return KeyDerivationAlgorithm.HkdfSha256.Extract(labeled, salt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labeled);
        }
    }

    private static byte[] LabeledExpand(ReadOnlySpan<byte> suite, ReadOnlySpan<byte> prk, ReadOnlySpan<byte> label, ReadOnlySpan<byte> info, int length)
    {
        byte[] labeled = [(byte)(length >> 8), (byte)length, .. Version, .. suite, .. label, .. info];
        return KeyDerivationAlgorithm.HkdfSha256.Expand(prk, labeled, length);
    }
}
