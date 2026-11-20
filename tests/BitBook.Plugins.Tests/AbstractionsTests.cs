// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Plugins.Abstractions;

namespace BitBook.Plugins.Tests;

/// <summary>The plugin contract (TODO 4.13): manifest, permission scopes, declarative UI, packages.</summary>
public sealed class AbstractionsTests
{
    [Fact]
    public void TheDesignDocumentsManifestReads()
    {
        Assert.True(PluginManifest.TryParse(Samples.Manifest, out PluginManifest? m, out IReadOnlyList<string> errors), string.Join("; ", errors));
        Assert.Equal(("org.example.importer", new Version(1, 2, 0), "lib/Importer.dll"), (m.Id, m.Version, m.Entry));
        Assert.Equal(["posts.write:main", "media.write", "ui.contribute", "commands"], m.Permissions.Select(p => p.ToString()));
        Assert.Equal(new PluginCommand("import", "Import a Facebook export…"), Assert.Single(m.Commands));
        Assert.Equal(new PluginContribution(UiPlacement.SettingsPage, "importer-settings", "Importer"), Assert.Single(m.Contributions));
    }

    [Theory]
    [InlineData("api = \"bitbook.plugin.v1\"", "api = \"bitbook.plugin.v9\"", "isn't supported")]
    [InlineData("license = \"GPL-3.0-or-later\"", "license = \"MIT\"", "must be GPL")]
    [InlineData("\"media.write\"", "\"keys.read\"", "isn't a permission")]
    [InlineData("\"posts.write:main\"", "\"posts.write\"", "isn't a permission")]
    [InlineData("\"media.write\"", "\"media.write:main\"", "isn't a permission")]
    [InlineData("id = \"org.example.importer\"", "id = \"Importer\"", "reverse-DNS")]
    [InlineData("id = \"org.example.importer\"", "id = \"org..importer\"", "reverse-DNS")]
    [InlineData("version = \"1.2.0\"", "version = \"1.2\"", "version")]
    [InlineData("entry = \"lib/Importer.dll\"", "entry = \"../Importer.dll\"", "entry")]
    [InlineData("entry = \"lib/Importer.dll\"", "entry = \"lib/sub/Importer.dll\"", "entry")]
    [InlineData("homepage = \"https://example.org/importer\"", "homepage = \"http://example.org\"", "https")]
    [InlineData("placement = \"settings-page\"", "placement = \"overlay\"", "placement")]
    [InlineData("\"commands\"]", "\"notifications\"]", "without the commands permission")]
    [InlineData("\"ui.contribute\", ", "", "without the ui.contribute permission")]
    [InlineData("id = \"import\"", "id = \"Import It\"", "command id")]
    [InlineData("name = \"Facebook export importer\"", "name = 3", "name")]
    [InlineData("authors = [\"Anna Example\"]", "authors = \"Anna\"", "authors")]
    [InlineData("[[commands]]", "[[commands]]\nid = \"import\"\ntitle = \"Again\"\n[[commands]]", "used twice")]
    [InlineData("name = ", "name = = ", "valid TOML")]
    public void BadManifestsAreRefusedWithTheReason(string from, string to, string reason)
    {
        Assert.Contains(from, Samples.Manifest, StringComparison.Ordinal);
        Assert.False(PluginManifest.TryParse(Samples.Manifest.Replace(from, to, StringComparison.Ordinal), out _, out IReadOnlyList<string> errors));
        Assert.Contains(errors, e => e.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("timeline.read", "Read your timeline")]
    [InlineData("posts.read:aud-close", "Read posts shared with close")]
    [InlineData("posts.write:main", "Post as you to Friends")]
    [InlineData("chats.read", "Read your chats")]
    [InlineData("chats.write", "Send chat messages as you")]
    [InlineData("media.read", "Open photos and videos in posts it can read")]
    [InlineData("media.write", "Attach photos and videos")]
    [InlineData("friends.read", "See your friends list")]
    [InlineData("notifications", "Show notifications")]
    [InlineData("ui.contribute", "Add screens and buttons")]
    [InlineData("commands", "Add commands")]
    public void EveryScopeReadsBackAndSaysWhatItGrants(string text, string consent)
    {
        Assert.True(PluginScope.TryParse(text, out PluginScope? scope));
        Assert.Equal(text, scope.ToString());
        Assert.Equal(consent, scope.ConsentText());
        Assert.True(scope.Covers(scope));
    }

    [Theory]
    [InlineData("")]
    [InlineData("keys.read")]
    [InlineData("folder.write")]
    [InlineData("devices.manage")]
    [InlineData("posts.write:")]
    [InlineData("posts.write:Main")]
    [InlineData("posts.write:aud-")]
    [InlineData("posts.write:../main")]
    [InlineData("posts.read")]
    [InlineData("timeline.read:main")]
    public void UnknownOrMalformedScopesAreRefused(string text)
    {
        Assert.False(PluginScope.TryParse(text, out _));
    }

    [Fact]
    public void AScopeCoversOnlyItsOwnAudience()
    {
        Assert.True(PluginScope.TryParse("posts.write:main", out PluginScope? main));
        Assert.True(PluginScope.TryParse("posts.write:aud-close", out PluginScope? close));
        Assert.True(PluginScope.TryParse("posts.read:main", out PluginScope? read));
        Assert.False(main.Covers(close));
        Assert.False(main.Covers(read));
    }

    [Fact]
    public void AUiTreeWithEveryNodeReads()
    {
        const string tree = """
            { "type": "settings-page", "sections": [ { "title": "Import", "children": [
              { "type": "text", "markdown": "Paste your **export** below." },
              { "type": "text-field", "id": "export", "label": "Export", "multiline": true },
              { "type": "switch", "id": "photos", "label": "Photos too", "value": true },
              { "type": "dropdown", "id": "audience", "label": "To", "options": ["main", "aud-close"], "value": "main" },
              { "type": "button", "label": "Import", "style": "filled", "action": { "command": "import", "args": { "dry": false } } },
              { "type": "chip", "label": "Recent", "selected": true, "action": { "command": "filter" } },
              { "type": "progress", "label": "Importing", "value": 0.5 },
              { "type": "card", "children": [ { "type": "panel", "title": "Done", "children": [] } ] },
              { "type": "list", "items": [ { "title": "2019", "subtitle": "120 posts", "icon": "photo", "action": { "command": "open", "args": { "year": 2019 } } } ] }
            ] } ] }
            """;
        Assert.True(UiTree.TryParse(tree, out UiNode? root, out string? error), error);
        UiSection section = Assert.Single(root.Sections);
        Assert.Equal(9, section.Children.Count);
        Assert.Equal("true", section.Children[1].Prop("multiline"));
        Assert.Equal(new Dictionary<string, string> { ["dry"] = "false" }, section.Children[4].Action!.Args);
        Assert.Equal("2019", section.Children[8].Items[0].Action!.Args["year"]);
    }

    [Theory]
    [InlineData("""{ "type": "iframe", "src": "https://evil" }""", "isn't a node")]
    [InlineData("""{ "type": "text", "markdown": "x", "color": "#ff0000" }""", "no property color")]
    [InlineData("""{ "type": "text" }""", "needs markdown")]
    [InlineData("""{ "type": "button", "label": "x" }""", "needs an action")]
    [InlineData("""{ "type": "button", "label": "x", "style": "neon", "action": { "command": "c" } }""", "button style")]
    [InlineData("""{ "type": "text", "markdown": "x", "action": { "command": "c" } }""", "no action")]
    [InlineData("""{ "type": "switch", "id": "a", "label": "x", "value": "maybe" }""", "true or false")]
    [InlineData("""{ "type": "progress", "label": "x", "value": 2 }""", "0 to 1")]
    [InlineData("""{ "type": "dropdown", "id": "a", "label": "x", "options": ["a"], "value": "b" }""", "isn't one of its options")]
    [InlineData("""{ "type": "card", "children": [ { "type": "switch", "id": "a", "label": "x" }, { "type": "switch", "id": "a", "label": "y" } ] }""", "used twice")]
    [InlineData("""{ "type": "button", "label": "x", "action": { "command": "c", "url": "https://evil" } }""", "{ command, args }")]
    [InlineData("""[1, 2]""", "object with a type")]
    [InlineData("""{ "type": """, "not valid JSON")]
    public void BadUiTreesAreRefused(string json, string reason)
    {
        Assert.False(UiTree.TryParse(json, out _, out string? error));
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void UiTreesHaveLimits()
    {
        string many = "{ \"type\": \"card\", \"children\": [" + string.Join(",", Enumerable.Repeat("{ \"type\": \"text\", \"markdown\": \"a\" }", UiTree.MaxNodes)) + "] }";
        Assert.False(UiTree.TryParse(many, out _, out string? error));
        Assert.Contains("nodes", error, StringComparison.Ordinal);

        string deep = string.Concat(Enumerable.Repeat("{ \"type\": \"card\", \"children\": [", UiTree.MaxDepth + 1)) + string.Concat(Enumerable.Repeat("] }", UiTree.MaxDepth + 1));
        Assert.False(UiTree.TryParse(deep, out _, out error));

        string text = $$"""{ "type": "text", "markdown": "{{new string('a', UiTree.MaxTextBytes + 1)}}" }""";
        Assert.False(UiTree.TryParse(text, out _, out error));
        Assert.Contains("KiB", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AGoodPackageReads()
    {
        using MemoryStream zip = Samples.Zip(Samples.File("plugin.toml", Samples.Manifest), Samples.File("lib/Importer.dll"), Samples.File("lib/Dep.dll"), Samples.File("assets/icon.png"), Samples.File("signature.json", "{}"));
        Assert.True(PluginPackage.TryRead(zip, out PluginPackage? package, out IReadOnlyList<string> errors), string.Join("; ", errors));
        Assert.Equal(5, package.Files.Count);
        Assert.NotNull(package.Signature);
        Assert.Equal("org.example.importer", package.Manifest.Id);
    }

    [Theory]
    [InlineData("../evil.dll", "'..'")]
    [InlineData("lib/../../evil", "'..'")]
    [InlineData("/etc/passwd", "relative")]
    [InlineData("lib\\evil.dll", "relative")]
    [InlineData("C:/evil", "relative")]
    [InlineData("evil.sh", "only plugin.toml")]
    [InlineData("data/x", "only plugin.toml")]
    [InlineData("lib//x.dll", "empty")]
    [InlineData("lib/link.dll@link", "symbolic link")]
    [InlineData("lib/importer.DLL", "twice")]
    public void HostilePackagesAreRefused(string path, string reason)
    {
        (string, byte[])[] files = [Samples.File("plugin.toml", Samples.Manifest), Samples.File("lib/Importer.dll"), Samples.File(path), Samples.File("lib/IMPORTER.dll")];
        if (reason != "twice")
        {
            files = files[..3];
        }

        using MemoryStream zip = Samples.Zip(files);
        Assert.False(PluginPackage.TryRead(zip, out _, out IReadOnlyList<string> errors));
        Assert.Contains(errors, e => e.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public void AZipBombStopsAtTheLimitAndMissingPiecesAreNamed()
    {
        using MemoryStream bomb = Samples.Zip(Samples.File("plugin.toml", Samples.Manifest), Samples.File("lib/Importer.dll"), ("assets/zeros.bin", new byte[PluginPackage.MaxBytes + 1]));
        Assert.True(bomb.Length < 1024 * 1024);
        Assert.False(PluginPackage.TryRead(bomb, out _, out IReadOnlyList<string> errors));
        Assert.Contains(errors, e => e.Contains("MiB", StringComparison.Ordinal));

        using MemoryStream noEntry = Samples.Zip(Samples.File("plugin.toml", Samples.Manifest));
        Assert.False(PluginPackage.TryRead(noEntry, out _, out errors));
        Assert.Contains(errors, e => e.Contains("isn't in the package", StringComparison.Ordinal));

        using MemoryStream noManifest = Samples.Zip(Samples.File("lib/Importer.dll"));
        Assert.False(PluginPackage.TryRead(noManifest, out _, out errors));
        Assert.Contains("plugin.toml is missing", errors);

        using MemoryStream junk = new([1, 2, 3, 4]);
        Assert.False(PluginPackage.TryRead(junk, out _, out errors));
        Assert.Contains(errors, e => e.Contains("ZIP", StringComparison.Ordinal));
    }
}
