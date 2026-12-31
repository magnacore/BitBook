// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Core.Settings;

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

    /// <summary>The key file names a protection this version doesn't know.</summary>
    UnsupportedProtection,

    /// <summary>The device key is in the OS keyring, and the keyring didn't give it (locked, missing, or no keyring).</summary>
    KeyringUnavailable,

    /// <summary>A key file is damaged.</summary>
    Damaged,
}

/// <summary>The keys in <c>identity/</c> (SPEC §3.1, §3.4): creating a new identity and unlocking the device key.</summary>
/// <param name="options">Where the folder and the installation ID are.</param>
/// <param name="keyring">The OS keyring, for <c>unlock.mode = "keyring"</c> (none: that mode is refused).</param>
public sealed class KeyStore(DaemonOptions options, IKeyring? keyring = null)
{
    private string IdentityDirectory => Path.Combine(options.Folder, "identity");

    private string IdentityPublic => Path.Combine(IdentityDirectory, "identity.pub");

    private string IdentityKeyFile => Path.Combine(IdentityDirectory, "identity.key.enc");

    private string DeviceKeyFile => Path.Combine(IdentityDirectory, "device-key.enc");

    /// <summary>Whether the folder has a device key.</summary>
    public bool HasIdentity => File.Exists(DeviceKeyFile);

    /// <summary>
    /// How the device key is protected now (its <c>kdf.alg</c>: <c>argon2id</c>, <c>identity</c>, <c>keyring</c> or
    /// <c>none</c>), or <see langword="null"/> without one.
    /// </summary>
    public string? DeviceKeyAlgorithm => HasIdentity && KeyFiles.TryReadDeviceKeyHeader(File.ReadAllBytes(DeviceKeyFile), out string? algorithm, out _, out _) ? algorithm : null;

    /// <summary>Whether the device key opens without a passphrase (<c>keyring</c> or <c>none</c>): an unattended node.</summary>
    public bool OpensUnattended => DeviceKeyAlgorithm is "keyring" or "none";

    /// <summary>
    /// Why <paramref name="mode"/> can't protect this device's key, in plain words, or <see langword="null"/> if it can.
    /// An unattended device MUST NOT store the identity key (SPEC §3.4), and the keyring must be there.
    /// </summary>
    public string? ProtectionProblem(UnlockMode mode)
    {
        if (mode is UnlockMode.Passphrase)
        {
            return null;
        }

        if (HoldsIdentityKey)
        {
            return "This device holds the identity key, which an unattended device must not (SPEC §3.4). Use a node paired without --can-add-devices.";
        }

        return mode == UnlockMode.Keyring && (keyring is null || !keyring.IsAvailable(out _))
            ? (keyring is not null && !keyring.IsAvailable(out string? why) ? why : "No OS keyring is available.")
            : null;
    }

    /// <summary>
    /// Protects the device key as <paramref name="mode"/> says (SPEC §3.4 table), if it isn't already: a random key in the
    /// OS keyring, no encryption (the file stays 0600), or the passphrase again (the identity key's, if this device holds
    /// it). The new file is checked to open before it replaces the old one. Returns whether the file changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The mode can't be used here (<see cref="ProtectionProblem"/>), or a
    /// passphrase is needed and none was given.</exception>
    public bool Reprotect(DeviceSecrets secrets, UnlockMode mode, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        string? current = DeviceKeyAlgorithm;
        bool already = mode switch
        {
            UnlockMode.Plaintext => current == "none",
            UnlockMode.Keyring => current == "keyring",
            _ => current is "argon2id" or "identity",
        };
        if (already)
        {
            return false;
        }

        if (ProtectionProblem(mode) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        KeyFiles.TryReadDeviceKeyHeader(File.ReadAllBytes(DeviceKeyFile), out _, out HashValue bound, out _);
        byte[]? wrapping = null;
        byte[]? identitySeed = null;
        try
        {
            DeviceKeyProtection protection;
            switch (mode)
            {
                case UnlockMode.Plaintext:
                    protection = new DeviceKeyProtection.None();
                    break;
                case UnlockMode.Keyring:
                    wrapping = RandomNumberGenerator.GetBytes(32);
                    if (!keyring!.Store(KeyringName, wrapping))
                    {
                        throw new InvalidOperationException("The OS keyring didn't store the key.");
                    }

                    protection = new DeviceKeyProtection.Keyring(new Key32(wrapping));
                    break;
                default:
                    if (string.IsNullOrEmpty(passphrase))
                    {
                        throw new InvalidOperationException("A passphrase is needed to protect the device key again.");
                    }

                    identitySeed = HoldsIdentityKey ? OpenIdentitySeed(passphrase) : null;
                    protection = identitySeed is not null ? new DeviceKeyProtection.Identity(identitySeed) : new DeviceKeyProtection.Passphrase(passphrase, options.Kdf);
                    break;
            }

            byte[] file = KeyFiles.CreateDeviceKeyFile(secrets, protection, bound);
            DeviceKeyProtection check = protection is DeviceKeyProtection.Passphrase ? new DeviceKeyProtection.Passphrase(passphrase) : protection;
            if (!KeyFiles.TryOpenDeviceKeyFile(file, check, out DeviceSecrets? opened, out _))
            {
                throw new InvalidOperationException("The re-protected device key doesn't open.");
            }

            opened.Dispose();
            Write(DeviceKeyFile, file, overwrite: true);
            return true;
        }
        finally
        {
            if (wrapping is not null)
            {
                CryptographicOperations.ZeroMemory(wrapping);
            }

            if (identitySeed is not null)
            {
                CryptographicOperations.ZeroMemory(identitySeed);
            }
        }
    }

    /// <summary>The keyring entry for this installation's device key (SPEC §3.4).</summary>
    private string KeyringName => $"bitbook-device-key-{Convert.ToHexStringLower(MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath))}";

    /// <summary>The folder's identity from <c>identity/identity.pub</c>, if present and valid.</summary>
    public IdentityKey? ReadIdentity()
    {
        return File.Exists(IdentityPublic) && IdentityKey.TryParse(File.ReadAllText(IdentityPublic).Trim(), out IdentityKey identity) ? identity : null;
    }

    /// <summary>
    /// Creates a new identity in memory: the identity seed (also the BIP39 entropy), its recovery phrase and new device
    /// keys. Nothing is written until <see cref="Commit"/>, so the first batch can be published in between.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder already has keys: they're never overwritten.</exception>
    public PendingIdentity Prepare(string passphrase, bool identityOffline)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        EnsureNoKeys();
        return new PendingIdentity(RandomNumberGenerator.GetBytes(32), DeviceSecrets.Generate(), passphrase, identityOffline);
    }

    /// <summary>
    /// Writes a prepared identity: the identity key file unless it's offline, the device key protected by the
    /// identity (or by the passphrase when the identity is offline), and <c>identity.pub</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder already has keys: they're never overwritten.</exception>
    public void Commit(PendingIdentity pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        EnsureNoKeys();
        Directory.CreateDirectory(IdentityDirectory);
        HashValue machine = MachineBinding.Compute(MachineBinding.ReadOsMachineId(), MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath));
        DeviceKeyProtection protection = pending.IdentityOffline
            ? new DeviceKeyProtection.Passphrase(pending.Passphrase, options.Kdf)
            : new DeviceKeyProtection.Identity(pending.Seed);

        // The device key goes last: its presence is what marks the folder as initialized.
        if (!pending.IdentityOffline)
        {
            WriteNew(IdentityKeyFile, KeyFiles.CreateIdentityKeyFile(pending.Seed, pending.Passphrase, options.Kdf));
        }

        WriteNew(IdentityPublic, System.Text.Encoding.UTF8.GetBytes(pending.Identity + "\n"));
        WriteNew(DeviceKeyFile, KeyFiles.CreateDeviceKeyFile(pending.Device, protection, machine));
    }

    /// <summary>
    /// Writes the keys of a device that joined an identity by pairing (SPEC §3.5): <c>identity.pub</c>, the device key,
    /// and the identity key only if it was transferred. With it, the device key is protected by the identity, as after
    /// Init; without it, by the passphrase set on this device.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder already has keys: they're never overwritten.</exception>
    public void CommitJoined(IdentityKey identity, DeviceSecrets device, string passphrase, ReadOnlySpan<byte> identitySeed)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        EnsureNoKeys();
        Directory.CreateDirectory(IdentityDirectory);
        HashValue machine = MachineBinding.Compute(MachineBinding.ReadOsMachineId(), MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath));
        bool holdsIdentity = !identitySeed.IsEmpty;
        if (holdsIdentity)
        {
            WriteNew(IdentityKeyFile, KeyFiles.CreateIdentityKeyFile(identitySeed, passphrase, options.Kdf));
        }

        DeviceKeyProtection protection = holdsIdentity ? new DeviceKeyProtection.Identity(identitySeed) : new DeviceKeyProtection.Passphrase(passphrase, options.Kdf);
        WriteNew(IdentityPublic, System.Text.Encoding.UTF8.GetBytes(identity + "\n"));
        WriteNew(DeviceKeyFile, KeyFiles.CreateDeviceKeyFile(device, protection, machine));
    }

    /// <summary>Whether any key file is in <c>identity/</c> (they're never overwritten).</summary>
    public bool HasAnyKeys => HasIdentity || File.Exists(IdentityKeyFile) || File.Exists(IdentityPublic);

    /// <summary>Whether this device holds the identity key (it can add devices, SPEC §3.5).</summary>
    public bool HoldsIdentityKey => File.Exists(IdentityKeyFile);

    /// <summary>
    /// Opens the identity key with the passphrase, to sign a new <c>devices.json</c>. The caller zeroes the seed.
    /// Returns <see langword="null"/> for a wrong passphrase.
    /// </summary>
    /// <exception cref="InvalidOperationException">This device doesn't hold the identity key.</exception>
    public byte[]? OpenIdentitySeed(string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        if (!HoldsIdentityKey)
        {
            throw new InvalidOperationException("This device doesn't hold the identity key.");
        }

        return KeyFiles.TryOpenIdentityKeyFile(File.ReadAllBytes(IdentityKeyFile), passphrase, out byte[]? seed, out _) ? seed : null;
    }

    /// <summary>Opens the device key with the passphrase, after checking the machine binding.</summary>
    public bool TryUnlock(string passphrase, out DeviceSecrets? secrets, out UnlockFailure failure)
    {
        return TryOpen(passphrase, checkMachine: true, out secrets, out failure);
    }

    /// <summary>
    /// "I moved this folder here" (SPEC §3.7): once the passphrase opens the keys, the device key is bound to this machine
    /// (only its unencrypted binding changes, written to a new file and moved over the old one). Then unlock as usual.
    /// </summary>
    public bool TryRebind(string passphrase, out UnlockFailure failure)
    {
        if (!TryOpen(passphrase, checkMachine: false, out DeviceSecrets? secrets, out failure))
        {
            return false;
        }

        secrets!.Dispose();
        HashValue here = MachineBinding.Compute(MachineBinding.ReadOsMachineId(), MachineBinding.LoadOrCreateInstallationId(options.InstallationIdPath));
        Write(DeviceKeyFile, KeyFiles.WithMachine(File.ReadAllBytes(DeviceKeyFile), here), overwrite: true);
        return true;
    }

    /// <summary>
    /// Changes the passphrase (TODO 4.1). It protects one file: the identity key (which protects the device key), or the
    /// device key itself when the identity key is offline. That file is encrypted again with <paramref name="next"/>,
    /// checked to open with it, and moved over the old one, so a crash leaves either the old file or the new one.
    /// </summary>
    public bool TryChangePassphrase(string current, string next, out UnlockFailure failure)
    {
        ArgumentException.ThrowIfNullOrEmpty(next);
        if (!TryOpen(current, checkMachine: true, out DeviceSecrets? secrets, out failure))
        {
            return false;
        }

        using (secrets)
        {
            if (HoldsIdentityKey)
            {
                byte[] seed = OpenIdentitySeed(current) ?? throw new InvalidOperationException("The identity key opened a moment ago and doesn't now.");
                try
                {
                    byte[] file = KeyFiles.CreateIdentityKeyFile(seed, next, options.Kdf);
                    if (!KeyFiles.TryOpenIdentityKeyFile(file, next, out byte[]? check, out _))
                    {
                        throw new InvalidOperationException("The re-encrypted identity key doesn't open.");
                    }

                    CryptographicOperations.ZeroMemory(check);
                    Write(IdentityKeyFile, file, overwrite: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(seed);
                }
            }
            else
            {
                KeyFiles.TryReadDeviceKeyHeader(File.ReadAllBytes(DeviceKeyFile), out _, out HashValue bound, out _);
                byte[] file = KeyFiles.CreateDeviceKeyFile(secrets!, new DeviceKeyProtection.Passphrase(next, options.Kdf), bound);
                if (!KeyFiles.TryOpenDeviceKeyFile(file, new DeviceKeyProtection.Passphrase(next), out DeviceSecrets? check, out _))
                {
                    throw new InvalidOperationException("The re-encrypted device key doesn't open.");
                }

                check.Dispose();
                Write(DeviceKeyFile, file, overwrite: true);
            }
        }

        return true;
    }

    /// <summary>Whether the passphrase opens this folder's keys, wherever they're bound ("I copied it": the user proves the folder is theirs).</summary>
    public bool CanOpen(string passphrase, out UnlockFailure failure)
    {
        bool opened = TryOpen(passphrase, checkMachine: false, out DeviceSecrets? secrets, out failure);
        secrets?.Dispose();
        return opened;
    }

    /// <summary>
    /// "I copied it to add this machine" (SPEC §3.7): the copied keys belong to the original device, so this folder must
    /// never use them. <c>identity/</c> is moved to <c>.local/quarantine/copied-keys-*</c> (not deleted), and the device
    /// then pairs with new keys. Returns where they went.
    /// </summary>
    public string SetAsideCopiedKeys(DateTimeOffset now)
    {
        string aside = Path.Combine(options.Folder, ".local", "quarantine", $"copied-keys-{now:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        PatientFile.MoveDirectory(IdentityDirectory, aside);
        return aside;
    }

    private bool TryOpen(string passphrase, bool checkMachine, out DeviceSecrets? secrets, out UnlockFailure failure)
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
        if (checkMachine && bound != here)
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
            case "none":
                // An unattended node (SPEC §3.4): the file's 0600 permissions are its protection.
                protection = new DeviceKeyProtection.None();
                break;
            case "keyring":
                byte[]? stored = keyring?.Read(KeyringName);
                if (stored is null)
                {
                    failure = UnlockFailure.KeyringUnavailable;
                    return false;
                }

                protection = new DeviceKeyProtection.Keyring(new Key32(stored));
                CryptographicOperations.ZeroMemory(stored);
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

    private void EnsureNoKeys()
    {
        if (HasIdentity || File.Exists(IdentityKeyFile) || File.Exists(IdentityPublic))
        {
            throw new InvalidOperationException("This folder already has keys.");
        }
    }

    /// <summary>Writes a new file: to a temporary name, then moved into place without overwriting anything.</summary>
    private static void WriteNew(string path, byte[] content)
    {
        Write(path, content, overwrite: false);
    }

    /// <summary>Writes a key file: to a temporary name (owner-only, flushed to disk), then moved into place.</summary>
    private static void Write(string path, byte[] content, bool overwrite)
    {
        string temporary = path + ".new";
        PatientFile.Delete(temporary);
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

        PatientFile.Move(temporary, path, overwrite);
    }
}

/// <summary>
/// A new identity not yet written (<see cref="KeyStore.Prepare"/>): its keys live only here, and are zeroed on
/// dispose.
/// </summary>
public sealed class PendingIdentity : IDisposable
{
    private readonly byte[] _seed;

    internal PendingIdentity(byte[] seed, DeviceSecrets device, string passphrase, bool identityOffline)
    {
        _seed = seed;
        Device = device;
        Passphrase = passphrase;
        IdentityOffline = identityOffline;
        IdentityKeyPair = Ed25519KeyPair.FromSeed(seed);
        Identity = new IdentityKey(IdentityKeyPair.PublicKey);
        RecoveryPhrase = Core.Keys.RecoveryPhrase.FromEntropy(seed);
    }

    /// <summary>The identity.</summary>
    public IdentityKey Identity { get; }

    /// <summary>The 24-word recovery phrase: shown once, never stored.</summary>
    public string RecoveryPhrase { get; }

    /// <summary>The identity key, to sign the first <c>devices.json</c>.</summary>
    public Ed25519KeyPair IdentityKeyPair { get; }

    /// <summary>This device's new secrets.</summary>
    public DeviceSecrets Device { get; }

    /// <summary>Whether only the recovery phrase will hold the identity key.</summary>
    public bool IdentityOffline { get; }

    internal string Passphrase { get; }

    internal ReadOnlySpan<byte> Seed => _seed;

    /// <inheritdoc />
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_seed);
        IdentityKeyPair.Dispose();
        Device.Dispose();
    }
}
