// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Formats;

namespace BitBook.Daemon.Watching;

/// <summary>
/// Reads what a person meant when they edited a signed record by hand (SPEC §2.5 rule 5). The signature no longer
/// fits, so nothing here is trusted beyond the text itself: the result only ever becomes a new record the daemon signs.
/// </summary>
public static class HandEdits
{
    /// <summary>
    /// The new body: what follows the front matter (<c>---</c> … <c>---</c>), or the whole text if the file no longer
    /// starts with front matter. <see langword="null"/> when the front matter was opened but never closed, so where the
    /// body starts is unclear. Line endings become LF (SPEC invariant 11).
    /// </summary>
    public static string? Body(ReadOnlySpan<byte> file)
    {
        string text = Encoding.UTF8.GetString(file).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return text;
        }

        int close = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (close >= 0)
        {
            return text[(close + 5)..];
        }

        return text.EndsWith("\n---", StringComparison.Ordinal) ? string.Empty : null;
    }

    /// <summary>The <c>name:</c> of a hand-edited profile's front matter, if there is a readable one.</summary>
    public static string? Name(ReadOnlySpan<byte> file)
    {
        string text = Encoding.UTF8.GetString(file).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return null;
        }

        foreach (string line in text[4..].Split('\n'))
        {
            if (line == "---")
            {
                break;
            }

            if (!line.StartsWith("name: ", StringComparison.Ordinal))
            {
                continue;
            }

            string value = line["name: ".Length..].Trim();
            if (value.StartsWith('"'))
            {
                return StrictJson.TryParse(Encoding.UTF8.GetBytes(value), out JsonValue? parsed, out _) && parsed is JsonString s ? s.Value.Trim() : null;
            }

            return value;
        }

        return null;
    }
}
