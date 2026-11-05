// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Styling;

namespace BitBook.App.Theme;

/// <summary>The theme variants beyond light and dark: the high-contrast schemes (DESIGN.md §3.1), used when the OS asks for high contrast.</summary>
public static class BitBookThemes
{
    /// <summary>High contrast on a light background (WCAG AAA, docs/design/color-tokens.md).</summary>
    public static ThemeVariant HighContrastLight { get; } = new("HighContrastLight", ThemeVariant.Light);

    /// <summary>High contrast on a dark background.</summary>
    public static ThemeVariant HighContrastDark { get; } = new("HighContrastDark", ThemeVariant.Dark);
}
