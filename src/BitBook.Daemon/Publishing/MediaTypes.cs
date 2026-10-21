// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Publishing;

/// <summary>An attachment's <c>mime</c> (SPEC §6.8), from its file extension. Unknown types are plain bytes.</summary>
public static class MediaTypes
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".heic"] = "image/heic",
        [".avif"] = "image/avif",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".webm"] = "video/webm",
        [".mkv"] = "video/x-matroska",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".ogg"] = "audio/ogg",
        [".opus"] = "audio/opus",
        [".flac"] = "audio/flac",
        [".wav"] = "audio/wav",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
    };

    /// <summary>The media type for <paramref name="fileName"/>.</summary>
    public static string FromFileName(string fileName)
    {
        return ByExtension.GetValueOrDefault(Path.GetExtension(fileName ?? string.Empty), "application/octet-stream");
    }
}
