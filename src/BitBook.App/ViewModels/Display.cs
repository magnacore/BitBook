// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using System.Globalization;

namespace BitBook.App.ViewModels;

/// <summary>How things read on screen: relative times, sizes, initials, shortened keys.</summary>
public static class Display
{
    private const string UlidAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>The time a ULID was made at (its first 48 bits), or <see langword="null"/>.</summary>
    public static DateTimeOffset? TimeOf(string ulid)
    {
        if (ulid is not { Length: 26 })
        {
            return null;
        }

        long ms = 0;
        foreach (char c in ulid.AsSpan(0, 10))
        {
            int digit = UlidAlphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
            if (digit < 0)
            {
                return null;
            }

            ms = (ms * 32) + digit;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    /// <summary>"now", "5m", "2h", "3d", or a date: when a post was made, relative to <paramref name="now"/>.</summary>
    public static string Relative(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is not DateTimeOffset t)
        {
            return string.Empty;
        }

        TimeSpan ago = now - t;
        return ago.TotalMinutes < 1 ? Strings.TimeNow
            : ago.TotalHours < 1 ? Loc.Format(Strings.TimeMinutes, (int)ago.TotalMinutes)
            : ago.TotalDays < 1 ? Loc.Format(Strings.TimeHours, (int)ago.TotalHours)
            : ago.TotalDays < 7 ? Loc.Format(Strings.TimeDays, (int)ago.TotalDays)
            : t.ToLocalTime().ToString(Strings.DateFormat, CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// When something last happened, from an RFC 3339 time: "just now", "5m ago", "3d ago", a date, or "never" if
    /// <paramref name="rfc3339"/> is empty (or unreadable).
    /// </summary>
    public static string Since(string? rfc3339, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(rfc3339) || !DateTimeOffset.TryParse(rfc3339, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset time))
        {
            return Strings.Never;
        }

        string relative = Relative(time, now);
        return relative == Strings.TimeNow ? Strings.JustNow : (now - time).TotalDays < 7 ? Loc.Format(Strings.TimeAgo, relative) : relative;
    }

    /// <summary>A size in plain units: "512 KB", "1.3 GB".</summary>
    public static string Size(ulong bytes)
    {
        return bytes switch
        {
            < 1024 * 1024 => Loc.Format(Strings.SizeKB, bytes / 1024.0),
            < 1024L * 1024 * 1024 => Loc.Format(Strings.SizeMB, bytes / 1024.0 / 1024),
            _ => Loc.Format(Strings.SizeGB, bytes / 1024.0 / 1024 / 1024),
        };
    }

    /// <summary>Up to two initials for an avatar.</summary>
    public static string Initials(string name)
    {
        string[] words = (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length switch
        {
            0 => "?",
            1 => words[0][..1].ToUpperInvariant(),
            _ => (words[0][..1] + words[^1][..1]).ToUpperInvariant(),
        };
    }

    /// <summary>"via org.example.importer": the plugin of a record's <c>generator</c> (<c>&lt;id&gt;/&lt;version&gt;</c>).</summary>
    public static string Via(string generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        return Loc.Format(Strings.ViaPlugin, generator.Split('/')[0]);
    }

    /// <summary>A long key shortened for display: <c>bb1abcde…wxyz</c>.</summary>
    public static string Abbreviate(string key)
    {
        return key is { Length: > 16 } ? $"{key[..10]}…{key[^4..]}" : key ?? string.Empty;
    }
}
