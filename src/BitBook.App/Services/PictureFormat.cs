// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;

namespace BitBook.App.Services;

/// <summary>
/// Tells pictures from other files by their first bytes, before a decoder sees them: Avalonia's decoder fails badly on
/// anything else (a video, a document), and an attachment's name or MIME type is only what its sender claimed. So is a
/// small file's harmlessness: a few kilobytes may decode to gigabytes, so the size in pixels is read first, too
/// (THREAT_MODEL A7).
/// </summary>
public static class PictureFormat
{
    /// <summary>How many leading bytes <see cref="IsPicture"/> needs.</summary>
    public const int HeaderLength = 12;

    /// <summary>The most pixels decoded: a quarter of a gigabyte in memory.</summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>
    /// The same for an ordinary JPEG, which is decoded straight to an eighth of its size when it's this large: today's largest
    /// phone cameras take 200 megapixels.
    /// </summary>
    public const long MaxJpegPixels = 256L * 1024 * 1024;

    /// <summary>How far into a JPEG its size is looked for. What cameras write before it (EXIF, colour profiles) takes less.</summary>
    private const int JpegHeaders = 4 * 1024 * 1024;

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

    /// <summary>Whether the file at <paramref name="path"/> is a picture that can be shown (false if it can't be read).</summary>
    public static bool IsPictureFile(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return CanDecode(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="picture"/> (read from where it stands) is a picture, and one that fits in memory.</summary>
    public static bool CanDecode(Stream picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        Span<byte> header = stackalloc byte[32];
        int read = picture.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        header = header[..read];
        if (!IsPicture(header))
        {
            return false;
        }

        if (header.StartsWith(Jpeg))
        {
            return JpegFits(header, picture);
        }

        (long width, long height) = Size(header);
        return width > 0 && height > 0 && width <= MaxPixels && height <= MaxPixels / width;
    }

    /// <summary>The size in a PNG, GIF, BMP or WebP header; zero if it isn't all there.</summary>
    private static (long Width, long Height) Size(ReadOnlySpan<byte> h)
    {
        if (h.Length < 32)
        {
            return default;
        }

        if (h.StartsWith(Png))
        {
            return h[12..16].SequenceEqual("IHDR"u8) ? (BinaryPrimitives.ReadUInt32BigEndian(h[16..]), BinaryPrimitives.ReadUInt32BigEndian(h[20..])) : default;
        }

        if (h.StartsWith("GIF"u8))
        {
            return (BinaryPrimitives.ReadUInt16LittleEndian(h[6..]), BinaryPrimitives.ReadUInt16LittleEndian(h[8..]));
        }

        if (h.StartsWith("BM"u8))
        {
            // The oldest header has 16-bit sizes; in the others, a negative height means top to bottom.
            return BinaryPrimitives.ReadUInt32LittleEndian(h[14..]) == 12
                ? (BinaryPrimitives.ReadUInt16LittleEndian(h[18..]), BinaryPrimitives.ReadUInt16LittleEndian(h[20..]))
                : (Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h[18..])), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(h[22..])));
        }

        ReadOnlySpan<byte> kind = h[12..16];
        if (kind.SequenceEqual("VP8X"u8))
        {
            return (1 + (h[24] | (h[25] << 8) | (h[26] << 16)), 1 + (h[27] | (h[28] << 8) | (h[29] << 16)));
        }

        if (kind.SequenceEqual("VP8L"u8))
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(h[21..]);
            return (1 + (bits & 0x3FFF), 1 + ((bits >> 14) & 0x3FFF));
        }

        return kind.SequenceEqual("VP8 "u8) ? (BinaryPrimitives.ReadUInt16LittleEndian(h[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(h[28..]) & 0x3FFF) : default;
    }

    /// <summary>Walks a JPEG's segments to its frame header, which has the size and says how it's compressed.</summary>
    private static bool JpegFits(ReadOnlySpan<byte> start, Stream rest)
    {
        using MemoryStream head = new();
        head.Write(start);
        byte[] buffer = new byte[64 * 1024];
        int at = 2;
        while (true)
        {
            while (head.Length < at + 9)
            {
                int read = head.Length >= JpegHeaders ? 0 : rest.Read(buffer);
                if (read == 0)
                {
                    return false;
                }

                head.Write(buffer, 0, read);
            }

            ReadOnlySpan<byte> segment = head.GetBuffer().AsSpan(at, 9);
            if (segment[0] != 0xFF)
            {
                return false;
            }

            byte marker = segment[1];
            if (marker == 0xFF)
            {
                at++; // padding
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2; // these stand alone
                continue;
            }

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                long height = BinaryPrimitives.ReadUInt16BigEndian(segment[5..]);
                long width = BinaryPrimitives.ReadUInt16BigEndian(segment[7..]);

                // Anything but the two sequential kinds is held in memory whole while it's decoded.
                return width > 0 && height > 0 && width * height <= (marker is 0xC0 or 0xC1 ? MaxJpegPixels : MaxPixels);
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
            if (length < 2 || marker is 0xD9 or 0xDA)
            {
                return false;
            }

            at += 2 + length;
        }
    }
}
