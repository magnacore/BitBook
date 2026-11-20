// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Text;

namespace BitBook.Plugins.Tests;

/// <summary>Manifests and packages for the tests.</summary>
internal static class Samples
{
    public const string Manifest = """
        # SPDX-License-Identifier: GPL-3.0-or-later
        id = "org.example.importer"
        name = "Facebook export importer"
        version = "1.2.0"
        api = "bitbook.plugin.v1"
        license = "GPL-3.0-or-later"
        authors = ["Anna Example"]
        description = "Imports posts and photos from a Facebook data export."
        homepage = "https://example.org/importer"
        entry = "lib/Importer.dll"
        min_bitbook = "1.0.0"
        permissions = ["posts.write:main", "media.write", "ui.contribute", "commands"]

        [[commands]]
        id = "import"
        title = "Import a Facebook export…"

        [[ui.contributions]]
        placement = "settings-page"
        id = "importer-settings"
        title = "Importer"
        """;

    /// <summary>A ZIP of <paramref name="files"/>; a name ending in "@link" becomes a symbolic link.</summary>
    public static MemoryStream Zip(params (string Path, byte[] Content)[] files)
    {
        MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, byte[] content) in files)
            {
                bool link = path.EndsWith("@link", StringComparison.Ordinal);
                ZipArchiveEntry entry = zip.CreateEntry(link ? path[..^"@link".Length] : path, CompressionLevel.Optimal);
                if (link)
                {
                    entry.ExternalAttributes = 0xA1FF << 16;
                }

                using Stream s = entry.Open();
                s.Write(content);
            }
        }

        stream.Position = 0;
        return stream;
    }

    public static (string, byte[]) File(string path, string text = "x") => (path, Encoding.UTF8.GetBytes(text));
}
