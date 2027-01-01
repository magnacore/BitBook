// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.App.Services;

/// <summary>
/// Which received files BitBook opens with the system (THREAT_MODEL A4, TODO 5.43). "Open" on a program would run it with
/// everything the user may do, and its name is its sender's choice ("holiday.pdf.exe"). So only kinds that are looked at,
/// never run, are opened; anything else is shown in its folder, where the user sees what it is and decides.
/// </summary>
public static class OpenRules
{
    // No programs or scripts, of course, and no web pages (html, svg: scripts that read the file system), links (url,
    // desktop, lnk), archives and disk images (they hide what's inside from the system's own warnings), nor documents with
    // macros (docm, and the old doc, xls and ppt).
    private static readonly HashSet<string> Harmless = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".txt", ".md", ".csv", ".epub", ".odt", ".ods", ".odp", ".docx", ".xlsx", ".pptx",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".avif", ".heic", ".heif", ".tif", ".tiff",
        ".mp3", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wav",
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".ogv",
    };

    /// <summary>Whether the file at <paramref name="path"/> may be opened with its default app.</summary>
    public static bool MayOpen(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Harmless.Contains(Path.GetExtension(path));
    }
}
