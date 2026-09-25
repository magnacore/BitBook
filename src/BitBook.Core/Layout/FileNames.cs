// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core.Layout;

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
