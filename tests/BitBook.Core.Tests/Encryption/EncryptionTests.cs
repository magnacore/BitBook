// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Mirrors;
using BitBook.Core.State;

namespace BitBook.Core.Tests.Encryption;

/// <summary>
/// SPEC §12 (TODO 5.1a): HPKE against RFC 9180 Appendix A.2, and everything else against an independent reference
/// computed outside .NET: <c>Encryption/reference.py</c> (Python's <c>cryptography</c> for HPKE, checked against RFC 9180
/// first; PyNaCl's libsodium <c>secretstream</c> for the blobs), whose results are <c>Encryption/reference.json</c> and the
/// <c>bbe1-*.bin</c> files.
/// </summary>
public sealed class EncryptionTests
{
    private static readonly JsonElement Reference = JsonDocument.Parse(File.ReadAllBytes(Here("reference.json"))).RootElement;

    // RFC 9180 A.2.1: DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20Poly1305, base mode, sequence 0.
    private static readonly byte[] RfcInfo = Convert.FromHexString("4f6465206f6e2061204772656369616e2055726e");
    private static readonly byte[] RfcSkE = Convert.FromHexString("f4ec9b33b792c372c1d2c2063507b684ef925b8c75a42dbcbf57d63ccd381600");
    private static readonly byte[] RfcPkR = Convert.FromHexString("4310ee97d88cc1f088a5576c77ab0cf5c3ac797f3d95139c6c84b5429c59662a");
    private static readonly byte[] RfcSkR = Convert.FromHexString("8057991eef8f1f1af18f4a9491d16a1ce333f695d4db8e38da75975c4478e0fb");
    private static readonly byte[] RfcEnc = Convert.FromHexString("1afa08d3dec047a643885163f1180476fa7ddb54c6a8029ea33f95796bf2ac4a");
    private static readonly byte[] RfcAad = Convert.FromHexString("436f756e742d30");
    private static readonly byte[] RfcPt = Convert.FromHexString("4265617574792069732074727574682c20747275746820626561757479");
    private static readonly byte[] RfcCt = Convert.FromHexString("1c5250d8034ec2b784ba2cfd69dbdb8af406cfe3ff938e131f0def8c8b60b4db21993c62ce81883d2dd1b51a28");

    [Fact]
    public void HpkeMatchesRfc9180AppendixA2()
    {
        (byte[] enc, byte[] ct) = Hpke.Seal(RfcPkR, RfcInfo, RfcAad, RfcPt, RfcSkE);
        Assert.Equal(RfcEnc, enc);
        Assert.Equal(RfcCt, ct);
        Assert.True(Hpke.TryOpen(RfcSkR, RfcEnc, RfcInfo, RfcAad, RfcCt, out byte[]? opened));
        Assert.Equal(RfcPt, opened);
    }

    [Fact]
    public void HpkeKeyScheduleMatchesRfc9180()
    {
        // The DH output for the A.2.1 keys, then the key and base nonce the RFC lists.
        byte[] dh = X25519Agree(RfcSkE, RfcPkR);
        (byte[] key, byte[] nonce) = Hpke.Schedule(dh, [.. RfcEnc, .. RfcPkR], RfcInfo);
        Assert.Equal("ad2744de8e17f4ebba575b3f5f5a8fa1f69c2a07f6e7500bc60ca6e3e3ec1c91", Convert.ToHexStringLower(key));
        Assert.Equal("5c4d98150661b848853b547f", Convert.ToHexStringLower(nonce));
        Assert.All(dh, b => Assert.Equal(0, b));
    }

    [Fact]
    public void HpkeOpensOnlyWhatWasSealedToThisKeyWithThisContext()
    {
        byte[] other = RandomNumberGenerator.GetBytes(32);
        byte[] changed = [.. RfcCt];
        changed[3] ^= 1;
        Assert.False(Hpke.TryOpen(other, RfcEnc, RfcInfo, RfcAad, RfcCt, out _));
        Assert.False(Hpke.TryOpen(RfcSkR, RfcEnc, [.. RfcInfo, 0], RfcAad, RfcCt, out _));
        Assert.False(Hpke.TryOpen(RfcSkR, RfcEnc, RfcInfo, [], RfcCt, out _));
        Assert.False(Hpke.TryOpen(RfcSkR, RfcEnc, RfcInfo, RfcAad, changed, out _));
        Assert.False(Hpke.TryOpen(RfcSkR, new byte[32], RfcInfo, RfcAad, RfcCt, out _));
        Assert.False(Hpke.TryOpen(RfcSkR, RfcEnc.AsSpan(0, 31), RfcInfo, RfcAad, RfcCt, out _));
        Assert.Throws<CryptographicException>(() => Hpke.Seal(new byte[32], RfcInfo, [], RfcPt));

        // Fresh ephemeral keys: two seals of the same message differ, and both open.
        (byte[] enc1, byte[] ct1) = Hpke.Seal(RfcPkR, RfcInfo, [], RfcPt);
        (byte[] enc2, byte[] ct2) = Hpke.Seal(RfcPkR, RfcInfo, [], RfcPt);
        Assert.NotEqual(enc1, enc2);
        Assert.True(Hpke.TryOpen(RfcSkR, enc1, RfcInfo, [], ct1, out byte[]? a) && Hpke.TryOpen(RfcSkR, enc2, RfcInfo, [], ct2, out byte[]? b) && a.SequenceEqual(b));
    }

    [Fact]
    public void AnEpochKeyIsWrappedAsTheIndependentReferenceWrapsIt()
    {
        JsonElement wrap = Reference.GetProperty("epoch_key_wrap");
        JsonElement derive = TestVectors.Json("derive.json");
        JsonElement alice = TestVectors.Json("keys.json").GetProperty("users")[0];

        // The info for Alice's main at epoch 1 (derive.json, from the Rust generator) is what the reference used.
        Key32 mainId = FeedName.Main.FeedId(IdentityKey.Parse(alice.GetProperty("identity").Str("bech32m")));
        Assert.Equal(derive.GetProperty("hpke_info").Str("info_hex"), Convert.ToHexStringLower(EpochKeysDocument.HpkeInfo(mainId, 1)));
        Assert.Equal(wrap.Str("info_hex"), Convert.ToHexStringLower(EpochKeysDocument.HpkeInfo(mainId, 1)));

        (byte[] enc, byte[] ct) = Hpke.Seal(wrap.Hex("recipient_kem_public_hex"), wrap.Hex("info_hex"), [], wrap.Hex("epoch_key_hex"), wrap.Hex("ephemeral_secret_hex"));
        Assert.Equal(wrap.Str("enc_hex"), Convert.ToHexStringLower(enc));
        Assert.Equal(wrap.Str("ct_hex"), Convert.ToHexStringLower(ct));
        Assert.True(Hpke.TryOpen(wrap.Hex("recipient_kem_secret_hex"), enc, wrap.Hex("info_hex"), [], ct, out byte[]? epochKey));
        Assert.Equal(wrap.Str("epoch_key_hex"), Convert.ToHexStringLower(epochKey));
    }

    [Fact]
    public void EveryRecipientOpensTheEpochKeyAndNobodyElse()
    {
        JsonElement alice = TestVectors.Json("keys.json").GetProperty("users")[0];
        IdentityKey owner = IdentityKey.Parse(alice.GetProperty("identity").Str("bech32m"));
        using Ed25519KeyPair primary = Ed25519KeyPair.FromSeed(alice.GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
        byte[][] secrets = [.. Enumerable.Range(0, 3).Select(_ => RandomNumberGenerator.GetBytes(32))];
        Key32 epochKey = new(RandomNumberGenerator.GetBytes(32));

        EpochKeysDocument keys = EpochKeysDocument.Create("aud-close", owner, 4, 2, epochKey, [.. secrets.Select(s => KemKey.FromKey(X25519.PublicKeyFromSecret(s))), KemKey.FromKey(X25519.PublicKeyFromSecret(secrets[0]))], primary);
        Assert.Equal((4L, 2L, 3), (keys.Epoch, keys.State.Seq, keys.Recipients.Count));
        Assert.Equal([.. keys.Recipients.Select(r => r.Kem.ToString()).Order(StringComparer.Ordinal)], keys.Recipients.Select(r => r.Kem.ToString()));
        Assert.True(EpochKeysDocument.TryParse(keys.State.StoredBytes, out EpochKeysDocument? parsed, out string? error), error);
        foreach (byte[] secret in secrets)
        {
            Assert.True(parsed.TryOpen(secret, out Key32 opened));
            Assert.Equal(epochKey, opened);
        }

        Assert.False(parsed.TryOpen(RandomNumberGenerator.GetBytes(32), out _));

        // The wrap is bound to its feed and epoch: the same entry under another feed's info doesn't open.
        EpochKeyRecipient entry = parsed.Recipients[0];
        byte[] secretOfEntry = secrets.Single(s => KemKey.FromKey(X25519.PublicKeyFromSecret(s)) == entry.Kem);
        Assert.False(Hpke.TryOpen(secretOfEntry, entry.Enc, EpochKeysDocument.HpkeInfo(FeedName.Main.FeedId(owner), 4), [], entry.Ciphertext, out _));
        Assert.Throws<ArgumentException>(() => EpochKeysDocument.Create("self", owner, 1, 1, epochKey, [], primary));
    }

    [Theory]
    [InlineData("bbe1-note.bin")]
    [InlineData("bbe1-empty.bin")]
    [InlineData("bbe1-64k.bin")]
    [InlineData("bbe1-64k1.bin")]
    public void BlobsLibsodiumEncryptedDecryptHere(string name)
    {
        JsonElement blob = Reference.GetProperty("blobs").GetProperty(name);
        byte[] expected = blob.TryGetProperty("plaintext", out JsonElement file) ? File.ReadAllBytes(TestVectors.RepoPath(file.GetString()!)) : Pattern(blob.GetProperty("plaintext_length").GetInt32());
        byte[] stored = File.ReadAllBytes(Here(name));
        Assert.Equal(EncryptedBlob.CiphertextLength(expected.Length), stored.Length);
        Assert.True(EncryptedBlob.TryDecrypt(stored, new Key32(blob.Hex("key_hex")), Hashing.Blake3(expected), out byte[]? plaintext, out long epoch, out string? error), error);
        Assert.Equal(expected, plaintext);
        Assert.Equal(blob.GetProperty("epoch").GetInt64(), epoch);
    }

    [Fact]
    public void TheNotesBlobKeyComesFromTheEpochKeyAndTheNotesHash()
    {
        // The whole chain: EK and BLAKE3(note) give derive.json's blob key (Rust), which opens the reference's ciphertext (libsodium).
        JsonElement derive = TestVectors.Json("derive.json");
        Key32 key = EncryptedBlob.BlobKey(new Key32(Convert.FromHexString(derive.Str("epoch_key_hex"))), Hashing.Blake3(TestVectors.Bytes("files/a-note.txt")));
        Assert.Equal(derive.GetProperty("blob_key").Str("output_hex"), Convert.ToHexStringLower(key.Span));
        Assert.True(EncryptedBlob.TryDecrypt(File.ReadAllBytes(Here("bbe1-note.bin")), key, Hashing.Blake3(TestVectors.Bytes("files/a-note.txt")), out _, out _, out string? error), error);
        Assert.Equal(derive.GetProperty("mirror_index_key").Str("output_hex"), Convert.ToHexStringLower(MirrorIndex.Key(new Key32(Convert.FromHexString(derive.Str("epoch_key_hex")))).Span));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(3 * 65536)]
    [InlineData((3 * 65536) + 12345)]
    public void BlobsRoundTripWithTheRightChunking(int size)
    {
        byte[] plaintext = RandomNumberGenerator.GetBytes(size);
        Key32 key = new(RandomNumberGenerator.GetBytes(32));
        byte[] stored = EncryptedBlob.Encrypt(plaintext, key, 9);
        Assert.Equal(EncryptedBlob.CiphertextLength(size), stored.Length);
        Assert.Equal("BBE1"u8.ToArray(), stored[..4]);
        Assert.True(EncryptedBlob.TryDecrypt(stored, key, Hashing.Blake3(plaintext), out byte[]? opened, out long epoch, out string? error), error);
        Assert.Equal(plaintext, opened);
        Assert.Equal(9L, epoch);

        // A different epoch key gives a different blob key, which opens nothing.
        Assert.False(EncryptedBlob.TryDecrypt(stored, new Key32(RandomNumberGenerator.GetBytes(32)), null, out _, out _, out _));
    }

    [Fact]
    public void AnyChangeToABlobIsRefused()
    {
        byte[] plaintext = Pattern((2 * 65536) + 100);
        Key32 key = new(RandomNumberGenerator.GetBytes(32));
        byte[] stored = EncryptedBlob.Encrypt(plaintext, key, 3);
        int chunk = EncryptedBlob.ChunkSize + EncryptedBlob.ChunkOverhead;
        int first = EncryptedBlob.PrefixLength;

        (string What, byte[] Bytes)[] broken =
        [
            ("magic", Flip(stored, 0)),
            ("header", Flip(stored, 14)),
            ("first chunk", Flip(stored, first + 10)),
            ("last chunk", Flip(stored, stored.Length - 1)),
            ("cut inside the last chunk", stored[..^5]),
            ("last chunk dropped", stored[..(first + (2 * chunk))]),
            ("bytes appended", [.. stored, 0]),
            ("a whole chunk appended", [.. stored, .. stored[first..(first + chunk)]]),
            ("chunks swapped", [.. stored[..first], .. stored[(first + chunk)..(first + (2 * chunk))], .. stored[first..(first + chunk)], .. stored[(first + (2 * chunk))..]]),
            ("prefix only", stored[..first]),
            ("nothing", []),
        ];
        foreach ((string what, byte[] bytes) in broken)
        {
            Assert.False(EncryptedBlob.TryDecrypt(bytes, key, null, out _, out _, out string? error), what);
            Assert.False(string.IsNullOrEmpty(error), what);
        }

        // A plaintext that's an exact multiple of 64 KiB ends with a full FINAL chunk: nothing may follow it either.
        byte[] exact = EncryptedBlob.Encrypt(Pattern(2 * 65536), key, 3);
        Assert.False(EncryptedBlob.TryDecrypt([.. exact, .. exact[first..(first + chunk)]], key, null, out _, out _, out string? trailing));
        Assert.Equal("data follows the final chunk", trailing);

        // An intact blob whose plaintext isn't the one expected (another post's file) is refused too.
        Assert.False(EncryptedBlob.TryDecrypt(stored, key, Hashing.Blake3([1, 2, 3]), out _, out _, out string? mismatch));
        Assert.Contains("hash", mismatch, StringComparison.Ordinal);
    }

    [Fact]
    public void AMirrorIndexRoundTripsAndIsReadStrictly()
    {
        Key32 epochKey = new(RandomNumberGenerator.GetBytes(32));
        Key32 feedId = new(RandomNumberGenerator.GetBytes(32));
        MirrorEntry a = new(Hashing.Blake3([1]), Hashing.Blake3([2]), 1);
        MirrorEntry b = new(Hashing.Blake3([3]), Hashing.Blake3([4]), 1);
        MirrorIndex index = MirrorIndex.Create(feedId, 2, 5, [b, a, a]);
        Assert.Equal(2, index.Entries.Count);
        Assert.Equal("index/5", index.Path);
        Assert.Equal("c/" + Convert.ToHexStringLower(a.Cipher.Bytes.Span), MirrorIndex.CipherPath(a.Cipher));

        Assert.True(MirrorIndex.TryDecrypt(index.Encrypt(epochKey), epochKey, out MirrorIndex? back, out string? error), error);
        Assert.Equal((feedId, 2L, 5L), (back.FeedId, back.Epoch, back.Seq));
        Assert.Equal(index.Entries, back.Entries);
        Assert.False(MirrorIndex.TryDecrypt(index.Encrypt(epochKey), new Key32(RandomNumberGenerator.GetBytes(32)), out _, out _));

        // The epoch inside must match the ciphertext's; entries must be sorted and unique; the JSON canonical.
        byte[] otherEpoch = EncryptedBlob.Encrypt(index.ToCanonicalJson(), MirrorIndex.Key(epochKey), 3);
        Assert.False(MirrorIndex.TryDecrypt(otherEpoch, epochKey, out _, out string? epochError));
        Assert.Contains("epoch", epochError, StringComparison.Ordinal);
        Assert.True(MirrorIndex.TryParse(index.ToCanonicalJson(), out _, out string? parseError), parseError);
        Assert.False(MirrorIndex.TryParse((index with { Entries = [.. index.Entries.Reverse()] }).ToCanonicalJson(), out _, out string? unsorted));
        Assert.Contains("sorted", unsorted, StringComparison.Ordinal);
        Assert.False(MirrorIndex.TryParse((index with { Entries = [a, a] }).ToCanonicalJson(), out _, out _));
        string json = System.Text.Encoding.UTF8.GetString(index.ToCanonicalJson());
        Assert.False(MirrorIndex.TryParse(System.Text.Encoding.UTF8.GetBytes(json.Replace(",\"seq\"", ", \"seq\"", StringComparison.Ordinal)), out _, out _));
    }

    [Fact]
    public void ReadersAreSignedSortedAndUnique()
    {
        JsonElement alice = TestVectors.Json("keys.json").GetProperty("users")[0];
        using Ed25519KeyPair primary = Ed25519KeyPair.FromSeed(alice.GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
        EndpointKey[] endpoints = [.. Enumerable.Range(0, 3).Select(_ => new EndpointKey(new Key32(RandomNumberGenerator.GetBytes(32))))];
        ReadersDocument readers = ReadersDocument.Create("mirror-main-1", 1, [endpoints[2], endpoints[0], endpoints[1], endpoints[0]], primary);
        Assert.Equal([.. endpoints.Select(e => e.ToString()).Order(StringComparer.Ordinal)], readers.Endpoints.Select(e => e.ToString()));
        Assert.True(ReadersDocument.TryParse(readers.State.StoredBytes, out _, out string? error), error);
        Assert.Throws<ArgumentException>(() => ReadersDocument.Create("main", 1, endpoints, primary));
    }

    private static byte[] Flip(byte[] bytes, int at)
    {
        byte[] copy = [.. bytes];
        copy[at] ^= 0x40;
        return copy;
    }

    private static byte[] Pattern(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i % 251))];

    private static byte[] X25519Agree(byte[] secret, byte[] publicKey)
    {
        using NSec.Cryptography.Key key = NSec.Cryptography.Key.Import(NSec.Cryptography.KeyAgreementAlgorithm.X25519, secret, NSec.Cryptography.KeyBlobFormat.RawPrivateKey);
        NSec.Cryptography.PublicKey other = NSec.Cryptography.PublicKey.Import(NSec.Cryptography.KeyAgreementAlgorithm.X25519, publicKey, NSec.Cryptography.KeyBlobFormat.RawPublicKey);
        using NSec.Cryptography.SharedSecret shared = NSec.Cryptography.KeyAgreementAlgorithm.X25519.Agree(key, other, new NSec.Cryptography.SharedSecretCreationParameters { ExportPolicy = NSec.Cryptography.KeyExportPolicies.AllowPlaintextExport })!;
        return shared.Export(NSec.Cryptography.SharedSecretBlobFormat.RawSharedSecret);
    }

    private static string Here(string name) => TestVectors.RepoPath(Path.Combine("tests", "BitBook.Core.Tests", "Encryption", name));
}
