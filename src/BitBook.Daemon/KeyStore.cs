// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;

namespace BitBook.Daemon;

/// <summary>Why unlocking failed.</summary>
public enum UnlockFailure
{
    /// <summary>The folder has no device key.</summary>
    NoIdentity,

    /// <summary>The passphrase is wrong.</summary>
    WrongPassphrase,

    /// <summary>The device key belongs to another computer or user account (SPEC §3.7).</summary>
    MovedOrCopied,

    /// <summary>The key is protected another way (keyring or plaintext: unattended unlock, TODO 4.10).</summary>
    UnsupportedProtection,

    /// <summary>A key file is damaged.</summary>
    Damaged,
}

/// <summary>The keys in <c>identity/</c> (SPEC §3.1, §3.4): creating a new identity and unlocking the device key.</summary>
/// <param name="options">Where the folder and the installation ID are.</param>
public sealed class KeyStore(DaemonOptions options)
{
    private string IdentityDirectory => Path.Combine(options.Folder, "identity");

    private string IdentityPublic => Path.Combine(IdentityDirectory, "identity.pub");

    private string IdentityKeyFile => Path.Combine(IdentityDirectory, "identity.key.enc");

    private string DeviceKeyFile => Path.Combine(IdentityDirectory, "device-key.enc");

    /// <summary>Whether the folder has a device key.</summary>
    public bool HasIdentity => File.Exists(DeviceKeyFile);

    /// <summary>The folder's identity from <c>identity/identity.pub</c>, if present and valid.</summary>
    public IdentityKey? ReadIdentity()
    {
        return File.Exists(IdentityPublic) && IdentityKey.TryParse(File.ReadAllText(IdentityPublic).Trim(), out IdentityKey identity) ? identity : null;
    }

    /// <summary>
    /// Creates a new identity: the identity seed (also the BIP39 entropy), its key file unless
    /// <paramref name="identityOffline"/>, new device keys protected by the identity (or by the passphrase when the
    /// identity is offline), and <c>identity.pub</c>. Returns the identity and its recovery phrase.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder already has keys: they're never overwritten.</exception>
    public (IdentityKey Identity, string RecoveryPhrase) Create(string passphrase, bool identityOffline)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        if (HasIdentity || File.Exists(IdentityKeyFile) || File.Exists(IdentityPublic))
        {
            throw new InvalidOperationException("This folder already has keys.");
        }

        Directory.CreateDirectory(IdentityDirectory);
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            using Ed25519KeyPair identityKey = Ed25519KeyPair.FromSeed(seed);
            IdentityKey identity = new(identityKey.PublicKey);
            string phrase = RecoveryPhrase.FromEntropy(seed);
            HashValue machine = MachineBinding.Compute(MachineBinding.ReadOsMachineId(), MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath));
            using DeviceSecrets secrets = DeviceSecrets.Generate();
            DeviceKeyProtection protection = identityOffline
                ? new DeviceKeyProtection.Passphrase(passphrase, options.Kdf)
                : new DeviceKeyProtection.Identity(seed);

            // The device key goes last: its presence is what marks the folder as initialized.
            if (!identityOffline)
            {
                WriteNew(IdentityKeyFile, KeyFiles.CreateIdentityKeyFile(seed, passphrase, options.Kdf));
            }

            WriteNew(IdentityPublic, System.Text.Encoding.UTF8.GetBytes(identity + "\n"));
            WriteNew(DeviceKeyFile, KeyFiles.CreateDeviceKeyFile(secrets, protection, machine));
            return (identity, phrase);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>Opens the device key with the passphrase, after checking the machine binding.</summary>
    public bool TryUnlock(string passphrase, out DeviceSecrets? secrets, out UnlockFailure failure)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        secrets = null;
        failure = UnlockFailure.Damaged;
        if (!HasIdentity)
        {
            failure = UnlockFailure.NoIdentity;
            return false;
        }

        byte[] deviceFile = File.ReadAllBytes(DeviceKeyFile);
        if (!KeyFiles.TryReadDeviceKeyHeader(deviceFile, out string? algorithm, out HashValue bound, out _))
        {
            return false;
        }

        HashValue here = MachineBinding.Compute(MachineBinding.ReadOsMachineId(), MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath));
        if (bound != here)
        {
            // Never unlock keys that may be running elsewhere (invariant 4): the user decides first.
            failure = UnlockFailure.MovedOrCopied;
            return false;
        }

        DeviceKeyProtection protection;
        byte[]? identitySeed = null;
        switch (algorithm)
        {
            case "identity":
                if (!File.Exists(IdentityKeyFile))
                {
                    return false;
                }

                if (!KeyFiles.TryOpenIdentityKeyFile(File.ReadAllBytes(IdentityKeyFile), passphrase, out identitySeed, out _))
                {
                    failure = UnlockFailure.WrongPassphrase;
                    return false;
                }

                protection = new DeviceKeyProtection.Identity(identitySeed);
                break;
            case "argon2id":
                protection = new DeviceKeyProtection.Passphrase(passphrase);
                break;
            default:
                failure = UnlockFailure.UnsupportedProtection;
                return false;
        }

        try
        {
            if (KeyFiles.TryOpenDeviceKeyFile(deviceFile, protection, out secrets, out _))
            {
                return true;
            }

            // With the identity protection, the passphrase already opened the identity key, so this is damage.
            failure = algorithm == "argon2id" ? UnlockFailure.WrongPassphrase : UnlockFailure.Damaged;
            return false;
        }
        finally
        {
            if (identitySeed is not null)
            {
                CryptographicOperations.ZeroMemory(identitySeed);
            }
        }
    }

    /// <summary>Writes a new file: to a temporary name, then moved into place without overwriting anything.</summary>
    private static void WriteNew(string path, byte[] content)
    {
        string temporary = path + ".new";
        File.Delete(temporary);
        FileStreamOptions create = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (FileStream file = new(temporary, create))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: false);
    }
}
