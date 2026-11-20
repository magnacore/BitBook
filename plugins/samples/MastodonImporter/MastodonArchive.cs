// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MastodonImporter;

/// <summary>A post found in the archive.</summary>
/// <param name="Id">Its id on Mastodon (its URL), so it's imported once.</param>
/// <param name="Published">When it was posted.</param>
/// <param name="Text">Its text, from the HTML.</param>
/// <param name="Media">Its attachments: files in the archive.</param>
internal sealed record ArchivedPost(string Id, DateTimeOffset Published, string Text, IReadOnlyList<string> Media);

/// <summary>
/// Reads an unpacked Mastodon archive (<c>outbox.json</c>, ActivityStreams, and <c>media_attachments/</c>). It's
/// untrusted input: malformed items are skipped, and a media path must stay inside the archive.
/// </summary>
internal static partial class MastodonArchive
{
    private const string Public = "https://www.w3.org/ns/activitystreams#Public";

    /// <summary>The public and followers-only posts (never direct messages or boosts), oldest first.</summary>
    public static IReadOnlyList<ArchivedPost> Read(string archive)
    {
        string outbox = Path.Combine(archive, "outbox.json");
        if (!File.Exists(outbox))
        {
            return [];
        }

        using FileStream stream = File.OpenRead(outbox);
        using JsonDocument document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 64 });
        List<ArchivedPost> posts = [];
        if (!document.RootElement.TryGetProperty("orderedItems", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return posts;
        }

        string root = Path.GetFullPath(archive);
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (Post(item, root) is { } post)
            {
                posts.Add(post);
            }
        }

        return [.. posts.OrderBy(p => p.Published)];
    }

    /// <summary>Plain text from a status's HTML: paragraphs and line breaks kept, tags dropped, entities decoded.</summary>
    public static string Text(string html)
    {
        string text = LineBreak().Replace(html, "\n");
        text = ParagraphBreak().Replace(text, "\n\n");
        text = Tag().Replace(text, string.Empty);
        return WebUtility.HtmlDecode(text).Trim();
    }

    private static ArchivedPost? Post(JsonElement item, string root)
    {
        if (item.ValueKind != JsonValueKind.Object || Str(item, "type") != "Create"
            || !item.TryGetProperty("object", out JsonElement status) || status.ValueKind != JsonValueKind.Object
            || Str(status, "id") is not { Length: > 0 and <= 2048 } id || id.Any(char.IsControl)
            || !DateTimeOffset.TryParse(Str(status, "published") ?? Str(item, "published"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset published))
        {
            return null;
        }

        // Public or followers-only: anything addressed only to people is a direct message, which stays private.
        IEnumerable<string> audience = Strings(status, "to").Concat(Strings(status, "cc"));
        if (!audience.Any(a => a == Public || a.EndsWith("/followers", StringComparison.Ordinal)))
        {
            return null;
        }

        List<string> media = [];
        if (status.TryGetProperty("attachment", out JsonElement attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement attachment in attachments.EnumerateArray())
            {
                if (attachment.ValueKind == JsonValueKind.Object && Str(attachment, "url") is { Length: > 0 } url && Inside(root, url) is { } file)
                {
                    media.Add(file);
                }
            }
        }

        return new ArchivedPost(id, published, Text(Str(status, "content") ?? string.Empty), media);
    }

    /// <summary>The archive file a media URL names, if it's inside the archive and exists.</summary>
    private static string? Inside(string root, string url)
    {
        if (url.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        string path = Path.GetFullPath(Path.Combine(root, url.TrimStart('/')));
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path) ? path : null;
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)],
            _ => [],
        };
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</p>\s*<p[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParagraphBreak();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}

/// <summary>The Mastodon ids already imported, one per line in the plugin's data directory.</summary>
/// <param name="path">The file.</param>
internal sealed class ImportedLog(string path)
{
    private readonly HashSet<string> _seen = File.Exists(path) ? [.. File.ReadAllLines(path, Encoding.UTF8)] : [];

    /// <summary>Whether it was imported.</summary>
    public bool Contains(string id) => _seen.Contains(id);

    /// <summary>Marks it imported (written at once, so a crash never imports it twice).</summary>
    public void Add(string id)
    {
        if (_seen.Add(id))
        {
            File.AppendAllText(path, id + "\n", Encoding.UTF8);
        }
    }
}
