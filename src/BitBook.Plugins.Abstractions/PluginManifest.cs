// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace BitBook.Plugins.Abstractions;

/// <summary>Where a declarative UI contribution goes (docs/design/plugin-api.md §6).</summary>
public enum UiPlacement
{
    /// <summary>The supporting pane (large layouts), or its own destination (compact).</summary>
    Panel,

    /// <summary>A post's "more" menu; it receives the post.</summary>
    PostAction,

    /// <summary>Settings → Plugins → the plugin.</summary>
    SettingsPage,

    /// <summary>The command palette.</summary>
    CommandPalette,
}

/// <summary>A command the plugin offers.</summary>
/// <param name="Id">Its id, unique in the plugin.</param>
/// <param name="Title">What the menu shows.</param>
public sealed record PluginCommand(string Id, string Title);

/// <summary>A UI contribution the plugin declares.</summary>
/// <param name="Placement">Where it goes.</param>
/// <param name="Id">Its id, unique in the plugin.</param>
/// <param name="Title">Its title.</param>
public sealed record PluginContribution(UiPlacement Placement, string Id, string Title);

/// <summary>
/// <c>plugin.toml</c> (docs/design/plugin-api.md §3), read strictly: an unknown API, a license that isn't the GPL, a
/// permission that isn't in §4, or any malformed field means the plugin isn't installed.
/// </summary>
/// <param name="Id">Reverse-DNS id (<c>org.example.importer</c>).</param>
/// <param name="Name">Its name.</param>
/// <param name="Version">Its semantic version.</param>
/// <param name="License">GPL-3.0-or-later or GPL-3.0-only.</param>
/// <param name="Authors">Its authors.</param>
/// <param name="Description">What it does.</param>
/// <param name="Homepage">An https:// page, or null.</param>
/// <param name="Entry">The assembly to run (<c>lib/….dll</c>).</param>
/// <param name="MinBitBook">The oldest BitBook it runs on.</param>
/// <param name="Permissions">What it asks for.</param>
/// <param name="Commands">Its commands.</param>
/// <param name="Contributions">Its UI contributions.</param>
public sealed partial record PluginManifest(
    string Id, string Name, Version Version, string License, IReadOnlyList<string> Authors, string Description, string? Homepage, string Entry,
    Version MinBitBook, IReadOnlyList<PluginScope> Permissions, IReadOnlyList<PluginCommand> Commands, IReadOnlyList<PluginContribution> Contributions)
{
    /// <summary>The licenses a plugin may have (ADR-0008: the API and SDK are GPL, so plugins are too).</summary>
    public static readonly IReadOnlyList<string> Licenses = ["GPL-3.0-or-later", "GPL-3.0-only"];

    /// <summary>The plugin API versions this host runs.</summary>
    public static readonly IReadOnlyList<string> Apis = [PluginApi.Version];

    /// <summary>Reads <c>plugin.toml</c>; every reason it's refused is in <paramref name="errors"/>.</summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out PluginManifest? manifest, out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(text);
        manifest = null;
        List<string> problems = [];
        errors = problems;
        TomlTable model;
        try
        {
            model = TomlSerializer.Deserialize<TomlTable>(text) ?? [];
        }
        catch (TomlException e)
        {
            problems.Add($"plugin.toml isn't valid TOML: {e.Message}");
            return false;
        }

        string id = Text(model, "id", problems, IdPattern(), "a reverse-DNS id of a-z, 0-9, '.' and '-' (org.example.importer)", 128);
        string name = Text(model, "name", problems, null, "a name", 64);
        Version version = SemVer(model, "version", problems);
        string api = Text(model, "api", problems, null, "the plugin API", 64);
        if (api.Length > 0 && !Apis.Contains(api))
        {
            problems.Add($"api: {api} isn't supported here (this BitBook runs {string.Join(", ", Apis)})");
        }

        string license = Text(model, "license", problems, null, "the license", 64);
        if (license.Length > 0 && !Licenses.Contains(license))
        {
            problems.Add($"license: plugins must be {string.Join(" or ", Licenses)} (ADR-0008), not {license}");
        }

        List<string> authors = Strings(model, "authors", problems, required: true);
        string description = Text(model, "description", problems, null, "a description", 1024);
        string? homepage = model.ContainsKey("homepage") ? Text(model, "homepage", problems, HttpsPattern(), "an https:// address", 512) : null;
        string entry = Text(model, "entry", problems, EntryPattern(), "an assembly under lib/ (lib/Plugin.dll)", 256);
        Version min = SemVer(model, "min_bitbook", problems);

        List<PluginScope> permissions = [];
        foreach (string p in Strings(model, "permissions", problems, required: false))
        {
            if (PluginScope.TryParse(p, out PluginScope? scope))
            {
                if (!permissions.Contains(scope))
                {
                    permissions.Add(scope);
                }
            }
            else
            {
                problems.Add($"permissions: {p} isn't a permission BitBook knows (docs/design/plugin-api.md §4)");
            }
        }

        List<PluginCommand> commands = [];
        foreach (TomlTable c in Tables(model, "commands", problems))
        {
            commands.Add(new PluginCommand(Text(c, "id", problems, IdPartPattern(), "a command id of a-z, 0-9 and '-'", 64, "commands."), Text(c, "title", problems, null, "a title", 128, "commands.")));
        }

        List<PluginContribution> contributions = [];
        TomlTable ui = model.TryGetValue("ui", out object? u) && u is TomlTable t ? t : [];
        foreach (TomlTable c in Tables(ui, "contributions", problems))
        {
            string placement = Text(c, "placement", problems, null, "a placement", 32, "ui.contributions.");
            UiPlacement? where = placement switch
            {
                "panel" => UiPlacement.Panel,
                "post-action" => UiPlacement.PostAction,
                "settings-page" => UiPlacement.SettingsPage,
                "command-palette" => UiPlacement.CommandPalette,
                _ => null,
            };
            if (where is null && placement.Length > 0)
            {
                problems.Add($"ui.contributions.placement: {placement} isn't panel, post-action, settings-page or command-palette");
            }

            contributions.Add(new PluginContribution(where ?? UiPlacement.Panel, Text(c, "id", problems, IdPartPattern(), "an id of a-z, 0-9 and '-'", 64, "ui.contributions."), Text(c, "title", problems, null, "a title", 128, "ui.contributions.")));
        }

        if (commands.Count > 0 && !permissions.Any(p => p.Kind == PluginScopeKind.Commands))
        {
            problems.Add("commands are declared without the commands permission");
        }

        if (contributions.Count > 0 && !permissions.Any(p => p.Kind == PluginScopeKind.UiContribute))
        {
            problems.Add("ui.contributions are declared without the ui.contribute permission");
        }

        Duplicates(commands.Select(c => c.Id), "commands", problems);
        Duplicates(contributions.Select(c => c.Id), "ui.contributions", problems);
        if (problems.Count > 0)
        {
            return false;
        }

        manifest = new PluginManifest(id, name, version, license, authors, description, homepage, entry, min, permissions, commands, contributions);
        return true;
    }

    private static string Text(TomlTable table, string key, List<string> problems, Regex? pattern, string what, int max, string prefix = "")
    {
        if (!table.TryGetValue(key, out object? value) || value is not string text || text.Trim().Length == 0)
        {
            problems.Add($"{prefix}{key}: {what} is required");
            return string.Empty;
        }

        if (text.Length > max || (pattern is not null && !pattern.IsMatch(text)) || text.Any(char.IsControl))
        {
            problems.Add($"{prefix}{key}: must be {what}, at most {max} characters");
            return string.Empty;
        }

        return text;
    }

    private static Version SemVer(TomlTable table, string key, List<string> problems)
    {
        string text = Text(table, key, problems, SemVerPattern(), "a version like 1.2.0", 32);
        return text.Length > 0 ? Version.Parse(text) : new Version(0, 0, 0);
    }

    private static List<string> Strings(TomlTable table, string key, List<string> problems, bool required)
    {
        if (!table.TryGetValue(key, out object? value))
        {
            if (required)
            {
                problems.Add($"{key}: a list is required");
            }

            return [];
        }

        if (value is not TomlArray array || array.Any(i => i is not string s || s.Length == 0 || s.Length > 256 || s.Any(char.IsControl)) || array.Count > 64)
        {
            problems.Add($"{key}: must be a list of up to 64 strings without control characters");
            return [];
        }

        return [.. array.Cast<string>()];
    }

    private static TomlTableArray Tables(TomlTable table, string key, List<string> problems)
    {
        if (!table.TryGetValue(key, out object? value))
        {
            return [];
        }

        if (value is not TomlTableArray array || array.Count > 64)
        {
            problems.Add($"{key}: must be up to 64 [[{key}]] tables");
            return [];
        }

        return array;
    }

    private static void Duplicates(IEnumerable<string> ids, string what, List<string> problems)
    {
        foreach (string id in ids.Where(i => i.Length > 0).GroupBy(i => i, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            problems.Add($"{what}: the id {id} is used twice");
        }
    }

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*(\.[a-z0-9]+(-[a-z0-9]+)*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPartPattern();

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})$", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerPattern();

    [GeneratedRegex(@"^lib/[A-Za-z0-9._-]+\.dll$", RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();

    [GeneratedRegex(@"^https://[^\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HttpsPattern();
}
