// SPDX-License-Identifier: GPL-3.0-or-later
using System.Xml.Linq;

namespace BitBook.Architecture.Tests;

/// <summary>Project boundaries from the architecture (analysis §9, AGENTS.md → Architecture and UI).</summary>
public sealed class ProjectReferenceTests
{
    private static readonly string[] PlatformNeutralLibraries =
    [
        "BitBook.Core", "BitBook.Sync", "BitBook.Net", "BitBook.Index", "BitBook.Contracts",
        "BitBook.Plugins.Abstractions", "BitBook.Plugins.Sdk", "BitBook.Plugins.Host", "BitBook.Plugins.Testing",
    ];

    [Fact]
    public void CoreHasNoProjectReferences()
    {
        Assert.Empty(ProjectReferencesOf("BitBook.Core"));
    }

    [Fact]
    public void PluginAbstractionsHaveNoProjectReferences()
    {
        Assert.Empty(ProjectReferencesOf("BitBook.Plugins.Abstractions"));
    }

    [Fact]
    public void SharedUiDoesNotReferenceAnyPlatformHead()
    {
        IReadOnlyList<string> references = ProjectReferencesOf("BitBook.App");
        Assert.DoesNotContain(references, reference => reference.StartsWith("BitBook.Desktop", StringComparison.Ordinal));
        Assert.DoesNotContain(references, reference => reference.StartsWith("BitBook.Android", StringComparison.Ordinal));
        Assert.DoesNotContain("Avalonia.Desktop", PackageReferencesOf("BitBook.App"));

        // Media playback goes only through IMediaEngine: the shared UI never names an engine (ADR-0012).
        Assert.DoesNotContain(references, reference => reference.StartsWith("BitBook.Media", StringComparison.Ordinal));
    }

    [Fact]
    public void AMediaEngineSeesOnlyTheSharedUi()
    {
        Assert.Equal(["BitBook.App"], ProjectReferencesOf("BitBook.Media.Mpv"));
        Assert.Equal(["Avalonia"], PackageReferencesOf("BitBook.Media.Mpv"));
    }

    [Fact]
    public void LibrariesDoNotReferenceUiOrExecutables()
    {
        string[] forbidden = ["BitBook.App", "BitBook.Desktop", "BitBook.Daemon", "BitBook.Cli"];
        foreach (string library in PlatformNeutralLibraries)
        {
            IReadOnlyList<string> references = ProjectReferencesOf(library);
            foreach (string reference in forbidden)
            {
                Assert.False(references.Contains(reference), $"{library} must not reference {reference}.");
            }

            Assert.DoesNotContain(PackageReferencesOf(library), package => package.StartsWith("Avalonia", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void NoSourceProjectReferencesATestProject()
    {
        foreach (FileInfo project in SourceProjects())
        {
            IReadOnlyList<string> references = ProjectReferencesOf(Path.GetFileNameWithoutExtension(project.Name));
            Assert.DoesNotContain(references, reference => reference.EndsWith(".Tests", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void EveryProjectIsInTheSolution()
    {
        XDocument solution = XDocument.Load(RepositoryRoot.PathOf("BitBook.slnx"));
        HashSet<string> listed = solution.Descendants("Project")
            .Select(element => (string?)element.Attribute("Path") ?? string.Empty)
            .Select(path => path.Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        IEnumerable<FileInfo> allProjects = SourceProjects().Concat(TestProjects()).Concat(PluginProjects());
        foreach (FileInfo project in allProjects)
        {
            string relative = Path.GetRelativePath(RepositoryRoot.Directory.FullName, project.FullName).Replace('\\', '/');
            Assert.True(listed.Contains(relative), $"{relative} is missing from BitBook.slnx.");
        }
    }

    [Fact]
    public void PluginsSeeOnlyTheSdk()
    {
        // A plugin is built like any plugin author's: against the SDK, never the daemon, the host or the app.
        foreach (FileInfo project in PluginProjects())
        {
            List<string> references = [.. XDocument.Load(project.FullName).Descendants("ProjectReference")
                .Select(element => Path.GetFileNameWithoutExtension(((string?)element.Attribute("Include") ?? string.Empty).Replace('\\', '/')))];
            Assert.True(references.SequenceEqual(["BitBook.Plugins.Sdk"]), $"{project.Name} references {string.Join(", ", references)}; plugins reference BitBook.Plugins.Sdk only.");
            Assert.Empty(XDocument.Load(project.FullName).Descendants("PackageReference"));
        }

        Assert.NotEmpty(PluginProjects());
    }

    private static IEnumerable<FileInfo> PluginProjects()
    {
        return new DirectoryInfo(RepositoryRoot.PathOf("plugins")).EnumerateFiles("*.csproj", SearchOption.AllDirectories);
    }

    private static IEnumerable<FileInfo> SourceProjects()
    {
        return new DirectoryInfo(RepositoryRoot.PathOf("src")).EnumerateFiles("*.csproj", SearchOption.AllDirectories);
    }

    private static IEnumerable<FileInfo> TestProjects()
    {
        return new DirectoryInfo(RepositoryRoot.PathOf("tests")).EnumerateFiles("*.csproj", SearchOption.AllDirectories);
    }

    private static XDocument LoadProject(string projectName)
    {
        return XDocument.Load(RepositoryRoot.PathOf(Path.Combine("src", projectName, projectName + ".csproj")));
    }

    private static List<string> ProjectReferencesOf(string projectName)
    {
        return LoadProject(projectName).Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include") ?? string.Empty)
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .ToList();
    }

    private static List<string> PackageReferencesOf(string projectName)
    {
        return LoadProject(projectName).Descendants("PackageReference")
            .Select(element => (string?)element.Attribute("Include") ?? string.Empty)
            .ToList();
    }
}
