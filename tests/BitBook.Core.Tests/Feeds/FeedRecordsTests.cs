// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Records;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Core.Tests.Feeds;

/// <summary>Edits, deletes, comments and reactions applied to a feed's records (SPEC §6.4, §6.6).</summary>
public sealed class FeedRecordsTests
{
    private static readonly JsonElement Users = TestVectors.Json("keys.json").GetProperty("users");
    private static readonly IdentityKey Alice = IdentityKey.Parse(Users[0].GetProperty("identity").Str("bech32m"));
    private static readonly IdentityKey Bob = IdentityKey.Parse(Users[1].GetProperty("identity").Str("bech32m"));
    private static readonly DateTimeOffset Time = Rfc3339.Parse("2026-09-25T12:00:00Z");

    [Fact]
    public void TheVectorDeleteHidesThePostAndItsComment()
    {
        Record post = Vector("files/a-post-1.md");
        Record comment = Vector("files/b-comment-1.md");
        Record delete = Vector("files/a-delete-1.md");
        RecordTarget key = new(post.Author, post.Id);

        FeedRecords before = FeedRecords.Build([post, comment]);
        Assert.Equal(post, Assert.Single(before.Posts).Record);
        Assert.Equal(comment, Assert.Single(before.CommentsOn(key)).Record);

        FeedRecords after = FeedRecords.Build([delete, comment, post]);
        Assert.Empty(after.Posts);
        Assert.Null(after.Find(key));
        Assert.Contains(key, after.Deleted);
        Assert.Empty(after.Pending);

        // A delete that arrives first waits for its target, then applies.
        Assert.Equal(delete, Assert.Single(FeedRecords.Build([delete]).Pending));
    }

    [Fact]
    public void TheLatestEditByUlidWinsInAnyOrder()
    {
        using Ed25519KeyPair alice = Signing(0);
        Attachment photo = new("media/2026/09/x/a.jpg", null, "image/jpeg", 3, Hashing.Blake3("a"u8), BlobKind.Raw, Hashing.Blake3("a"u8), null);
        Record post = Read(RecordWriter.Post(Header(Alice, 0), "main", [photo], "original", alice));
        RecordTarget key = new(Alice, post.Id);
        Record keepsAttachments = Read(RecordWriter.Edit(Header(Alice, 1), key, [photo], "first edit", alice));
        Record dropsAttachments = Read(RecordWriter.Edit(Header(Alice, 2), key, [], "second edit", alice));

        foreach (Record[] order in new Record[][] { [post, keepsAttachments, dropsAttachments], [dropsAttachments, post, keepsAttachments] })
        {
            RecordView view = FeedRecords.Build(order).Find(key)!;
            Assert.Equal("second edit", view.Body);
            Assert.Empty(view.Attachments);
            Assert.Equal(dropsAttachments, view.LatestEdit);
            Assert.Equal("original", view.Record.Body); // the original is never modified
        }

        RecordView once = FeedRecords.Build([keepsAttachments, post]).Find(key)!;
        Assert.Equal("first edit", once.Body);
        Assert.Equal(photo, Assert.Single(once.Attachments));
    }

    [Fact]
    public void ReactionsAndCommentsAttachToTheirTargetAndUnReactingDeletes()
    {
        using Ed25519KeyPair alice = Signing(0);
        using Ed25519KeyPair bob = Ed25519KeyPair.FromSeed(Users[1].GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
        Record post = Read(RecordWriter.Post(Header(Alice, 0), "main", [], "hi", alice));
        RecordTarget key = new(Alice, post.Id);
        Record like = Read(RecordWriter.Reaction(Header(Bob, 1), key, "👍", bob));
        Record heart = Read(RecordWriter.Reaction(Header(Bob, 2), key, "❤️", bob));
        Record comment = Read(RecordWriter.Comment(Header(Bob, 3), key, "nice", bob));
        Record fixedComment = Read(RecordWriter.Edit(Header(Bob, 5), new RecordTarget(Bob, comment.Id), [], "very nice", bob));
        Record unlike = Read(RecordWriter.Delete(Header(Bob, 4), new RecordTarget(Bob, like.Id), bob));

        FeedRecords view = FeedRecords.Build([post, like, heart, comment, fixedComment, unlike]);
        Assert.Equal("❤️", Assert.Single(view.ReactionsOn(key)).Reaction);
        Assert.Equal("very nice", Assert.Single(view.CommentsOn(key)).Body);
        Assert.Empty(view.Pending);
    }

    [Fact]
    public void RecordsSharingAnAuthorAndUlidAreAllWithheld()
    {
        using Ed25519KeyPair alice = Signing(0);
        Record post = Read(RecordWriter.Post(Header(Alice, 0), "main", [], "one", alice));
        Record clash = Read(RecordWriter.Comment(Header(Alice, 0), new RecordTarget(Alice, post.Id), "two", alice));
        Record profile = Read(RecordWriter.Profile(Header(Alice, 9), 1, "Alice", null, "bio", alice));

        FeedRecords view = FeedRecords.Build([post, clash, profile]);
        Assert.Empty(view.Posts);
        Assert.Equal(2, view.Duplicates.Count);
        Assert.Equal(profile, Assert.Single(view.Other));
    }

    private static RecordHeader Header(IdentityKey author, int offsetMs)
    {
        return new RecordHeader(Ulid.FromParts(Time.ToUnixTimeMilliseconds() + offsetMs, new byte[10]), author, Time);
    }

    private static Ed25519KeyPair Signing(int device)
    {
        return Ed25519KeyPair.FromSeed(Users[0].GetProperty("devices")[device].GetProperty("signing").Hex("seed_hex"));
    }

    private static Record Vector(string file)
    {
        return Read(TestVectors.Bytes(file));
    }

    private static Record Read(byte[] file)
    {
        Assert.True(RecordReader.TryRead(file, out Record? record, out string? error), error);
        return record;
    }
}
