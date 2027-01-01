// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Formats;

namespace BitBook.Core.Records;

/// <summary>Reads a signed record file into a typed <see cref="Record"/>, checking its structural rules (SPEC §6, §16).</summary>
public static class RecordReader
{
    /// <summary>Parses and structurally validates a record file. It doesn't verify the signature.</summary>
    public static bool TryRead(ReadOnlySpan<byte> file, [NotNullWhen(true)] out Record? record, [NotNullWhen(false)] out string? error)
    {
        record = null;
        if (file.Length > Limits.RecordFileBytes)
        {
            error = $"record file larger than {Limits.RecordFileBytes} bytes (SPEC §16)";
            return false;
        }

        if (!SignedRecord.TryParse(file, out SignedRecord? signed, out error))
        {
            return false;
        }

        try
        {
            record = Build(signed);
            error = null;
            return true;
        }
        catch (FormatException e)
        {
            error = e.Message;
            return false;
        }
    }

    private static Record Build(SignedRecord signed)
    {
        JsonObject f = signed.FrontMatter;
        if (f.GetInt("format") != ProtocolConstants.FormatVersion)
        {
            throw new FormatException("format must be 1");
        }

        string kind = Required(f, "kind");
        RecordCommon common = new(
            Ulid.TryParse(Required(f, "id"), out Ulid id) ? id : throw new FormatException("id isn't a canonical ULID"),
            IdentityKey.TryParse(Required(f, "author"), out IdentityKey author) ? author : throw new FormatException("author isn't an identity key"),
            SigningKey.TryParse(Required(f, "signer"), out SigningKey signer) ? signer : throw new FormatException("signer isn't a signing key"),
            f.TryGet("generator", out _) ? Required(f, "generator") : null,
            Rfc3339.TryParse(Required(f, "created"), out DateTimeOffset created) ? created : throw new FormatException("created isn't an RFC 3339 timestamp"),
            signed.Body,
            signed);

        return kind switch
        {
            "post" => BuildPost(f, common),
            "chat" => new ChatRecord(common, Identity(f, "to"), Attachments(f, required: false) ?? []),
            "comment" => new CommentRecord(common, Target(f)),
            "reaction" => BuildReaction(f, common),
            "profile" => BuildProfile(f, common),
            "edit" => new EditRecord(common, Target(f), Attachments(f, required: false) ?? []),
            "delete" => common.Body.Length == 0 ? new DeleteRecord(common, Target(f)) : throw new FormatException("a delete record's body must be empty (SPEC §6.6)"),
            _ => new UnknownRecord(common, kind),
        };
    }

    private static PostRecord BuildPost(JsonObject f, RecordCommon common)
    {
        if (Encoding.UTF8.GetByteCount(common.Body) > Limits.PostBodyBytes)
        {
            throw new FormatException($"post body larger than {Limits.PostBodyBytes} bytes (SPEC §6.2)");
        }

        return new PostRecord(common, Required(f, "audience"), Attachments(f, required: false) ?? []);
    }

    private static ReactionRecord BuildReaction(JsonObject f, RecordCommon common)
    {
        string reaction = Required(f, "reaction");
        if (reaction.Length == 0 || Encoding.UTF8.GetByteCount(reaction) > Limits.ReactionBytes)
        {
            throw new FormatException($"a reaction is 1 to {Limits.ReactionBytes} bytes of UTF-8 (SPEC §6.4)");
        }

        return new ReactionRecord(common, Target(f), reaction);
    }

    private static ProfileRecord BuildProfile(JsonObject f, RecordCommon common)
    {
        string name = Required(f, "name");
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > Limits.NameBytes)
        {
            throw new FormatException($"a profile name is 1 to {Limits.NameBytes} bytes (SPEC §6.5)");
        }

        if (Encoding.UTF8.GetByteCount(common.Body) > Limits.BioBytes)
        {
            throw new FormatException($"a bio is at most {Limits.BioBytes} bytes (SPEC §6.5)");
        }

        long seq = f.GetInt("seq") is long s && s >= 1 ? s : throw new FormatException("a profile needs seq ≥ 1");
        string? avatar = f.TryGet("avatar", out _) ? Required(f, "avatar") : null;
        if (avatar is not null && (!avatar.StartsWith("media/", StringComparison.Ordinal) || FeedPaths.CheckSyntax(avatar) is not null))
        {
            throw new FormatException("a profile avatar is a path under media/ (SPEC §4.1, §6.5)");
        }

        return new ProfileRecord(common, seq, name, avatar);
    }

    private static IReadOnlyList<Attachment>? Attachments(JsonObject f, bool required)
    {
        if (!f.TryGet("attachments", out JsonValue? value))
        {
            return required ? throw new FormatException("attachments missing") : null;
        }

        if (value is not JsonArray list)
        {
            throw new FormatException("attachments must be a list");
        }

        if (list.Items.Count > Limits.AttachmentsPerRecord)
        {
            throw new FormatException($"more than {Limits.AttachmentsPerRecord} attachments (SPEC §16)");
        }

        return [.. list.Items.Select(ParseAttachment)];
    }

    private static Attachment ParseAttachment(JsonValue value)
    {
        if (value is not JsonObject a)
        {
            throw new FormatException("an attachment must be a mapping");
        }

        long size = a.GetInt("size") is long s && s >= 0 ? s : throw new FormatException("an attachment needs size ≥ 0");
        HashValue fileHash = HashValue.TryParse(a.GetString("file_hash"), out HashValue fh) ? fh : throw new FormatException("an attachment needs file_hash");
        HashValue hash = HashValue.TryParse(a.GetString("hash"), out HashValue h) ? h : throw new FormatException("an attachment needs hash");
        BlobKind blob = a.GetString("blob") switch
        {
            "raw" => BlobKind.Raw,
            "hashseq" => BlobKind.HashSeq,
            _ => throw new FormatException("an attachment's blob is raw or hashseq"),
        };
        long? partSize = a.GetInt("part_size");
        if (blob == BlobKind.Raw)
        {
            if (size > Limits.RawBlobMaxBytes || hash != fileHash || partSize is not null)
            {
                throw new FormatException("a raw attachment is at most 256 MiB, has hash = file_hash and no part_size (SPEC §6.8)");
            }
        }
        else if (size <= Limits.RawBlobMaxBytes || partSize != Limits.PartSizeBytes)
        {
            throw new FormatException("a hashseq attachment is larger than 256 MiB with part_size 33554432 (SPEC §6.8)");
        }

        string mime = Required(a, "mime");
        string path = Required(a, "path");
        string? thumb = a.TryGet("thumb", out _) ? Required(a, "thumb") : null;
        return new Attachment(path, thumb, mime, size, fileHash, blob, hash, partSize);
    }

    private static RecordTarget Target(JsonObject f)
    {
        if (!f.TryGet("target", out JsonValue? value) || value is not JsonObject t)
        {
            throw new FormatException("target must be a mapping with author and id");
        }

        return new RecordTarget(Identity(t, "author"), Ulid.TryParse(Required(t, "id"), out Ulid id) ? id : throw new FormatException("target id isn't a ULID"));
    }

    private static IdentityKey Identity(JsonObject f, string name)
    {
        return IdentityKey.TryParse(Required(f, name), out IdentityKey key) ? key : throw new FormatException($"{name} isn't an identity key");
    }

    private static string Required(JsonObject f, string name)
    {
        return f.GetString(name) ?? throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"'{name}' is missing or not a string"));
    }
}
