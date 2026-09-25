// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Records;

/// <summary>The common fields of a record being written.</summary>
/// <param name="Id">The record ULID.</param>
/// <param name="Author">The author (the feed owner, except for comments and reactions).</param>
/// <param name="Created">The creation time.</param>
/// <param name="Generator">The plugin that created it, if any (<c>&lt;plugin id&gt;/&lt;version&gt;</c>).</param>
public sealed record RecordHeader(Ulid Id, IdentityKey Author, DateTimeOffset Created, string? Generator = null);

/// <summary>
/// Writes signed records in the field order the vectors use: <c>format</c>, <c>kind</c>, <c>id</c>, <c>author</c>,
/// <c>signer</c>, <c>generator</c>, <c>created</c>, then the kind's fields. Every record it writes passes
/// <see cref="RecordReader"/>.
/// </summary>
public static class RecordWriter
{
    /// <summary>A post.</summary>
    public static byte[] Post(RecordHeader header, string audience, IReadOnlyList<Attachment> attachments, string body, Ed25519KeyPair signer)
    {
        List<KeyValuePair<string, JsonValue>> fields = [new("audience", new JsonString(audience))];
        AddAttachments(fields, attachments);
        return Write("post", header, fields, body, signer);
    }

    /// <summary>A chat message.</summary>
    public static byte[] Chat(RecordHeader header, IdentityKey to, IReadOnlyList<Attachment> attachments, string body, Ed25519KeyPair signer)
    {
        List<KeyValuePair<string, JsonValue>> fields = [new("to", new JsonString(to.ToString()))];
        AddAttachments(fields, attachments);
        return Write("chat", header, fields, body, signer);
    }

    /// <summary>A comment on a post.</summary>
    public static byte[] Comment(RecordHeader header, RecordTarget target, string body, Ed25519KeyPair signer)
    {
        return Write("comment", header, [Target(target)], body, signer);
    }

    /// <summary>A reaction to a post.</summary>
    public static byte[] Reaction(RecordHeader header, RecordTarget target, string reaction, Ed25519KeyPair signer)
    {
        return Write("reaction", header, [Target(target), new("reaction", new JsonString(reaction))], string.Empty, signer);
    }

    /// <summary>The profile.</summary>
    public static byte[] Profile(RecordHeader header, long seq, string name, string? avatar, string bio, Ed25519KeyPair signer)
    {
        List<KeyValuePair<string, JsonValue>> fields = [new("seq", new JsonInt(seq)), new("name", new JsonString(name))];
        if (avatar is not null)
        {
            fields.Add(new("avatar", new JsonString(avatar)));
        }

        return Write("profile", header, fields, bio, signer);
    }

    /// <summary>
    /// An edit of an own record. <paramref name="attachments"/> are the record's attachments after the edit: list the
    /// ones it keeps, or none to remove them all (SPEC §6.6, E5).
    /// </summary>
    public static byte[] Edit(RecordHeader header, RecordTarget target, IReadOnlyList<Attachment> attachments, string body, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        List<KeyValuePair<string, JsonValue>> fields = [Target(target)];
        AddAttachments(fields, attachments);
        return Write("edit", header, fields, body, signer);
    }

    /// <summary>A delete of an own record (empty body).</summary>
    public static byte[] Delete(RecordHeader header, RecordTarget target, Ed25519KeyPair signer)
    {
        return Write("delete", header, [Target(target)], string.Empty, signer);
    }

    private static byte[] Write(string kind, RecordHeader header, List<KeyValuePair<string, JsonValue>> kindFields, string body, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(signer);
        List<KeyValuePair<string, JsonValue>> fields =
        [
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("kind", new JsonString(kind)),
            new("id", new JsonString(header.Id.ToString())),
            new("author", new JsonString(header.Author.ToString())),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
        ];
        if (header.Generator is not null)
        {
            fields.Add(new("generator", new JsonString(header.Generator)));
        }

        fields.Add(new("created", new JsonString(Rfc3339.Format(header.Created))));
        fields.AddRange(kindFields);
        byte[] file = SignedRecord.Create(new JsonObject(fields), body, signer);
        return RecordReader.TryRead(file, out _, out string? error) ? file : throw new ArgumentException($"Invalid {kind} record: {error}.");
    }

    private static KeyValuePair<string, JsonValue> Target(RecordTarget target)
    {
        return new("target", new JsonObject([new("author", new JsonString(target.Author.ToString())), new("id", new JsonString(target.Id.ToString()))]));
    }

    private static void AddAttachments(List<KeyValuePair<string, JsonValue>> fields, IReadOnlyList<Attachment> attachments)
    {
        if (attachments.Count == 0)
        {
            return;
        }

        fields.Add(new("attachments", new JsonArray(attachments.Select(a =>
        {
            List<KeyValuePair<string, JsonValue>> m = [new("path", new JsonString(a.Path))];
            if (a.Thumb is not null)
            {
                m.Add(new("thumb", new JsonString(a.Thumb)));
            }

            m.Add(new("mime", new JsonString(a.Mime)));
            m.Add(new("size", new JsonInt(a.Size)));
            m.Add(new("file_hash", new JsonString(a.FileHash.ToString())));
            m.Add(new("blob", new JsonString(a.Blob == BlobKind.Raw ? "raw" : "hashseq")));
            m.Add(new("hash", new JsonString(a.Hash.ToString())));
            if (a.PartSize is long part)
            {
                m.Add(new("part_size", new JsonInt(part)));
            }

            return (JsonValue)new JsonObject(m);
        }))));
    }
}
