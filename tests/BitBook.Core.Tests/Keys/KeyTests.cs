// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;

namespace BitBook.Core.Tests.Keys;

/// <summary>Recovery phrase, machine binding and key files (SPEC §3.1, §3.4).</summary>
public sealed class KeyTests
{
    private const string Passphrase = "correct horse battery staple";

    private static readonly JsonElement Keys = TestVectors.Json("keys.json");
    private static readonly JsonElement Derive = TestVectors.Json("derive.json");
    private static readonly KdfSettings Fast = new(PassphraseKdf.MinOps, PassphraseKdf.MinMemKib);
    private static readonly byte[] Salt = [.. Enumerable.Range(0, 16).Select(i => (byte)i)];
    private static readonly byte[] Nonce1 = [.. Enumerable.Range(0x10, 24).Select(i => (byte)i)];
    private static readonly byte[] Nonce2 = [.. Enumerable.Range(0x30, 24).Select(i => (byte)i)];

    [Fact]
    public void RecoveryPhraseVectorsRoundTrip()
    {
        foreach (JsonElement c in TestVectors.Json("encodings.json").GetProperty("bip39").EnumerateArray())
        {
            byte[] entropy = c.Hex("entropy_hex");
            Assert.Equal(c.Str("mnemonic"), RecoveryPhrase.FromEntropy(entropy));
            Assert.True(RecoveryPhrase.TryParse(c.Str("mnemonic"), out byte[]? back, out string? error), error);
            Assert.Equal(entropy, back);
        }
    }

    [Fact]
    public void RecoveryPhraseForgivesCaseAndSpacingButNothingElse()
    {
        string phrase = Keys.GetProperty("users")[0].GetProperty("identity").Str("mnemonic");
        Assert.True(RecoveryPhrase.TryParse("  " + phrase.ToUpperInvariant().Replace(" ", "   \n", StringComparison.Ordinal) + " ", out _, out _));

        string[] words = phrase.Split(' ');
        (words[0], words[1]) = (words[1], words[0]);
        Assert.False(RecoveryPhrase.TryParse(string.Join(' ', words), out _, out string? swapped));
        Assert.Contains("checksum", swapped, StringComparison.Ordinal);
        Assert.False(RecoveryPhrase.TryParse(string.Join(' ', phrase.Split(' ')[..12]), out _, out _));
        Assert.False(RecoveryPhrase.TryParse(phrase.Replace(phrase.Split(' ')[0], "bitbook", StringComparison.Ordinal), out _, out _));
    }

    [Fact]
    public void MachineBindingMatchesVectors()
    {
        foreach (JsonElement c in Derive.GetProperty("machine_binding").EnumerateArray())
        {
            Assert.Equal(c.Str("machine"), MachineBinding.Compute(c.Str("os_machine_id"), c.Hex("installation_id_hex")).ToString());
        }
    }

    [Fact]
    public void InstallationIdIsCreatedOnceAsLowercaseHex()
    {
        string path = Path.Combine(Path.GetTempPath(), "bitbook-tests", Guid.NewGuid().ToString("N"), "installation-id");
        try
        {
            byte[] first = MachineBinding.LoadOrCreateInstallationId(path);
            Assert.Equal(Convert.ToHexStringLower(first), File.ReadAllText(path));
            Assert.Equal(first, MachineBinding.LoadOrCreateInstallationId(path));
            File.WriteAllText(path, Convert.ToHexStringLower(first) + "\n");
            Assert.Equal(first, MachineBinding.LoadOrCreateInstallationId(path));
            File.WriteAllText(path, "NOT HEX");
            Assert.Throws<InvalidDataException>(() => MachineBinding.LoadOrCreateInstallationId(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Theory]
    [InlineData(Passphrase, 2, "c05ce4c4dd7e0e45ee6011cc59d068ade47df1b01fc0cf9cd4678bdf68a5b7b0")]
    [InlineData("Zoë's passphrase 🔑", 3, "9f840f7f95e434a08f3a76e09164939c869f589ed73f775693545058cc7405b4")]
    public void Argon2idMatchesTheReferenceImplementation(string passphrase, int ops, string expectedHex)
    {
        // Expected values from argon2-cffi (the reference Argon2 C code), independent of libsodium.
        Assert.Equal(expectedHex, PassphraseKdf.Derive(passphrase, Salt, ops, PassphraseKdf.MinMemKib).ToHex());
    }

    [Fact]
    public void PassphrasesAreNfcNormalized()
    {
        string composed = "café";
        string decomposed = "café";
        Assert.NotEqual(composed, decomposed);
        Assert.Equal(PassphraseKdf.Derive(composed, Salt, Fast.Ops, Fast.MemKib), PassphraseKdf.Derive(decomposed, Salt, Fast.Ops, Fast.MemKib));
    }

    [Fact]
    public void IdentityKeyFileMatchesTheIndependentGoldenValue()
    {
        byte[] seed = Keys.GetProperty("users")[0].GetProperty("identity").Hex("seed_hex");
        byte[] file = KeyFiles.CreateIdentityKeyFile(seed, Passphrase, Fast, Salt, Nonce1);

        // Ciphertext from Python (argon2-cffi for the key, PyNaCl for XChaCha20-Poly1305).
        string expected = "{\"aead\":{\"alg\":\"xchacha20poly1305\",\"nonce\":\"EBESExQVFhcYGRobHB0eHyAhIiMkJSYn\"},"
            + "\"ciphertext\":\"4xbROnWsaFgfT2wm-4eWL7lzqVPpqRdCNNm1MDPnE6ee9xpjHoY8rusLC6WRowOW\","
            + "\"format\":1,\"kdf\":{\"alg\":\"argon2id\",\"mem_kib\":65536,\"ops\":2,\"salt\":\"AAECAwQFBgcICQoLDA0ODw\"},\"type\":\"identity-key\"}";
        Assert.Equal(expected, Encoding.UTF8.GetString(file));

        Assert.True(KeyFiles.TryOpenIdentityKeyFile(file, Passphrase, out byte[]? back, out string? error), error);
        Assert.Equal(seed, back);
        Assert.False(KeyFiles.TryOpenIdentityKeyFile(file, "wrong", out _, out _));
    }

    [Fact]
    public void IdentityWrappedDeviceKeyFileMatchesTheIndependentGoldenValue()
    {
        JsonElement a = Keys.GetProperty("users")[0];
        JsonElement laptop = a.GetProperty("devices")[0];
        using DeviceSecrets secrets = DeviceSecrets.FromParts(
            laptop.GetProperty("endpoint").Hex("seed_hex"), laptop.GetProperty("signing").Hex("seed_hex"), laptop.GetProperty("kem").Hex("secret_hex"));
        DeviceKeyProtection.Identity protection = new(a.GetProperty("identity").Hex("seed_hex"));
        Assert.Equal(Derive.GetProperty("device_key_wrap").Str("output_hex"), protection.WrappingKey.ToHex());

        HashValue machine = HashValue.Parse(Derive.GetProperty("machine_binding")[0].Str("machine"));
        byte[] file = KeyFiles.CreateDeviceKeyFile(secrets, protection, machine, Salt, Nonce2);
        using JsonDocument parsed = JsonDocument.Parse(file);
        Assert.Equal(
            "5D4X9e0OpclioClbCdUq9XZiiLguFO1NSTrzaFmQe7zfMe_iYO8pPkAH6KmoBUvx4gXaVNT7dyys61tD6E_Lq5OCTIEcDKECPJ04Zs0DWrKrQK2Z8452G3lK835XM2zc_eM2OATVSQZ3ULs6v3W4mg",
            parsed.RootElement.Str("ciphertext"));

        Assert.True(KeyFiles.TryReadDeviceKeyHeader(file, out string? alg, out HashValue readMachine, out string? error), error);
        Assert.Equal("identity", alg);
        Assert.Equal(machine, readMachine);
        Assert.True(KeyFiles.TryOpenDeviceKeyFile(file, protection, out DeviceSecrets? opened, out error), error);
        using (opened)
        {
            Assert.Equal(secrets.SigningSeed.ToArray(), opened.SigningSeed.ToArray());
            Assert.Equal(secrets.KemSecret.ToArray(), opened.KemSecret.ToArray());
        }
    }

    [Fact]
    public void EveryDeviceKeyProtectionRoundTripsAndRejectsTheWrongKey()
    {
        using DeviceSecrets secrets = DeviceSecrets.Generate();
        HashValue machine = MachineBinding.Compute("test-machine", new byte[16]);
        DeviceKeyProtection[] protections =
        [
            new DeviceKeyProtection.Passphrase(Passphrase, Fast),
            new DeviceKeyProtection.Identity(new byte[32]),
            new DeviceKeyProtection.Keyring(new Key32(RandomOf(32))),
            new DeviceKeyProtection.None(),
        ];
        foreach (DeviceKeyProtection protection in protections)
        {
            byte[] file = KeyFiles.CreateDeviceKeyFile(secrets, protection, machine);
            Assert.True(KeyFiles.TryOpenDeviceKeyFile(file, protection, out DeviceSecrets? opened, out string? error), $"{protection.Algorithm}: {error}");
            using (opened)
            {
                Assert.Equal(secrets.EndpointSeed.ToArray(), opened.EndpointSeed.ToArray());
            }
        }

        byte[] passphraseFile = KeyFiles.CreateDeviceKeyFile(secrets, protections[0], machine);
        Assert.False(KeyFiles.TryOpenDeviceKeyFile(passphraseFile, new DeviceKeyProtection.Passphrase("wrong", Fast), out _, out _));
        Assert.False(KeyFiles.TryOpenDeviceKeyFile(passphraseFile, protections[1], out _, out string? mismatch));
        Assert.Contains("kdf", mismatch, StringComparison.Ordinal);
        byte[] identityFile = KeyFiles.CreateDeviceKeyFile(secrets, protections[1], machine);
        Assert.False(KeyFiles.TryOpenDeviceKeyFile(identityFile, new DeviceKeyProtection.Identity(RandomOf(32)), out _, out _));
    }

    [Fact]
    public void MovingUpdatesTheMachineBindingWithoutUnlocking()
    {
        using DeviceSecrets secrets = DeviceSecrets.Generate();
        DeviceKeyProtection.Keyring protection = new(new Key32(RandomOf(32)));
        byte[] file = KeyFiles.CreateDeviceKeyFile(secrets, protection, MachineBinding.Compute("old", new byte[16]));
        HashValue moved = MachineBinding.Compute("new", new byte[16]);
        byte[] updated = KeyFiles.WithMachine(file, moved);
        Assert.True(KeyFiles.TryReadDeviceKeyHeader(updated, out _, out HashValue machine, out _));
        Assert.Equal(moved, machine);
        Assert.True(KeyFiles.TryOpenDeviceKeyFile(updated, protection, out DeviceSecrets? opened, out _));
        opened.Dispose();
    }

    [Fact]
    public void KeyFilesCantBeSwappedBetweenPurposes()
    {
        // The AEAD associated data differs (bitbook/v1/identity-key vs bitbook/v1/device-key), and so does the type.
        byte[] identity = KeyFiles.CreateIdentityKeyFile(new byte[32], Passphrase, Fast);
        Assert.False(KeyFiles.TryReadDeviceKeyHeader(identity, out _, out _, out _));
        Assert.False(KeyFiles.TryOpenIdentityKeyFile(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(identity).Replace("identity-key", "device-key", StringComparison.Ordinal)), Passphrase, out _, out _));
    }

    [Fact]
    public void WeakArgon2ParametersInAFileAreRefused()
    {
        byte[] file = KeyFiles.CreateIdentityKeyFile(new byte[32], Passphrase, Fast);
        string weakened = Encoding.UTF8.GetString(file).Replace("\"ops\":2", "\"ops\":1", StringComparison.Ordinal);
        Assert.False(KeyFiles.TryOpenIdentityKeyFile(Encoding.UTF8.GetBytes(weakened), Passphrase, out _, out string? error));
        Assert.Contains("range", error, StringComparison.Ordinal);
    }

    private static byte[] RandomOf(int length)
    {
        return System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);
    }
}
