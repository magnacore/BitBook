// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Tests.Crypto;

/// <summary>Argon2id and XChaCha20-Poly1305 (SPEC §2.1, §3.4).</summary>
public sealed class SymmetricCryptoTests
{
    [Fact]
    public void XChaCha20Poly1305MatchesTheIetfDraftVector()
    {
        // draft-irtf-cfrg-xchacha-03, Appendix A.3.1.
        Key32 key = new(Convert.FromHexString("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f"));
        byte[] nonce = Convert.FromHexString("404142434445464748494a4b4c4d4e4f5051525354555657");
        byte[] aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");
        byte[] plaintext = Encoding.ASCII.GetBytes(
            "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        string expected =
            "bd6d179d3e83d43b9576579493c0e939572a1700252bfaccbed2902c21396cbb731c7f1b0b4aa6440bf3a82f4eda7e39ae64c6708c54c216cb96b72e1213b4522f8c9ba40db5d945b11b69b982c1bb9e3f3fac2bc369488f76b2383565d3fff921f9664c97637da9768812f615c68b13b52e"
            + "c0875924c1c7987947deafd8780acf49";
        byte[] ciphertext = XChaCha20Poly1305.Encrypt(key, nonce, aad, plaintext);
        Assert.Equal(expected, Convert.ToHexStringLower(ciphertext));
        Assert.True(XChaCha20Poly1305.TryDecrypt(key, nonce, aad, ciphertext, out byte[]? decrypted));
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void XChaCha20Poly1305DetectsTampering()
    {
        Key32 key = new(new byte[32]);
        byte[] nonce = new byte[24];
        byte[] ciphertext = XChaCha20Poly1305.Encrypt(key, nonce, "ad"u8, "secret"u8);
        ciphertext[0] ^= 1;
        Assert.False(XChaCha20Poly1305.TryDecrypt(key, nonce, "ad"u8, ciphertext, out _));
        ciphertext[0] ^= 1;
        Assert.False(XChaCha20Poly1305.TryDecrypt(key, nonce, "other"u8, ciphertext, out _));
        Assert.Throws<ArgumentException>(() => XChaCha20Poly1305.Encrypt(key, new byte[12], [], []));
    }

    [Fact]
    public void Argon2idIsDeterministicAndSaltSensitive()
    {
        byte[] salt = new byte[16];
        Key32 a = PassphraseKdf.Derive("correct horse", salt, PassphraseKdf.MinOps, PassphraseKdf.MinMemKib);
        Key32 b = PassphraseKdf.Derive("correct horse", salt, PassphraseKdf.MinOps, PassphraseKdf.MinMemKib);
        salt[0] = 1;
        Key32 c = PassphraseKdf.Derive("correct horse", salt, PassphraseKdf.MinOps, PassphraseKdf.MinMemKib);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void Argon2idRefusesWeakParameters()
    {
        byte[] salt = new byte[16];
        Assert.Throws<ArgumentOutOfRangeException>(() => PassphraseKdf.Derive("x", salt, 1, PassphraseKdf.MinMemKib));
        Assert.Throws<ArgumentOutOfRangeException>(() => PassphraseKdf.Derive("x", salt, PassphraseKdf.MinOps, 1024));
        Assert.Throws<ArgumentException>(() => PassphraseKdf.Derive("x", new byte[8], PassphraseKdf.MinOps, PassphraseKdf.MinMemKib));
    }
}
