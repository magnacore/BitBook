// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Platform;
using Avalonia.Styling;

namespace BitBook.App.Theme;

/// <summary>
/// Picks the colour scheme (DESIGN.md §3.1, TODO 4.3f): the user's <c>ui.theme</c> setting (system, light or dark, shared
/// across their devices, SPEC 1.1) and the operating system's mode, with the high-contrast schemes whenever the OS asks
/// for high contrast.
/// </summary>
public static class ThemeChoice
{
    /// <summary>The scheme for <paramref name="setting"/> ("system", "light", "dark"; anything else counts as "system").</summary>
    public static ThemeVariant Variant(string? setting, PlatformThemeVariant os, ColorContrastPreference contrast)
    {
        bool dark = setting switch
        {
            "dark" => true,
            "light" => false,
            _ => os == PlatformThemeVariant.Dark,
        };
        return contrast == ColorContrastPreference.High
            ? dark ? BitBookThemes.HighContrastDark : BitBookThemes.HighContrastLight
            : dark ? ThemeVariant.Dark : ThemeVariant.Light;
    }
}
