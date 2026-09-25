// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.RegularExpressions;
using BitBook.Core.Encodings;

namespace BitBook.Core.Layout;

/// <summary>
/// The rules for paths inside a feed (SPEC §4.1): their syntax, which kind may sit where, and file-name sanitizing.
/// </summary>
public static partial class FeedPaths
{
    /// <summary>Kinds whose files never change once added, and are tombstoned once removed (SPEC §4.1, §8.3).</summary>
    public static bool IsContentKind(string kind)
    {
        return kind is not ("state" or "profile");
    }

    /// <summary>
    /// The general syntax (SPEC §4.1): relative, <c>/</c>-separated, no <c>..</c>, empty segments or leading <c>/</c>,
    /// at most 255 bytes of UTF-8, only <c>[A-Za-z0-9._-]</c> file names, no Windows reserved names, no segment
    /// ending in <c>.</c> or a space, and never under <c>.manifest/</c>.
    /// </summary>
    public static string? CheckSyntax(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0 || path[0] == '/' || Encoding.UTF8.GetByteCount(path) > Limits.PathBytes)
        {
            return "a feed path is relative, non-empty and at most 255 bytes";
        }

        if (path.Contains('\\', StringComparison.Ordinal))
        {
            return "feed paths use '/' only";
        }

        string[] segments = path.Split('/');
        if (segments[0] == ".manifest")
        {
            return ".manifest/ is written by the daemon only (SPEC §4.1)";
        }

        foreach (string segment in segments)
        {
            if (!FileNames.IsSafe(segment))
            {
                return $"segment '{segment}' isn't allowed (SPEC §4.1)";
            }
        }

        return null;
    }

    /// <summary>
    /// Checks a batch op's <c>kind</c> against its path and feed (SPEC §4.1 table). Returns <see langword="null"/> if
    /// the kind may sit at this path in this feed.
    /// </summary>
    public static string? CheckKind(string kind, string path, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(feed);
        string? syntax = CheckSyntax(path);
        if (syntax is not null)
        {
            return syntax;
        }

        string[] s = path.Split('/');
        bool ok = kind switch
        {
            "post" => IsRecordPath(s, "posts") && feed.Kind is FeedKind.Main or FeedKind.Audience,
            "comment" or "reaction" or "edit" or "delete" => IsRecordPath(s, FolderOf(kind)) && feed.Kind is FeedKind.Main or FeedKind.Audience or FeedKind.ChatOutbox,
            "chat" => IsRecordPath(s, "messages") && feed.Kind == FeedKind.ChatOutbox,
            "profile" => path == "profile.md" && feed.Kind == FeedKind.Main,
            "media" or "thumb" => IsMediaPath(s) && feed.Kind is FeedKind.Main or FeedKind.Audience or FeedKind.ChatOutbox,
            "event" => IsYearMonthUlid(s, "events", ".json") && feed.Kind == FeedKind.Self,
            "cipher" => feed.Kind == FeedKind.Mirror && IsCipherPath(s),
            "state" => IsStatePath(s, path, feed),
            _ => s.Length >= 3 && s[0] == "x" && s[1] == kind && KindPattern().IsMatch(kind),
        };
        return ok ? null : $"kind '{kind}' may not sit at '{path}' in feed '{feed}' (SPEC §4.1)";
    }

    /// <summary>
    /// Whether a path in this feed is replaceable (a state document or <c>profile.md</c>, SPEC §7.1) rather than an
    /// immutable content path. Replaceable paths are removed with a <c>seq</c>; content paths are tombstoned.
    /// </summary>
    public static bool IsReplaceable(string path, FeedName feed)
    {
        return CheckKind("state", path, feed) is null || CheckKind("profile", path, feed) is null;
    }

    /// <summary>
    /// Sanitizes an original file name to <c>[A-Za-z0-9._-]</c> (SPEC §4.1): other characters become <c>_</c>, runs
    /// collapse, and the result is never empty, never reserved, and at most 100 bytes.
    /// </summary>
    public static string SanitizeFileName(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        StringBuilder s = new(original.Length);
        foreach (char c in Path.GetFileName(original.Replace('\\', '/')))
        {
            s.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }

        string name = UnderscoreRuns().Replace(s.ToString(), "_").Trim('.', '_', ' ');
        if (name.Length > 100)
        {
            string extension = Path.GetExtension(name);
            name = name[..(100 - Math.Min(extension.Length, 20))] + (extension.Length <= 20 ? extension : string.Empty);
        }

        if (name.Length == 0)
        {
            name = "file";
        }

        return FileNames.IsSafe(name) ? name : "_" + name;
    }

    /// <summary>The media path of an attachment: <c>media/YYYY/MM/&lt;record ULID&gt;/&lt;sanitized name&gt;</c>.</summary>
    public static string MediaPath(Ulid recordId, string originalFileName)
    {
        return $"media/{YearMonth(recordId)}/{recordId}/{SanitizeFileName(originalFileName)}";
    }

    /// <summary><c>YYYY/MM</c>: the UTC year and month of a ULID's time (SPEC §4.1).</summary>
    public static string YearMonth(Ulid id)
    {
        return id.Time.UtcDateTime.ToString("yyyy'/'MM", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A comparison key for the case-insensitive uniqueness rule (SPEC §4.1).</summary>
    public static string UniquenessKey(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.ToUpperInvariant();
    }

    private static string FolderOf(string kind)
    {
        return kind switch
        {
            "comment" => "comments",
            "reaction" => "reactions",
            "edit" => "edits",
            _ => "deletes",
        };
    }

    private static bool IsRecordPath(string[] s, string folder)
    {
        return IsYearMonthUlid(s, folder, ".md");
    }

    private static bool IsYearMonthUlid(string[] s, string folder, string extension)
    {
        return s.Length == 4 && s[0] == folder && s[3].EndsWith(extension, StringComparison.Ordinal)
            && Ulid.TryParse(s[3][..^extension.Length], out Ulid id) && $"{s[1]}/{s[2]}" == YearMonth(id);
    }

    private static bool IsMediaPath(string[] s)
    {
        return s.Length == 5 && s[0] == "media" && Ulid.TryParse(s[3], out Ulid id) && $"{s[1]}/{s[2]}" == YearMonth(id);
    }

    private static bool IsCipherPath(string[] s)
    {
        return s.Length == 2 && ((s[0] == "c" && LowerHex64().IsMatch(s[1])) || (s[0] == "index" && Decimal().IsMatch(s[1])));
    }

    private static bool IsStatePath(string[] s, string path, FeedName feed)
    {
        return path switch
        {
            "devices.json" => feed.Kind is FeedKind.Main or FeedKind.Mirror,
            "audience.json" => feed.Kind != FeedKind.Mirror,
            "state.json" => feed.Kind == FeedKind.Self,
            "readers.json" => feed.Kind == FeedKind.Mirror,
            _ when s.Length == 2 && s[1].EndsWith(".json", StringComparison.Ordinal) => (s[0], s[1][..^".json".Length]) switch
            {
                ("authors", string id) => feed.Kind == FeedKind.Main && IdentityKey.TryParse(id, out _),
                ("presence", string endpoint) => feed.Kind == FeedKind.Main && EndpointKey.TryParse(endpoint, out _),
                ("progress", string endpoint) => feed.Kind == FeedKind.Self && EndpointKey.TryParse(endpoint, out _),
                ("keys", string epoch) => feed.Kind is FeedKind.Main or FeedKind.Audience && Decimal().IsMatch(epoch),
                _ => false,
            },
            _ => false,
        };
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex LowerHex64();

    [GeneratedRegex("^(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Decimal();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();

    [GeneratedRegex("_{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex UnderscoreRuns();
}
