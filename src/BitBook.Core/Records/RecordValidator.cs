// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Core.Encodings;

namespace BitBook.Core.Records;

/// <summary>Where a record sits: its feed and its path in that feed.</summary>
/// <param name="FeedOwner">The feed's owner.</param>
/// <param name="FeedName">The feed name (<c>main</c>, <c>aud-…</c>, <c>chat-&lt;identity&gt;</c>, <c>self</c>).</param>
/// <param name="Path">The record's path in the feed.</param>
public sealed record RecordContext(IdentityKey FeedOwner, string FeedName, string Path)
{
    /// <summary>The recipient if this is a chat outbox, <c>chat-&lt;recipient&gt;</c> (SPEC §5.1).</summary>
    public IdentityKey? OutboxRecipient =>
        FeedName.StartsWith("chat-", StringComparison.Ordinal) && IdentityKey.TryParse(FeedName["chat-".Length..], out IdentityKey r) ? r : null;
}

/// <summary>The contextual rules of SPEC §6.7 and the kind↔path rules of §4.1. Signatures are checked elsewhere.</summary>
public static class RecordValidator
{
    /// <summary>Returns <see langword="null"/> if the record may sit at this place, or why it must be quarantined.</summary>
    public static string? Validate(Record record, RecordContext context)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(context);
        return CheckPath(record, context.Path) ?? CheckFeed(record, context) ?? CheckAttachments(record);
    }

    /// <summary>The path a record of this kind and ULID must have (SPEC §4.1), or <see langword="null"/> if unknown.</summary>
    public static string? ExpectedPath(RecordKind kind, Ulid id)
    {
        string? folder = kind switch
        {
            RecordKind.Post => "posts",
            RecordKind.Comment => "comments",
            RecordKind.Reaction => "reactions",
            RecordKind.Edit => "edits",
            RecordKind.Delete => "deletes",
            RecordKind.Chat => "messages",
            RecordKind.Profile => null,
            _ => null,
        };
        return kind == RecordKind.Profile ? "profile.md" : folder is null ? null : $"{folder}/{YearMonth(id)}/{id}.md";
    }

    /// <summary><c>YYYY/MM</c>: the UTC year and month of a ULID's time (SPEC §4.1).</summary>
    public static string YearMonth(Ulid id)
    {
        return id.Time.UtcDateTime.ToString("yyyy'/'MM", CultureInfo.InvariantCulture);
    }

    private static string? CheckPath(Record record, string path)
    {
        if (record is UnknownRecord unknown)
        {
            return path.StartsWith($"x/{unknown.Name}/", StringComparison.Ordinal) ? null : "records of unknown kinds live only under x/<kind>/ (SPEC §4.1)";
        }

        string? expected = ExpectedPath(record.Kind, record.Id);
        return string.Equals(expected, path, StringComparison.Ordinal) ? null : $"a {record.KindName} with this id belongs at '{expected}', not '{path}' (SPEC §4.1, §6.7)";
    }

    private static string? CheckFeed(Record record, RecordContext context)
    {
        IdentityKey? recipient = context.OutboxRecipient;
        switch (record)
        {
            case PostRecord post:
                if (recipient is not null || context.FeedName == "self")
                {
                    return "posts live in main or aud-* feeds";
                }

                if (!string.Equals(post.Audience, context.FeedName, StringComparison.Ordinal))
                {
                    return $"the post's audience '{post.Audience}' isn't this feed '{context.FeedName}' (SPEC §6.7)";
                }

                return OwnAuthor(record, context);
            case ChatRecord chat:
                return recipient == chat.To ? OwnAuthor(record, context) : "a chat lives in its author's outbox chat-<to> (SPEC §6.7)";
            case ProfileRecord:
                return context.FeedName == "main" ? OwnAuthor(record, context) : "the profile lives in main (SPEC §6.5)";
            case CommentRecord or ReactionRecord:
                RecordTarget target = record is CommentRecord c ? c.Target : ((ReactionRecord)record).Target;
                if (recipient is not null)
                {
                    // In the commenter's outbox to the post author (SPEC §6.4 step 1).
                    return target.Author == recipient ? OwnAuthor(record, context) : "a comment in an outbox must target the outbox's recipient";
                }

                // Copied into the post author's feed (step 2).
                return target.Author == context.FeedOwner ? null : "a copied comment's target must be the feed owner's post (SPEC §6.7)";
            case EditRecord or DeleteRecord:
                RecordTarget own = record is EditRecord e ? e.Target : ((DeleteRecord)record).Target;
                if (own.Author != record.Author)
                {
                    return "edits and deletes target the author's own records (SPEC §6.6)";
                }

                // The commenter's edits and deletes of their comment are copied like the comment (SPEC §6.4).
                return record.Author == context.FeedOwner || recipient is null ? null : OwnAuthor(record, context);
            default:
                return OwnAuthor(record, context);
        }
    }

    private static string? OwnAuthor(Record record, RecordContext context)
    {
        return record.Author == context.FeedOwner ? null : "the author isn't the feed owner (SPEC §6.7)";
    }

    private static string? CheckAttachments(Record record)
    {
        IReadOnlyList<Attachment>? attachments = record switch
        {
            PostRecord p => p.Attachments,
            ChatRecord c => c.Attachments,
            EditRecord e => e.Attachments,
            _ => null,
        };
        if (attachments is null)
        {
            return null;
        }

        HashSet<Ulid> folders = [record.Id];
        if (record is EditRecord edit)
        {
            folders.Add(edit.Target.Id);
        }

        foreach (Attachment a in attachments)
        {
            if (!IsMediaPath(a.Path, folders) || (a.Thumb is not null && !IsMediaPath(a.Thumb, folders)))
            {
                return $"attachment path '{a.Path}' must be media/YYYY/MM/<record ULID>/<file name> (SPEC §4.1)";
            }
        }

        return null;
    }

    private static bool IsMediaPath(string path, HashSet<Ulid> folders)
    {
        string[] parts = path.Split('/');
        return parts.Length == 5 && parts[0] == "media" && Ulid.TryParse(parts[3], out Ulid id) && folders.Contains(id)
            && $"{parts[1]}/{parts[2]}" == YearMonth(id) && FileNames.IsSafe(parts[4]);
    }
}

/// <summary>File-name rules of SPEC §4.1.</summary>
public static class FileNames
{
    private static readonly HashSet<string> WindowsReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Whether a path segment is allowed: <c>[A-Za-z0-9._-]</c>, not empty, not <c>.</c> or <c>..</c>, not a Windows
    /// reserved name (with or without an extension), and not ending in <c>.</c>.
    /// </summary>
    public static bool IsSafe(string segment)
    {
        if (string.IsNullOrEmpty(segment) || segment is "." or ".." || segment.EndsWith('.'))
        {
            return false;
        }

        if (!segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            return false;
        }

        string stem = segment.Split('.')[0];
        return !WindowsReserved.Contains(stem);
    }
}
