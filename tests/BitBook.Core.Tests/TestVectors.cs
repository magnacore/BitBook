// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;

namespace BitBook.Core.Tests;

/// <summary>
/// Loads the golden test vectors from <c>docs/test-vectors/v1</c> (SPEC §17.3). The files are read in place, never
/// copied, so the tests always run against the committed bytes.
/// </summary>
internal static class TestVectors
{
    private const string SolutionFileName = "BitBook.slnx";

    private static readonly Lazy<string> Root = new(FindRoot);

    /// <summary>The full path of a file under <c>docs/test-vectors/v1</c>.</summary>
    public static string PathOf(string relativePath)
    {
        return Path.Combine(Root.Value, "docs", "test-vectors", "v1", relativePath);
    }

    /// <summary>The full path of a file relative to the repository root (for example <c>SPEC.md</c>).</summary>
    public static string RepoPath(string relativePath)
    {
        return Path.Combine(Root.Value, relativePath);
    }

    /// <summary>The exact bytes of a vector file.</summary>
    public static byte[] Bytes(string relativePath)
    {
        return File.ReadAllBytes(PathOf(relativePath));
    }

    /// <summary>Parses one of the JSON index files (<c>keys.json</c>, <c>derive.json</c> and so on).</summary>
    public static JsonElement Json(string relativePath)
    {
        using JsonDocument document = JsonDocument.Parse(Bytes(relativePath));
        return document.RootElement.Clone();
    }

    /// <summary>A required string property.</summary>
    public static string Str(this JsonElement element, string name)
    {
        return element.GetProperty(name).GetString() ?? throw new InvalidOperationException($"{name} is null");
    }

    /// <summary>A required hex string property, decoded.</summary>
    public static byte[] Hex(this JsonElement element, string name)
    {
        return Convert.FromHexString(element.Str(name));
    }

    private static string FindRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, SolutionFileName)))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException($"Could not find {SolutionFileName} above {AppContext.BaseDirectory}.");
    }
}
