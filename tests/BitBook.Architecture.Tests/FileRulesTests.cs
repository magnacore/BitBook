// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.RegularExpressions;

namespace BitBook.Architecture.Tests;

/// <summary>
/// The daemon and the plugin host move and delete files only through <c>PatientFile</c> (src/AGENTS.md): Windows refuses
/// while anyone has the file open, even for the moment a reader or a virus scanner needs.
/// </summary>
public sealed partial class FileRulesTests
{
    [Fact]
    public void FilesAreMovedAndDeletedPatiently()
    {
        List<string> direct = [];
        foreach (string project in new[] { "BitBook.Daemon", "BitBook.Plugins.Host" })
        {
            string root = RepositoryRoot.PathOf($"src/{project}");
            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(RepositoryRoot.Directory.FullName, file);
                if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
                {
                    continue;
                }

                string[] lines = File.ReadAllLines(file);
                direct.AddRange(Enumerable.Range(0, lines.Length).Where(i => DirectCall().IsMatch(lines[i])).Select(i => $"{relative}:{i + 1}"));
            }
        }

        Assert.Empty(direct);
    }

    [GeneratedRegex(@"\bFile\.(Move|Delete|Replace)\(|\bDirectory\.Move\(")]
    private static partial Regex DirectCall();
}
