// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.App.Services;

/// <summary>
/// Tells pictures from other files by their first bytes, before a decoder sees them: Avalonia's decoder fails badly on
/// anything else (a video, a document), and an attachment's name or MIME type is only what its sender claimed.
/// </summary>
public static class PictureFormat
{
    /// <summary>How many leading bytes <see cref="IsPicture"/> needs.</summary>
    public const int HeaderLength = 12;

    private static ReadOnlySpan<byte> Png => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> Jpeg => [0xFF, 0xD8, 0xFF];

    /// <summary>Whether <paramref name="header"/> starts a PNG, JPEG, GIF, BMP or WebP file.</summary>
    public static bool IsPicture(ReadOnlySpan<byte> header)
    {
        return header.StartsWith(Png)
            || header.StartsWith(Jpeg)
            || header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)
            || header.StartsWith("BM"u8)
            || (header.Length >= HeaderLength && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8));
    }

    /// <summary>Whether the file at <paramref name="path"/> is a picture (false if it can't be read).</summary>
    public static bool IsPictureFile(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[HeaderLength];
            int read = stream.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false);
            return IsPicture(header[..read]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
