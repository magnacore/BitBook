// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Keys;

/// <summary>Argon2id cost parameters of a key file (SPEC §3.4).</summary>
/// <param name="Ops">The number of passes (at least <see cref="PassphraseKdf.MinOps"/>).</param>
/// <param name="MemKib">The memory in KiB (at least <see cref="PassphraseKdf.MinMemKib"/>).</param>
public sealed record KdfSettings(int Ops, int MemKib)
{
    /// <summary>The SPEC defaults: 3 passes, 256 MiB.</summary>
    public static KdfSettings Default { get; } = new(PassphraseKdf.DefaultOps, PassphraseKdf.DefaultMemKib);
}

/// <summary>A device's three secrets (SPEC §3.3). Dispose to zero them.</summary>
public sealed class DeviceSecrets : IDisposable
{
    private const int SeedLength = 32;
    private readonly byte[] _all;

    private DeviceSecrets(byte[] all)
    {
        _all = all;
    }

    /// <summary>The Iroh endpoint key seed (Ed25519).</summary>
    public ReadOnlySpan<byte> EndpointSeed => _all.AsSpan(0, SeedLength);

    /// <summary>The content signing key seed (Ed25519).</summary>
    public ReadOnlySpan<byte> SigningSeed => _all.AsSpan(SeedLength, SeedLength);

    /// <summary>The KEM secret (X25519).</summary>
    public ReadOnlySpan<byte> KemSecret => _all.AsSpan(2 * SeedLength, SeedLength);

    /// <summary>The key-file plaintext: <c>endpoint_seed (32) || signing_seed (32) || kem_secret (32)</c>.</summary>
    internal ReadOnlySpan<byte> Plaintext => _all;

    /// <summary>New random secrets from the OS CSPRNG.</summary>
    public static DeviceSecrets Generate()
    {
        return new DeviceSecrets(RandomNumberGenerator.GetBytes(3 * SeedLength));
    }

    /// <summary>Secrets from their three parts (copied).</summary>
    /// <exception cref="ArgumentException">A part isn't 32 bytes long.</exception>
    public static DeviceSecrets FromParts(ReadOnlySpan<byte> endpointSeed, ReadOnlySpan<byte> signingSeed, ReadOnlySpan<byte> kemSecret)
    {
        if (endpointSeed.Length != SeedLength || signingSeed.Length != SeedLength || kemSecret.Length != SeedLength)
        {
            throw new ArgumentException("Each device secret is 32 bytes.");
        }

        return new DeviceSecrets([.. endpointSeed, .. signingSeed, .. kemSecret]);
    }

    internal static DeviceSecrets FromPlaintext(byte[] plaintext)
    {
        return plaintext.Length == 3 * SeedLength ? new DeviceSecrets(plaintext) : throw new ArgumentException("A device-key plaintext is 96 bytes.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_all);
    }
}

/// <summary>How a <c>device-key.enc</c> is protected (SPEC §3.4 table): <c>kdf.alg</c> and its wrapping key.</summary>
public abstract class DeviceKeyProtection
{
    private DeviceKeyProtection()
    {
    }

    /// <summary>The <c>kdf.alg</c> value.</summary>
    public abstract string Algorithm { get; }

    /// <summary>Argon2id of a passphrase (<c>unlock.mode = passphrase</c>).</summary>
    public sealed class Passphrase(string passphrase, KdfSettings? settings = null) : DeviceKeyProtection
    {
        /// <inheritdoc />
        public override string Algorithm => "argon2id";

        internal string Value { get; } = passphrase ?? throw new ArgumentNullException(nameof(passphrase));

        internal KdfSettings Settings { get; } = settings ?? KdfSettings.Default;
    }

    /// <summary>Derived from the identity seed (<c>derive_key("bitbook/v1/device-key-wrap", identity_seed)</c>).</summary>
    public sealed class Identity : DeviceKeyProtection
    {
        /// <summary>Uses the identity seed (copied).</summary>
        public Identity(ReadOnlySpan<byte> identitySeed)
        {
            if (identitySeed.Length != 32)
            {
                throw new ArgumentException("The identity seed is 32 bytes.", nameof(identitySeed));
            }

            WrappingKey = Hashing.DeriveKey(DomainTags.DeviceKeyWrap, identitySeed);
        }

        /// <inheritdoc />
        public override string Algorithm => "identity";

        internal Key32 WrappingKey { get; }
    }

    /// <summary>A random key held by the OS keyring (<c>unlock.mode = keyring</c>).</summary>
    /// <param name="wrappingKey">The 32-byte key from the keyring.</param>
    public sealed class Keyring(Key32 wrappingKey) : DeviceKeyProtection
    {
        /// <inheritdoc />
        public override string Algorithm => "keyring";

        internal Key32 WrappingKey { get; } = wrappingKey;
    }

    /// <summary>No encryption, for unattended headless nodes with 0600 permissions (<c>unlock.mode = plaintext</c>).</summary>
    public sealed class None : DeviceKeyProtection
    {
        /// <inheritdoc />
        public override string Algorithm => "none";
    }
}

/// <summary>
/// <c>identity/identity.key.enc</c> and <c>identity/device-key.enc</c> (SPEC §3.4): the 32-byte identity seed under a
/// passphrase, and a device's secrets under one of four protections, plus the unencrypted machine binding.
/// </summary>
public static class KeyFiles
{
    private const string AeadAlgorithm = "xchacha20poly1305";

    /// <summary>Encrypts an identity seed with a passphrase (fresh random salt and nonce).</summary>
    public static byte[] CreateIdentityKeyFile(ReadOnlySpan<byte> identitySeed, string passphrase, KdfSettings? settings = null)
    {
        return CreateIdentityKeyFile(identitySeed, passphrase, settings ?? KdfSettings.Default,
            RandomNumberGenerator.GetBytes(PassphraseKdf.SaltLength), RandomNumberGenerator.GetBytes(XChaCha20Poly1305.NonceLength));
    }

    /// <summary>Deterministic variant for test vectors. Never reuse a salt or nonce for real keys.</summary>
    internal static byte[] CreateIdentityKeyFile(ReadOnlySpan<byte> identitySeed, string passphrase, KdfSettings settings, byte[] salt, byte[] nonce)
    {
        if (identitySeed.Length != 32)
        {
            throw new ArgumentException("The identity seed is 32 bytes.", nameof(identitySeed));
        }

        Key32 key = PassphraseKdf.Derive(passphrase, salt, settings.Ops, settings.MemKib);
        byte[] ciphertext = XChaCha20Poly1305.Encrypt(key, nonce, Encoding.UTF8.GetBytes(DomainTags.IdentityKeyAad), identitySeed);
        return Jcs.SerializeUtf8(Document("identity-key", Argon2Kdf(settings, salt), Aead(nonce), ("ciphertext", Base64Url.Encode(ciphertext)), machine: null));
    }

    /// <summary>Decrypts an identity key file. Fails on a wrong passphrase or any tampering.</summary>
    public static bool TryOpenIdentityKeyFile(ReadOnlySpan<byte> file, string passphrase, [NotNullWhen(true)] out byte[]? identitySeed, [NotNullWhen(false)] out string? error)
    {
        identitySeed = null;
        if (!TryReadDocument(file, "identity-key", out JsonObject? doc, out error)
            || !TryReadArgon2(doc, out KdfSettings? settings, out byte[]? salt, out error)
            || !TryReadCiphertext(doc, out byte[]? nonce, out byte[]? ciphertext, out error))
        {
            return false;
        }

        Key32 key = PassphraseKdf.Derive(passphrase, salt, settings.Ops, settings.MemKib);
        if (!XChaCha20Poly1305.TryDecrypt(key, nonce, Encoding.UTF8.GetBytes(DomainTags.IdentityKeyAad), ciphertext, out byte[]? plaintext) || plaintext.Length != 32)
        {
            error = "wrong passphrase, or the file was modified";
            return false;
        }

        identitySeed = plaintext;
        return true;
    }

    /// <summary>Encrypts a device's secrets with a protection (fresh random salt and nonce) and a machine binding.</summary>
    public static byte[] CreateDeviceKeyFile(DeviceSecrets secrets, DeviceKeyProtection protection, HashValue machine)
    {
        return CreateDeviceKeyFile(secrets, protection, machine,
            RandomNumberGenerator.GetBytes(PassphraseKdf.SaltLength), RandomNumberGenerator.GetBytes(XChaCha20Poly1305.NonceLength));
    }

    /// <summary>Deterministic variant for test vectors. Never reuse a salt or nonce for real keys.</summary>
    internal static byte[] CreateDeviceKeyFile(DeviceSecrets secrets, DeviceKeyProtection protection, HashValue machine, byte[] salt, byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(protection);
        byte[] ad = Encoding.UTF8.GetBytes(DomainTags.DeviceKeyAad);
        JsonObject document = protection switch
        {
            DeviceKeyProtection.Passphrase p => Encrypted(Argon2Kdf(p.Settings, salt), PassphraseKdf.Derive(p.Value, salt, p.Settings.Ops, p.Settings.MemKib)),
            DeviceKeyProtection.Identity i => Encrypted(SimpleKdf("identity"), i.WrappingKey),
            DeviceKeyProtection.Keyring k => Encrypted(SimpleKdf("keyring"), k.WrappingKey),
            DeviceKeyProtection.None => Document("device-key", SimpleKdf("none"), aead: null, ("plaintext", Base64Url.Encode(secrets.Plaintext)), machine),
            _ => throw new ArgumentException("Unknown protection.", nameof(protection)),
        };
        return Jcs.SerializeUtf8(document);

        JsonObject Encrypted(JsonObject kdf, Key32 key)
        {
            byte[] ciphertext = XChaCha20Poly1305.Encrypt(key, nonce, ad, secrets.Plaintext);
            return Document("device-key", kdf, Aead(nonce), ("ciphertext", Base64Url.Encode(ciphertext)), machine);
        }
    }

    /// <summary>
    /// Reads a device key file's <c>kdf.alg</c> and machine binding without decrypting, so the daemon can check the
    /// binding before it connects (SPEC §3.7) and knows which unlock to ask for.
    /// </summary>
    public static bool TryReadDeviceKeyHeader(ReadOnlySpan<byte> file, [NotNullWhen(true)] out string? kdfAlgorithm, out HashValue machine, [NotNullWhen(false)] out string? error)
    {
        kdfAlgorithm = null;
        machine = default;
        if (!TryReadDocument(file, "device-key", out JsonObject? doc, out error))
        {
            return false;
        }

        if (!HashValue.TryParse(doc.GetString("machine"), out machine))
        {
            error = "missing or malformed machine binding";
            return false;
        }

        if (!doc.TryGet("kdf", out JsonValue? kdf) || kdf is not JsonObject kdfObject || kdfObject.GetString("alg") is not string alg)
        {
            error = "missing kdf";
            return false;
        }

        kdfAlgorithm = alg;
        return true;
    }

    /// <summary>Decrypts a device key file with the protection its <c>kdf.alg</c> names.</summary>
    public static bool TryOpenDeviceKeyFile(ReadOnlySpan<byte> file, DeviceKeyProtection protection, [NotNullWhen(true)] out DeviceSecrets? secrets, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(protection);
        secrets = null;
        if (!TryReadDeviceKeyHeader(file, out string? alg, out _, out error))
        {
            return false;
        }

        if (!string.Equals(alg, protection.Algorithm, StringComparison.Ordinal))
        {
            error = $"the file uses kdf '{alg}', not '{protection.Algorithm}'";
            return false;
        }

        TryReadDocument(file, "device-key", out JsonObject? doc, out _);
        if (protection is DeviceKeyProtection.None)
        {
            if (!Base64Url.TryDecode(doc!.GetString("plaintext"), out byte[]? plain) || plain.Length != 96)
            {
                error = "missing or malformed plaintext";
                return false;
            }

            secrets = DeviceSecrets.FromPlaintext(plain);
            return true;
        }

        Key32 key;
        switch (protection)
        {
            case DeviceKeyProtection.Passphrase p:
                if (!TryReadArgon2(doc!, out KdfSettings? settings, out byte[]? salt, out error))
                {
                    return false;
                }

                key = PassphraseKdf.Derive(p.Value, salt, settings.Ops, settings.MemKib);
                break;
            case DeviceKeyProtection.Identity i:
                key = i.WrappingKey;
                break;
            case DeviceKeyProtection.Keyring k:
                key = k.WrappingKey;
                break;
            default:
                error = "unknown protection";
                return false;
        }

        if (!TryReadCiphertext(doc!, out byte[]? nonce, out byte[]? ciphertext, out error))
        {
            return false;
        }

        if (!XChaCha20Poly1305.TryDecrypt(key, nonce, Encoding.UTF8.GetBytes(DomainTags.DeviceKeyAad), ciphertext, out byte[]? plaintext) || plaintext.Length != 96)
        {
            error = "wrong key, or the file was modified";
            return false;
        }

        secrets = DeviceSecrets.FromPlaintext(plaintext);
        return true;
    }

    /// <summary>
    /// The same file with a new machine binding ("I moved this folder here", SPEC §3.7). The binding isn't encrypted,
    /// so no unlock is needed.
    /// </summary>
    public static byte[] WithMachine(ReadOnlySpan<byte> file, HashValue machine)
    {
        if (!TryReadDocument(file, "device-key", out JsonObject? doc, out string? error))
        {
            throw new InvalidDataException(error);
        }

        return Jcs.SerializeUtf8(doc.With("machine", new JsonString(machine.ToString())));
    }

    private static JsonObject Document(string type, JsonObject kdf, JsonObject? aead, (string Name, string Value) payload, HashValue? machine)
    {
        List<KeyValuePair<string, JsonValue>> members =
        [
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString(type)),
            new("kdf", kdf),
        ];
        if (aead is not null)
        {
            members.Add(new("aead", aead));
        }

        members.Add(new(payload.Name, new JsonString(payload.Value)));
        if (machine is HashValue m)
        {
            members.Add(new("machine", new JsonString(m.ToString())));
        }

        return new JsonObject(members);
    }

    private static JsonObject Argon2Kdf(KdfSettings settings, byte[] salt)
    {
        return new JsonObject([
            new("alg", new JsonString("argon2id")),
            new("ops", new JsonInt(settings.Ops)),
            new("mem_kib", new JsonInt(settings.MemKib)),
            new("salt", new JsonString(Base64Url.Encode(salt))),
        ]);
    }

    private static JsonObject SimpleKdf(string alg)
    {
        return new JsonObject([new("alg", new JsonString(alg))]);
    }

    private static JsonObject Aead(byte[] nonce)
    {
        return new JsonObject([new("alg", new JsonString(AeadAlgorithm)), new("nonce", new JsonString(Base64Url.Encode(nonce)))]);
    }

    private static bool TryReadDocument(ReadOnlySpan<byte> file, string type, [NotNullWhen(true)] out JsonObject? doc, [NotNullWhen(false)] out string? error)
    {
        doc = null;
        if (!StrictJson.TryParse(file, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject obj || obj.GetInt("format") != ProtocolConstants.FormatVersion || obj.GetString("type") != type)
        {
            error = $"not a format-1 {type} file";
            return false;
        }

        doc = obj;
        return true;
    }

    private static bool TryReadArgon2(JsonObject doc, [NotNullWhen(true)] out KdfSettings? settings, [NotNullWhen(true)] out byte[]? salt, [NotNullWhen(false)] out string? error)
    {
        settings = null;
        salt = null;
        if (!doc.TryGet("kdf", out JsonValue? kdf) || kdf is not JsonObject k || k.GetString("alg") != "argon2id"
            || k.GetInt("ops") is not long ops || k.GetInt("mem_kib") is not long mem
            || !Base64Url.TryDecode(k.GetString("salt"), out salt) || salt.Length != PassphraseKdf.SaltLength)
        {
            error = "missing or malformed argon2id parameters";
            return false;
        }

        if (ops < PassphraseKdf.MinOps || mem < PassphraseKdf.MinMemKib || ops > 64 || mem > 4 * 1024 * 1024)
        {
            error = "argon2id parameters outside the allowed range";
            return false;
        }

        settings = new KdfSettings((int)ops, (int)mem);
        error = null;
        return true;
    }

    private static bool TryReadCiphertext(JsonObject doc, [NotNullWhen(true)] out byte[]? nonce, [NotNullWhen(true)] out byte[]? ciphertext, [NotNullWhen(false)] out string? error)
    {
        nonce = null;
        ciphertext = null;
        if (!doc.TryGet("aead", out JsonValue? aead) || aead is not JsonObject a || a.GetString("alg") != AeadAlgorithm
            || !Base64Url.TryDecode(a.GetString("nonce"), out nonce) || nonce.Length != XChaCha20Poly1305.NonceLength
            || !Base64Url.TryDecode(doc.GetString("ciphertext"), out ciphertext))
        {
            error = "missing or malformed aead or ciphertext";
            return false;
        }

        error = null;
        return true;
    }
}
