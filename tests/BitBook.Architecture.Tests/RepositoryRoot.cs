// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Architecture.Tests;

/// <summary>Locates the repository root (the folder that contains <c>BitBook.slnx</c>).</summary>
internal static class RepositoryRoot
{
    private const string SolutionFileName = "BitBook.slnx";

    private static readonly Lazy<DirectoryInfo> Root = new(FindRoot);

    /// <summary>The repository root directory.</summary>
    public static DirectoryInfo Directory => Root.Value;

    /// <summary>Returns the full path of a path relative to the repository root.</summary>
    public static string PathOf(string relativePath)
    {
        return Path.Combine(Directory.FullName, relativePath);
    }

    private static DirectoryInfo FindRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, SolutionFileName)))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException($"Could not find {SolutionFileName} above {AppContext.BaseDirectory}.");
    }
}
