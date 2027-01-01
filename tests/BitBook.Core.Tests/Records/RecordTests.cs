// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Records;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Core.Tests.Records;

/// <summary>Record models and validation (SPEC §6) against the vectors, plus constructed invalid records.</summary>
public sealed class RecordTests
{
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");
    private static readonly JsonElement AliceKeys = TestVectors.Json("keys.json").GetProperty("users")[0];
    private static readonly JsonElement BobKeys = TestVectors.Json("keys.json").GetProperty("users")[1];
    private static readonly IdentityKey Alice = IdentityKey.Parse(AliceKeys.GetProperty("identity").Str("bech32m"));
    private static readonly IdentityKey Bob = IdentityKey.Parse(BobKeys.GetProperty("identity").Str("bech32m"));

    [Theory]
    [InlineData("files/a-profile-1.md", RecordKind.Profile, "main")]
    [InlineData("files/a-post-1.md", RecordKind.Post, "main")]
    [InlineData("files/b-comment-1.md", RecordKind.Comment, "main")]
    [InlineData("files/a-delete-1.md", RecordKind.Delete, "main")]
    [InlineData("files/a-chat-1.md", RecordKind.Chat, "chat")]
    public void VectorRecordsReadAndValidateInTheirFeed(string file, RecordKind kind, string feed)
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes(file), out Record? record, out string? error), error);
        Assert.Equal(kind, record.Kind);
        RecordContext context = new(Alice, feed == "chat" ? $"chat-{Bob}" : feed, FeedPath(file));
        Assert.Null(RecordValidator.Validate(record, context));
    }

    [Fact]
    public void PostFieldsAreTyped()
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/a-post-1.md"), out Record? record, out _));
        PostRecord post = Assert.IsType<PostRecord>(record);
        Attachment attachment = Assert.Single(post.Attachments);
        Assert.Equal(BlobKind.Raw, attachment.Blob);
        Assert.Equal(attachment.FileHash, attachment.Hash);
        Assert.Equal(Hashing.Blake3(TestVectors.Bytes("files/a-note.txt")), attachment.FileHash);
        Assert.Equal("main", post.Audience);
        Assert.StartsWith("Hello from **BitBook**", post.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void AudienceMismatchIsCaughtByTheValidator()
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/invalid/post-audience-mismatch.md"), out Record? record, out string? error), error);
        string? why = RecordValidator.Validate(record, new RecordContext(Alice, "main", FeedPath("files/a-post-1.md")));
        Assert.Contains("audience", why, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsInTheWrongPlaceAreRejected()
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/a-post-1.md"), out Record? post, out _));
        string path = FeedPath("files/a-post-1.md");
        Assert.NotNull(RecordValidator.Validate(post, new RecordContext(Alice, "main", path.Replace("posts/", "comments/", StringComparison.Ordinal))));
        Assert.NotNull(RecordValidator.Validate(post, new RecordContext(Alice, "main", path.Replace("/09/", "/10/", StringComparison.Ordinal))));
        Assert.NotNull(RecordValidator.Validate(post, new RecordContext(Bob, "main", path)));
        Assert.NotNull(RecordValidator.Validate(post, new RecordContext(Alice, "aud-close", path)));

        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/a-chat-1.md"), out Record? chat, out _));
        Assert.NotNull(RecordValidator.Validate(chat, new RecordContext(Alice, "main", FeedPath("files/a-chat-1.md"))));
        Assert.NotNull(RecordValidator.Validate(chat, new RecordContext(Alice, $"chat-{Alice}", FeedPath("files/a-chat-1.md"))));

        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/b-comment-1.md"), out Record? comment, out _));
        Assert.NotNull(RecordValidator.Validate(comment, new RecordContext(Bob, "main", FeedPath("files/b-comment-1.md"))));
        Assert.Null(RecordValidator.Validate(comment, new RecordContext(Bob, $"chat-{Alice}", FeedPath("files/b-comment-1.md"))));
    }

    [Fact]
    public void WriterProducesEveryKindAndTheReaderAgrees()
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(AliceKeys.GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
        DateTimeOffset now = Rfc3339.Parse("2026-09-25T12:00:00Z");
        RecordTarget target = new(Alice, Ulid.FromParts(now.ToUnixTimeMilliseconds(), new byte[10]));
        Ulid id = Ulid.FromParts(now.ToUnixTimeMilliseconds() + 1, new byte[10]);
        RecordHeader header = new(id, Alice, now, "org.example.importer/1.2.0");

        Attachment note = new($"media/{RecordValidator.YearMonth(id)}/{id}/note.txt", null, "text/plain", 3, Hashing.Blake3("abc"u8), BlobKind.Raw, Hashing.Blake3("abc"u8), null);
        (byte[] File, RecordKind Kind, string Feed)[] cases =
        [
            (RecordWriter.Post(header, "aud-close", [note], "Hi!", signer), RecordKind.Post, "aud-close"),
            (RecordWriter.Chat(header, Bob, [], "Hello", signer), RecordKind.Chat, $"chat-{Bob}"),
            (RecordWriter.Profile(header, 2, "Alice", null, "Bio", signer), RecordKind.Profile, "main"),
            (RecordWriter.Edit(header, target, [], "Fixed a typo", signer), RecordKind.Edit, "main"),
            (RecordWriter.Delete(header, target, signer), RecordKind.Delete, "main"),
        ];
        foreach ((byte[] file, RecordKind kind, string feed) in cases)
        {
            Assert.True(RecordReader.TryRead(file, out Record? record, out string? error), error);
            Assert.Equal(kind, record.Kind);
            Assert.Equal("org.example.importer/1.2.0", record.Generator);
            Assert.True(record.Source.Verify(new Key32(signer.PublicKey.Span)));
            string path = RecordValidator.ExpectedPath(kind, id)!;
            Assert.Null(RecordValidator.Validate(record, new RecordContext(Alice, feed, path)));
        }

        RecordHeader bobHeader = new(id, Bob, now);
        byte[] reaction = RecordWriter.Reaction(bobHeader, target, "👍", signer);
        Assert.True(RecordReader.TryRead(reaction, out Record? r, out _));
        Assert.Null(RecordValidator.Validate(r, new RecordContext(Alice, "main", RecordValidator.ExpectedPath(RecordKind.Reaction, id)!)));
    }

    [Fact]
    public void StructuralLimitsAreEnforced()
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(new byte[32]);
        DateTimeOffset now = Rfc3339.Parse("2026-09-25T12:00:00Z");
        Ulid id = Ulid.FromParts(now.ToUnixTimeMilliseconds(), new byte[10]);
        RecordHeader header = new(id, Alice, now);
        RecordTarget target = new(Alice, id);
        HashValue h = Hashing.Blake3("x"u8);
        string media = $"media/{RecordValidator.YearMonth(id)}/{id}/";

        Assert.Throws<ArgumentException>(() => RecordWriter.Post(header, "main", [], new string('a', Limits.PostBodyBytes + 1), signer));
        Assert.Throws<ArgumentException>(() => RecordWriter.Reaction(header, target, new string('x', Limits.ReactionBytes + 1), signer));
        Assert.Throws<ArgumentException>(() => RecordWriter.Profile(header, 1, new string('n', Limits.NameBytes + 1), null, string.Empty, signer));
        Assert.Throws<ArgumentException>(() => RecordWriter.Profile(header, 1, "A", null, new string('b', Limits.BioBytes + 1), signer));
        Assert.Throws<ArgumentException>(() => RecordWriter.Post(header, "main", [.. Enumerable.Repeat(new Attachment(media + "a", null, "x/y", 1, h, BlobKind.Raw, h, null), Limits.AttachmentsPerRecord + 1)], "x", signer));

        Attachment tooBigRaw = new(media + "big.bin", null, "application/octet-stream", Limits.RawBlobMaxBytes + 1, h, BlobKind.Raw, h, null);
        Attachment smallHashSeq = new(media + "s.bin", null, "application/octet-stream", 10, h, BlobKind.HashSeq, Hashing.Blake3("y"u8), Limits.PartSizeBytes);
        Attachment wrongPart = new(media + "p.bin", null, "application/octet-stream", Limits.RawBlobMaxBytes + 1, h, BlobKind.HashSeq, Hashing.Blake3("y"u8), 1024);
        Attachment rawHashMismatch = new(media + "m.bin", null, "application/octet-stream", 1, h, BlobKind.Raw, Hashing.Blake3("y"u8), null);
        foreach (Attachment bad in new[] { tooBigRaw, smallHashSeq, wrongPart, rawHashMismatch })
        {
            Assert.Throws<ArgumentException>(() => RecordWriter.Post(header, "main", [bad], "x", signer));
        }

        Attachment good = new(media + "big.bin", null, "video/mp4", Limits.RawBlobMaxBytes + 1, h, BlobKind.HashSeq, Hashing.Blake3("y"u8), Limits.PartSizeBytes);
        Assert.True(RecordReader.TryRead(RecordWriter.Post(header, "main", [good], "x", signer), out _, out string? error), error);
    }

    [Theory]
    [InlineData("media/2026/11/01JC0000000000000000000000/avatar.webp", true)]
    [InlineData("media/../../../../.ssh/id.png", false)]
    [InlineData("media//x.png", false)]
    [InlineData("media/a\\..\\x.png", false)]
    [InlineData("posts/x.png", false)]
    public void AnAvatarIsAPathInsideTheFeed(string avatar, bool valid)
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(new byte[32]);
        DateTimeOffset now = Rfc3339.Parse("2026-09-25T12:00:00Z");
        RecordHeader header = new(Ulid.FromParts(now.ToUnixTimeMilliseconds(), new byte[10]), Alice, now);
        byte[] file = RecordWriter.Profile(header, 1, "Alice", "media/AVATAR", string.Empty, signer);
        string with = System.Text.Encoding.UTF8.GetString(file).Replace("media/AVATAR", avatar, StringComparison.Ordinal);
        Assert.True(RecordReader.TryRead(System.Text.Encoding.UTF8.GetBytes(with), out Record? record, out string? error) == valid, error);
        Assert.Equal(valid ? avatar : null, (record as ProfileRecord)?.Avatar);
    }

    [Fact]
    public void AttachmentsMustLiveUnderTheirRecordsMediaFolder()
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(new byte[32]);
        DateTimeOffset now = Rfc3339.Parse("2026-09-25T12:00:00Z");
        Ulid id = Ulid.FromParts(now.ToUnixTimeMilliseconds(), new byte[10]);
        Ulid other = Ulid.FromParts(now.ToUnixTimeMilliseconds(), [1, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        HashValue h = Hashing.Blake3("x"u8);
        foreach (string path in new[] { $"media/2026/09/{other}/a.txt", $"media/2026/10/{id}/a.txt", $"media/2026/09/{id}/../a.txt", $"media/2026/09/{id}/CON.txt", $"media/2026/09/{id}/a b.txt", $"posts/{id}/a.txt" })
        {
            byte[] file = RecordWriter.Post(new RecordHeader(id, Alice, now), "main", [new Attachment(path, null, "text/plain", 1, h, BlobKind.Raw, h, null)], "x", signer);
            Assert.True(RecordReader.TryRead(file, out Record? record, out _));
            Assert.NotNull(RecordValidator.Validate(record, new RecordContext(Alice, "main", RecordValidator.ExpectedPath(RecordKind.Post, id)!)));
        }
    }

    [Fact]
    public void UnknownKindsAreKeptOnlyUnderX()
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(new byte[32]);
        byte[] file = SignedRecord.Create(new JsonObject([
            new("format", new JsonInt(1)),
            new("kind", new JsonString("poll")),
            new("id", new JsonString("01M3C0D070GDC03V0XYDPW9HEA")),
            new("author", new JsonString(Alice.ToString())),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
            new("created", new JsonString("2026-09-25T10:05:00Z")),
            new("question", new JsonString("Pizza?")),
        ]), string.Empty, signer);
        Assert.True(RecordReader.TryRead(file, out Record? record, out string? error), error);
        UnknownRecord unknown = Assert.IsType<UnknownRecord>(record);
        Assert.Equal("poll", unknown.Name);
        Assert.Equal("Pizza?", unknown.Source.FrontMatter.GetString("question"));
        Assert.Null(RecordValidator.Validate(record, new RecordContext(Alice, "main", "x/poll/01M3C0D070GDC03V0XYDPW9HEA.md")));
        Assert.NotNull(RecordValidator.Validate(record, new RecordContext(Alice, "main", "posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md")));
    }

    private static string FeedPath(string file)
    {
        return Documents.GetProperty("documents").EnumerateArray().Single(d => d.Str("file") == file.Replace("files/invalid/post-audience-mismatch.md", "files/a-post-1.md", StringComparison.Ordinal)).Str("feed_path");
    }
}
