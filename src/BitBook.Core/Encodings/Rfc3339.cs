// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;

namespace BitBook.Core.Encodings;

/// <summary>
/// The one timestamp form BitBook allows (SPEC §2.2): RFC 3339, UTC, second precision, uppercase <c>Z</c>, for
/// example <c>2026-09-24T14:32:00Z</c>.
/// </summary>
public static class Rfc3339
{
    private const string Pattern = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";

    /// <summary>Formats a time in UTC, truncated to the second.</summary>
    public static string Format(DateTimeOffset time)
    {
        return time.ToUniversalTime().ToString(Pattern, CultureInfo.InvariantCulture);
    }

    /// <summary>Parses strictly.</summary>
    /// <exception cref="FormatException">The text isn't in the allowed form.</exception>
    public static DateTimeOffset Parse(string text)
    {
        return TryParse(text, out DateTimeOffset time) ? time : throw new FormatException("Not an RFC 3339 UTC timestamp with second precision.");
    }

    /// <summary>Parses strictly: exactly <c>YYYY-MM-DDTHH:MM:SSZ</c>.</summary>
    public static bool TryParse(string? text, out DateTimeOffset time)
    {
        time = default;
        return text is { Length: 20 } && text[19] == 'Z' && text[10] == 'T'
            && DateTimeOffset.TryParseExact(text, Pattern, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }
}
