// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Tests.Formats;

/// <summary>SPEC §2.4–§2.5 against <c>jcs.json</c> and every file indexed by <c>documents.json</c>.</summary>
public sealed class SignedFormatVectorTests
{
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");

    [Fact]
    public void JcsCasesCanonicalizeExactly()
    {
        foreach (JsonElement c in TestVectors.Json("jcs.json").GetProperty("cases").EnumerateArray())
        {
            Assert.True(StrictJson.TryParse(c.Str("input"), out JsonValue? value, out string? error), $"{c.Str("name")}: {error}");
            Assert.Equal(c.Str("canonical"), Jcs.Serialize(value));
        }
    }

    [Fact]
    public void JcsRejectInputsAreRejected()
    {
        foreach (JsonElement c in TestVectors.Json("jcs.json").GetProperty("reject").EnumerateArray())
        {
            Assert.False(StrictJson.TryParse(c.Str("input"), out _, out _), c.Str("name"));
        }
    }

    [Fact]
    public void EverySignedJsonDocumentVerifiesAndIsCanonical()
    {
        int count = 0;
        foreach (JsonElement d in Documents.GetProperty("documents").EnumerateArray().Where(d => d.Str("format") == "json"))
        {
            byte[] bytes = TestVectors.Bytes(d.Str("file"));
            Key32 key = AnyKey(d.Str("verify_with"));
            Assert.True(SignedJson.TryVerify(bytes, d.Str("tag"), key, out JsonObject? doc, out string? error), $"{d.Str("file")}: {error}");
            Assert.Equal(bytes, Jcs.SerializeUtf8(doc));
            Assert.Equal(d.Str("payload"), Encoding.UTF8.GetString(SignedJson.Payload(doc)));
            Assert.Equal(d.Str("blake3"), Hashing.Blake3(bytes).ToString());
            count++;
        }

        Assert.True(count >= 15, $"only {count} JSON documents");
    }

    [Fact]
    public void SnapshotManifestIsCanonicalAndSortedByPath()
    {
        JsonElement m = Documents.GetProperty("documents").EnumerateArray().Single(d => d.Str("format") == "snapshot-manifest");
        byte[] bytes = TestVectors.Bytes(m.Str("file"));
        Assert.True(SignedJson.TryParseCanonical(bytes, out JsonValue? value, out string? error), error);
        JsonArray files = (JsonArray)((JsonObject)value).Members.Single(x => x.Key == "files").Value;
        List<string> paths = [.. files.Items.Select(f => ((JsonObject)f).GetString("path")!)];
        Assert.Equal(paths.Order(StringComparer.Ordinal), paths);
    }

    [Fact]
    public void EveryRecordVerifiesAndRoundTripsThroughTheWriter()
    {
        int count = 0;
        foreach (JsonElement d in Documents.GetProperty("documents").EnumerateArray().Where(d => d.Str("format") == "markdown"))
        {
            byte[] bytes = TestVectors.Bytes(d.Str("file"));
            Assert.True(SignedRecord.TryParse(bytes, out SignedRecord? record, out string? error), $"{d.Str("file")}: {error}");
            Assert.True(record.Verify(AnyKey(d.Str("verify_with"))), d.Str("file"));
            Assert.Equal(d.Str("payload"), Encoding.UTF8.GetString(record.Payload.Span));
            Assert.Equal(bytes, record.Reserialize());
            count++;
        }

        Assert.True(count >= 5, $"only {count} records");
    }

    [Fact]
    public void InvalidFilesAreRejectedForTheirStatedReason()
    {
        foreach (JsonElement d in Documents.GetProperty("invalid").EnumerateArray())
        {
            string file = d.Str("file");
            string reason = d.Str("must_reject_because");
            bool signatureValid = d.GetProperty("signature_valid").GetBoolean();
            if (reason.StartsWith("claim:", StringComparison.Ordinal))
            {
                continue; // claims are a devices.json rule: DeviceListTests.InvalidListsAreRejected covers this file
            }

            bool verified = Verify(file, d.Str("tag"), d.Str("verify_with"));
            if (signatureValid)
            {
                Assert.True(verified, $"{file}: its signature is valid; a later rule rejects it ({reason})");
            }
            else
            {
                Assert.False(verified, $"{file} must be rejected: {reason}");
            }
        }
    }

    private static bool Verify(string file, string tag, string keyText)
    {
        byte[] bytes = TestVectors.Bytes(file);
        if (!Bech32m.TryDecodeKey(keyText, keyText[..keyText.LastIndexOf('1')], out Key32 key, out _))
        {
            return false;
        }

        return file.EndsWith(".md", StringComparison.Ordinal)
            ? SignedRecord.TryParse(bytes, out SignedRecord? record, out _) && record.Verify(key)
            : SignedJson.TryVerify(bytes, tag, key, out _, out _);
    }

    private static Key32 AnyKey(string bech)
    {
        Assert.True(Bech32m.TryDecodeKey(bech, bech[..bech.LastIndexOf('1')], out Key32 key, out string? error), error);
        return key;
    }
}
