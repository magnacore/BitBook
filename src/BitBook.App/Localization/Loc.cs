// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;

namespace BitBook.App.Localization;

/// <summary>Fills a <see cref="Strings"/> format ("Request sent to {0}") in the reader's culture (TODO 4.11).</summary>
public static class Loc
{
    /// <summary><paramref name="format"/> with <paramref name="args"/>, formatted for <see cref="CultureInfo.CurrentCulture"/>.</summary>
    public static string Format(string format, params object?[] args)
    {
        return string.Format(CultureInfo.CurrentCulture, format, args);
    }
}
