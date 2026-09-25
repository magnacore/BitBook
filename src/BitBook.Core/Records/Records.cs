// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Records;

/// <summary>The kind of a record (SPEC §6.1).</summary>
public enum RecordKind
{
    /// <summary>A kind this version doesn't know. It's stored but not displayed (SPEC §17.1).</summary>
    Unknown,

    /// <summary>A post (SPEC §6.2).</summary>
    Post,

    /// <summary>A chat message (SPEC §6.3).</summary>
    Chat,

    /// <summary>A comment (SPEC §6.4).</summary>
    Comment,

    /// <summary>A reaction (SPEC §6.4).</summary>
    Reaction,

    /// <summary>The profile (SPEC §6.5).</summary>
    Profile,

    /// <summary>An edit of an own record (SPEC §6.6).</summary>
    Edit,

    /// <summary>A delete of an own record (SPEC §6.6).</summary>
    Delete,
}

/// <summary>How an attachment's bytes are stored (SPEC §6.8).</summary>
public enum BlobKind
{
    /// <summary>One raw blob (files up to 256 MiB).</summary>
    Raw,

    /// <summary>A hash sequence of 32 MiB parts (larger files).</summary>
    HashSeq,
}

/// <summary>An attachment (SPEC §6.8).</summary>
/// <param name="Path">The file's path in the feed, under <c>media/</c>.</param>
/// <param name="Thumb">The thumbnail's path, if any.</param>
/// <param name="Mime">The media type.</param>
/// <param name="Size">The file size in bytes.</param>
/// <param name="FileHash">The BLAKE3 of the whole file.</param>
/// <param name="Blob">Raw or hash sequence.</param>
/// <param name="Hash">The blob hash: <see cref="FileHash"/> for raw, the hash-sequence blob otherwise.</param>
/// <param name="PartSize">The part size, for hash sequences only.</param>
public sealed record Attachment(string Path, string? Thumb, string Mime, long Size, HashValue FileHash, BlobKind Blob, HashValue Hash, long? PartSize);

/// <summary>A reference to another record: its author and ULID (SPEC §6.4, §6.6).</summary>
/// <param name="Author">The target's author.</param>
/// <param name="Id">The target's ULID.</param>
public sealed record RecordTarget(IdentityKey Author, Ulid Id);

/// <summary>
/// A parsed, structurally valid record. Contextual rules (the feed, the path, the signer's rights) are checked by
/// <see cref="RecordValidator"/>, and signatures by the feed layer.
/// </summary>
/// <param name="Kind">The kind.</param>
/// <param name="KindName">The kind as written (kept for unknown kinds).</param>
/// <param name="Id">The record ULID.</param>
/// <param name="Author">The author's identity.</param>
/// <param name="Signer">The signing device.</param>
/// <param name="Generator">The plugin that created it, if any.</param>
/// <param name="Created">The author-claimed creation time.</param>
/// <param name="Body">The Markdown body.</param>
/// <param name="Source">The signed file it came from, with every field (unknown ones included).</param>
public abstract record Record(
    RecordKind Kind, string KindName, Ulid Id, IdentityKey Author, SigningKey Signer, string? Generator, DateTimeOffset Created, string Body, SignedRecord Source);

/// <summary>A post (SPEC §6.2).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Audience">The feed name it lives in.</param>
/// <param name="Attachments">Its attachments.</param>
public sealed record PostRecord(RecordCommon Common, string Audience, IReadOnlyList<Attachment> Attachments)
    : Record(RecordKind.Post, "post", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>A chat message (SPEC §6.3).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="To">The recipient.</param>
/// <param name="Attachments">Its attachments.</param>
public sealed record ChatRecord(RecordCommon Common, IdentityKey To, IReadOnlyList<Attachment> Attachments)
    : Record(RecordKind.Chat, "chat", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>A comment (SPEC §6.4).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Target">The post commented on.</param>
public sealed record CommentRecord(RecordCommon Common, RecordTarget Target)
    : Record(RecordKind.Comment, "comment", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>A reaction (SPEC §6.4).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Target">The post reacted to.</param>
/// <param name="Reaction">The emoji or short string (at most 32 bytes).</param>
public sealed record ReactionRecord(RecordCommon Common, RecordTarget Target, string Reaction)
    : Record(RecordKind.Reaction, "reaction", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>The profile (SPEC §6.5), the only replaceable record.</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Seq">The version number.</param>
/// <param name="Name">The display name (at most 64 bytes).</param>
/// <param name="Avatar">A path under <c>media/</c>, if any.</param>
public sealed record ProfileRecord(RecordCommon Common, long Seq, string Name, string? Avatar)
    : Record(RecordKind.Profile, "profile", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>An edit of an own record (SPEC §6.6).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Target">The record edited.</param>
/// <param name="Attachments">Replacement attachments, or <see langword="null"/> to keep the target's.</param>
public sealed record EditRecord(RecordCommon Common, RecordTarget Target, IReadOnlyList<Attachment>? Attachments)
    : Record(RecordKind.Edit, "edit", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>A delete of an own record (SPEC §6.6). The body is empty.</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Target">The record deleted.</param>
public sealed record DeleteRecord(RecordCommon Common, RecordTarget Target)
    : Record(RecordKind.Delete, "delete", Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>A record of a kind this version doesn't know: stored, not displayed (SPEC §17.1).</summary>
/// <param name="Common">The common fields.</param>
/// <param name="Name">The kind as written.</param>
public sealed record UnknownRecord(RecordCommon Common, string Name)
    : Record(RecordKind.Unknown, Name, Common.Id, Common.Author, Common.Signer, Common.Generator, Common.Created, Common.Body, Common.Source);

/// <summary>The fields every record has (SPEC §6.1).</summary>
/// <param name="Id">The ULID.</param>
/// <param name="Author">The author.</param>
/// <param name="Signer">The signing device.</param>
/// <param name="Generator">The plugin that created it, if any.</param>
/// <param name="Created">The claimed creation time.</param>
/// <param name="Body">The body.</param>
/// <param name="Source">The signed file.</param>
public sealed record RecordCommon(Ulid Id, IdentityKey Author, SigningKey Signer, string? Generator, DateTimeOffset Created, string Body, SignedRecord Source);
