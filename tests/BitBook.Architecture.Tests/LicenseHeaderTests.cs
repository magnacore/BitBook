// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Architecture.Tests;

/// <summary>Every source file starts with the SPDX license header (AGENTS.md → License).</summary>
public sealed class LicenseHeaderTests
{
    private const string SpdxMarker = "SPDX-License-Identifier: GPL-3.0-or-later";

    private static readonly string[] SourceRoots = ["src", "tests", "native", "plugins", "deploy", "packaging"];

    private static readonly HashSet<string> CheckedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".axaml", ".csproj", ".props", ".targets", ".proto", ".rs", ".toml", ".sh", ".ps1", ".cmd",
    };

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.Ordinal)
    {
        // Build output, and test scratch (generated user files, not source).
        "bin", "obj", "target", ".git", ".run",

        // Changed copies of other people's libraries, under their own licenses (native/bitbook-net/vendor/README.md).
        "vendor",
    };

    [Fact]
    public void AllSourceFilesStartWithSpdxHeader()
    {
        List<string> missing = [];
        foreach (FileInfo file in EnumerateSourceFiles())
        {
            if (!HasSpdxHeader(file))
            {
                missing.Add(Path.GetRelativePath(RepositoryRoot.Directory.FullName, file.FullName));
            }
        }

        Assert.True(missing.Count == 0, "Files without an SPDX header:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void RootBuildFilesStartWithSpdxHeader()
    {
        string[] rootFiles = ["Directory.Build.props", "Directory.Packages.props", ".editorconfig", "nuget.config", "build.sh"];
        foreach (string relativePath in rootFiles)
        {
            FileInfo file = new(RepositoryRoot.PathOf(relativePath));
            Assert.True(HasSpdxHeader(file), $"{relativePath} has no SPDX header.");
        }
    }

    private static IEnumerable<FileInfo> EnumerateSourceFiles()
    {
        foreach (string root in SourceRoots)
        {
            DirectoryInfo directory = new(RepositoryRoot.PathOf(root));
            if (!directory.Exists)
            {
                continue;
            }

            foreach (FileInfo file in EnumerateFiles(directory))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<FileInfo> EnumerateFiles(DirectoryInfo directory)
    {
        foreach (FileInfo file in directory.EnumerateFiles())
        {
            if (CheckedExtensions.Contains(file.Extension))
            {
                yield return file;
            }
        }

        foreach (DirectoryInfo child in directory.EnumerateDirectories())
        {
            if (IgnoredDirectories.Contains(child.Name))
            {
                continue;
            }

            foreach (FileInfo file in EnumerateFiles(child))
            {
                yield return file;
            }
        }
    }

    /// <summary>
    /// The header must be on the first line, or on the second line after an XML declaration or a shebang.
    /// </summary>
    private static bool HasSpdxHeader(FileInfo file)
    {
        using StreamReader reader = file.OpenText();
        string? first = reader.ReadLine();
        if (first is null)
        {
            return false;
        }

        if (first.StartsWith("<?xml", StringComparison.Ordinal) || first.StartsWith("#!", StringComparison.Ordinal))
        {
            first = reader.ReadLine() ?? string.Empty;
        }

        return first.Contains(SpdxMarker, StringComparison.Ordinal);
    }
}
