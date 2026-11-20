// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Mirrors;

/// <summary>One file of a mirror feed: a plaintext file's hash, its ciphertext's hash, and its plaintext size.</summary>
/// <param name="Plain">The plaintext's BLAKE3 hash.</param>
/// <param name="Cipher">The ciphertext's BLAKE3 hash (it's stored at <c>c/&lt;hex&gt;</c>).</param>
/// <param name="Size">The plaintext's size in bytes.</param>
public sealed record MirrorEntry(HashValue Plain, HashValue Cipher, long Size);

/// <summary>
/// A mirror feed's index (SPEC §12.4): which ciphertext holds which plaintext file, for one feed and epoch. Stored
/// encrypted at <c>index/&lt;seq&gt;</c> with the key <c>BLAKE3.derive_key("bitbook/v1/mirror-index", EK)</c>; inside it's
/// the JCS form of <c>{ format, type: "mirror-index", feed: &lt;plaintext feed ID, hex&gt;, epoch, seq, entries }</c>,
/// entries sorted by <c>plain</c>. It's unsigned inside: the mirror feed's batches, signed by the primary, carry it.
/// </summary>
/// <param name="FeedId">The plaintext feed's ID.</param>
/// <param name="Epoch">The epoch.</param>
/// <param name="Seq">Its sequence number (each index is newer than the last).</param>
/// <param name="Entries">Its entries, sorted by plaintext hash, one per plaintext hash.</param>
public sealed record MirrorIndex(Key32 FeedId, long Epoch, long Seq, IReadOnlyList<MirrorEntry> Entries)
{
    /// <summary>The index key for an epoch key.</summary>
    public static Key32 Key(Key32 epochKey) => Hashing.DeriveKey(DomainTags.MirrorIndex, epochKey.Span);

    /// <summary>An index of <paramref name="entries"/> (sorted and made unique by plaintext hash here).</summary>
    public static MirrorIndex Create(Key32 feedId, long epoch, long seq, IEnumerable<MirrorEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfLessThan(epoch, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(seq, 1);
        return new MirrorIndex(feedId, epoch, seq, [.. entries.DistinctBy(e => e.Plain).OrderBy(e => e.Plain.ToString(), StringComparer.Ordinal)]);
    }

    /// <summary>The plaintext: the index's canonical JSON.</summary>
    public byte[] ToCanonicalJson()
    {
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("mirror-index")),
            new("feed", new JsonString(Convert.ToHexStringLower(FeedId.Span))),
            new("epoch", new JsonInt(Epoch)),
            new("seq", new JsonInt(Seq)),
            new("entries", new JsonArray(Entries.Select(e => (JsonValue)new JsonObject([
                new("plain", new JsonString(e.Plain.ToString())),
                new("cipher", new JsonString(e.Cipher.ToString())),
                new("size", new JsonInt(e.Size)),
            ])))),
        ]);
        return Jcs.SerializeUtf8(doc);
    }

    /// <summary>The stored form: the canonical JSON encrypted under the epoch's index key (SPEC §12.3 format).</summary>
    public byte[] Encrypt(Key32 epochKey) => EncryptedBlob.Encrypt(ToCanonicalJson(), Key(epochKey), Epoch);

    /// <summary>Decrypts and reads a stored index strictly. False, with the reason, for anything else.</summary>
    public static bool TryDecrypt(ReadOnlySpan<byte> stored, Key32 epochKey, [NotNullWhen(true)] out MirrorIndex? index, [NotNullWhen(false)] out string? error)
    {
        index = null;
        if (!EncryptedBlob.TryDecrypt(stored, Key(epochKey), expected: null, out byte[]? plaintext, out long epoch, out error))
        {
            return false;
        }

        if (!TryParse(plaintext, out index, out error))
        {
            return false;
        }

        if (index.Epoch != epoch)
        {
            index = null;
            error = "the index's epoch differs from its ciphertext's";
            return false;
        }

        return true;
    }

    /// <summary>Reads an index's canonical JSON strictly: the fields above, canonical bytes, entries sorted and unique.</summary>
    public static bool TryParse(ReadOnlySpan<byte> json, [NotNullWhen(true)] out MirrorIndex? index, [NotNullWhen(false)] out string? error)
    {
        index = null;
        if (!StrictJson.TryParse(json, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject d || d.GetInt("format") != ProtocolConstants.FormatVersion || d.GetString("type") != "mirror-index"
            || d.GetString("feed") is not string feedHex || feedHex.Length != 64 || !feedHex.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            || d.GetInt("epoch") is not long epoch || epoch < 1 || d.GetInt("seq") is not long seq || seq < 1
            || !d.TryGet("entries", out JsonValue? ev) || ev is not JsonArray items)
        {
            error = "not a mirror index";
            return false;
        }

        List<MirrorEntry> entries = [];
        foreach (JsonValue item in items.Items)
        {
            if (item is not JsonObject e || !HashValue.TryParse(e.GetString("plain"), out HashValue plain) || !HashValue.TryParse(e.GetString("cipher"), out HashValue cipher)
                || e.GetInt("size") is not long size || size < 0)
            {
                error = "an index entry needs plain, cipher and size";
                return false;
            }

            if (entries.Count > 0 && string.CompareOrdinal(entries[^1].Plain.ToString(), plain.ToString()) >= 0)
            {
                error = "index entries are sorted by plain, without duplicates";
                return false;
            }

            entries.Add(new MirrorEntry(plain, cipher, size));
        }

        MirrorIndex parsed = new(new Key32(Convert.FromHexString(feedHex)), epoch, seq, entries);
        if (!json.SequenceEqual(parsed.ToCanonicalJson()))
        {
            error = "the index isn't in canonical form";
            return false;
        }

        index = parsed;
        return true;
    }

    /// <summary>The path of the index in the mirror feed.</summary>
    public string Path => "index/" + Seq.ToString(CultureInfo.InvariantCulture);

    /// <summary>The path of a ciphertext in a mirror feed: <c>c/&lt;64 lowercase hex&gt;</c> (SPEC §4.1, E3).</summary>
    public static string CipherPath(HashValue cipher) => "c/" + Convert.ToHexStringLower(cipher.Bytes.Span);
}
