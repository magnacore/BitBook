// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text;

namespace BitBook.Plugins.Abstractions;

/// <summary>
/// A <c>.bbplugin</c> read and checked (docs/design/plugin-api.md §2): a ZIP of <c>plugin.toml</c>, <c>lib/</c>, optional
/// <c>assets/</c> and an optional <c>signature.json</c>. It's untrusted input: paths must be relative and plain (no
/// <c>..</c>, no absolute paths, no backslashes, no case-only duplicates), nothing may be a symbolic link, and the
/// content may not pass <see cref="MaxBytes"/> however the archive describes itself.
/// </summary>
/// <param name="Manifest">Its manifest.</param>
/// <param name="Files">Every file, by path.</param>
/// <param name="Signature">The author signature's bytes, or null if unsigned.</param>
public sealed record PluginPackage(PluginManifest Manifest, IReadOnlyDictionary<string, byte[]> Files, byte[]? Signature)
{
    /// <summary>The largest a package may be, unpacked.</summary>
    public const long MaxBytes = 50L * 1024 * 1024;

    /// <summary>The most files a package may hold.</summary>
    public const int MaxFiles = 4096;

    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlink = 0xA000;

    /// <summary>Reads a package; <paramref name="errors"/> says every reason it's refused.</summary>
    public static bool TryRead(Stream archive, [NotNullWhen(true)] out PluginPackage? package, out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(archive);
        package = null;
        List<string> problems = [];
        errors = problems;
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        HashSet<string> folded = new(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        try
        {
            using ZipArchive zip = new(archive, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxFiles)
            {
                problems.Add($"the package has more than {MaxFiles} entries");
                return false;
            }

            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string path = entry.FullName;
                if (path.EndsWith('/') && entry.Length == 0)
                {
                    continue;
                }

                if (PathProblem(path) is { } bad)
                {
                    problems.Add($"{path}: {bad}");
                    continue;
                }

                if (((entry.ExternalAttributes >> 16) & UnixFileTypeMask) == UnixSymlink)
                {
                    problems.Add($"{path}: symbolic links aren't allowed");
                    continue;
                }

                if (!folded.Add(path))
                {
                    problems.Add($"{path}: the package has it twice (names that differ only by case count as one)");
                    continue;
                }

                // The declared size may lie: read at most what's left of the budget, plus one byte to notice more.
                using Stream content = entry.Open();
                using MemoryStream copy = new();
                byte[] buffer = new byte[81920];
                int read;
                while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxBytes)
                    {
                        problems.Add($"the package is larger than {MaxBytes / 1024 / 1024} MiB unpacked");
                        return false;
                    }

                    copy.Write(buffer, 0, read);
                }

                files[path] = copy.ToArray();
            }
        }
        catch (InvalidDataException e)
        {
            problems.Add($"not a valid ZIP archive: {e.Message}");
            return false;
        }

        if (!files.TryGetValue("plugin.toml", out byte[]? toml))
        {
            problems.Add("plugin.toml is missing");
        }
        else if (!PluginManifest.TryParse(Encoding.UTF8.GetString(toml), out PluginManifest? manifest, out IReadOnlyList<string> manifestErrors))
        {
            problems.AddRange(manifestErrors);
        }
        else if (!files.ContainsKey(manifest.Entry))
        {
            problems.Add($"entry: {manifest.Entry} isn't in the package");
        }
        else if (problems.Count == 0)
        {
            package = new PluginPackage(manifest, files, files.GetValueOrDefault("signature.json"));
        }

        return package is not null;
    }

    /// <summary>Why a path can't be in a package, or null if it can.</summary>
    internal static string? PathProblem(string path)
    {
        if (path.Length == 0 || path.Length > 260 || path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal)
            || path.Any(char.IsControl))
        {
            return "paths are relative, use '/', and have no ':' or control characters";
        }

        string[] segments = path.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".."))
        {
            return "paths have no empty, '.' or '..' parts";
        }

        bool allowed = path is "plugin.toml" or "signature.json" || segments[0] is "lib" or "assets";
        return allowed && (segments.Length > 1 || path is "plugin.toml" or "signature.json") ? null : "a package holds only plugin.toml, signature.json, lib/ and assets/";
    }
}
