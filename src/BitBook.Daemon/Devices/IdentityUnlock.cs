// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Daemon.Devices;

/// <summary>
/// How the identity key is opened for one signature of <c>devices.json</c> (SPEC §3.1, TODO 5.2): from the recovery
/// phrase when it's given, on any device (an identity-offline device keeps no key file to open), otherwise from
/// <c>identity/identity.key.enc</c> with the passphrase. Either way the key serves that one signature and is forgotten.
/// </summary>
/// <param name="Passphrase">Opens <c>identity.key.enc</c>.</param>
/// <param name="RecoveryPhrase">The 24 words (SPEC §3.1), instead of the key file.</param>
public sealed record IdentityUnlock(string? Passphrase, string? RecoveryPhrase = null)
{
    /// <summary>Whether the recovery phrase is used.</summary>
    public bool WithPhrase => !string.IsNullOrWhiteSpace(RecoveryPhrase);

    /// <summary>Opens <paramref name="identity"/>'s key: its 32-byte seed, which the caller zeroes.</summary>
    /// <param name="keys">This device's keys.</param>
    /// <param name="identity">The account whose key it must be.</param>
    /// <param name="action">What it's for, as the refusal says it ("revoke devices").</param>
    /// <param name="cancellationToken">Cancels opening the key file.</param>
    /// <exception cref="DaemonRefusedException">
    /// A malformed phrase or another account's, no key file to open with the passphrase, or a wrong passphrase.
    /// </exception>
    public async Task<byte[]> OpenAsync(KeyStore keys, IdentityKey identity, string action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        byte[] seed;
        if (WithPhrase)
        {
            if (!Core.Keys.RecoveryPhrase.TryParse(RecoveryPhrase, out byte[]? entropy, out string? error))
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"That recovery phrase can't be used: {error}");
            }

            seed = entropy;
        }
        else
        {
            if (!keys.HoldsIdentityKey)
            {
                throw new DaemonRefusedException(
                    DaemonRefusal.WrongState, $"This device doesn't keep the identity key, so it can't {action} with the passphrase. Enter the recovery phrase instead.");
            }

            // Argon2id is CPU-heavy: keep it off the request thread.
            seed = await Task.Run(() => keys.OpenIdentitySeed(Passphrase ?? string.Empty), cancellationToken).ConfigureAwait(false)
                ?? throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
        }

        using Ed25519KeyPair key = Ed25519KeyPair.FromSeed(seed);
        if (new IdentityKey(key.PublicKey) != identity)
        {
            CryptographicOperations.ZeroMemory(seed);
            throw WithPhrase
                ? new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "That recovery phrase belongs to another account.")
                : new DaemonRefusedException(DaemonRefusal.WrongState, "identity.key.enc holds another identity's key.");
        }

        return seed;
    }
}
