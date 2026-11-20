// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BitBook.Plugins.Sdk;

/// <summary>
/// A node of a declarative UI tree (docs/design/plugin-api.md §6), built with <see cref="UiKit"/> and sent with
/// <see cref="PluginContext.ShowAsync"/>. BitBook draws it with its own components.
/// </summary>
public sealed class UiElement
{
    internal UiElement(JsonObject node)
    {
        Node = node;
    }

    internal JsonObject Node { get; }

    /// <summary>The tree as the API sends it.</summary>
    public string ToJson() => Node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}

/// <summary>A row of a list.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Subtitle">A second line.</param>
/// <param name="Icon">A Material Symbols name.</param>
/// <param name="Command">What tapping it runs.</param>
/// <param name="Args">The command's arguments.</param>
public sealed record UiItem(string Title, string? Subtitle = null, string? Icon = null, string? Command = null, IReadOnlyDictionary<string, string>? Args = null);

/// <summary>Builders for every node BitBook draws (docs/design/plugin-api.md §6).</summary>
public static class UiKit
{
    /// <summary>A titled panel.</summary>
    public static UiElement Panel(string title, params UiElement[] children) => Create("panel", [("title", title)], children);

    /// <summary>A card.</summary>
    public static UiElement Card(params UiElement[] children) => Create("card", [], children);

    /// <summary>Text (the Markdown subset of posts).</summary>
    public static UiElement Text(string markdown) => Create("text", [("markdown", markdown)]);

    /// <summary>A button: filled, tonal, outlined or text.</summary>
    public static UiElement Button(string label, string command, string style = "filled", IReadOnlyDictionary<string, string>? args = null) =>
        Create("button", [("label", label), ("style", style)], action: Action(command, args));

    /// <summary>A chip.</summary>
    public static UiElement Chip(string label, bool selected, string command, IReadOnlyDictionary<string, string>? args = null) =>
        Create("chip", [("label", label), ("selected", selected)], action: Action(command, args));

    /// <summary>A text field; its value comes back with commands, by id.</summary>
    public static UiElement TextField(string id, string label, string value = "", bool multiline = false) =>
        Create("text-field", [("id", id), ("label", label), ("value", value), ("multiline", multiline)]);

    /// <summary>A switch.</summary>
    public static UiElement Switch(string id, string label, bool value) => Create("switch", [("id", id), ("label", label), ("value", value)]);

    /// <summary>A dropdown.</summary>
    public static UiElement Dropdown(string id, string label, IReadOnlyList<string> options, string value)
    {
        UiElement e = Create("dropdown", [("id", id), ("label", label), ("value", value)]);
        e.Node["options"] = new JsonArray([.. (options ?? []).Select(o => (JsonNode?)JsonValue.Create(o))]);
        return e;
    }

    /// <summary>Progress: a fraction, or indeterminate (null).</summary>
    public static UiElement Progress(string label, double? value = null) => value is double v ? Create("progress", [("label", label), ("value", v)]) : Create("progress", [("label", label)]);

    /// <summary>A list.</summary>
    public static UiElement List(params UiItem[] items)
    {
        UiElement e = Create("list", []);
        e.Node["items"] = new JsonArray([.. (items ?? []).Select(i =>
        {
            JsonObject item = new() { ["title"] = i.Title };
            if (i.Subtitle is not null)
            {
                item["subtitle"] = i.Subtitle;
            }

            if (i.Icon is not null)
            {
                item["icon"] = i.Icon;
            }

            if (i.Command is not null)
            {
                item["action"] = Action(i.Command, i.Args);
            }

            return (JsonNode?)item;
        })]);
        return e;
    }

    /// <summary>A settings page of titled sections.</summary>
    public static UiElement SettingsPage(params (string Title, UiElement[] Children)[] sections)
    {
        UiElement e = Create("settings-page", []);
        e.Node["sections"] = new JsonArray([.. (sections ?? []).Select(s => (JsonNode?)new JsonObject { ["title"] = s.Title, ["children"] = new JsonArray([.. s.Children.Select(c => (JsonNode?)c.Node.DeepClone())]) })]);
        return e;
    }

    private static UiElement Create(string type, (string Name, object Value)[] props, UiElement[]? children = null, JsonObject? action = null)
    {
        JsonObject node = new() { ["type"] = type };
        foreach ((string name, object value) in props)
        {
            node[name] = value switch
            {
                bool b => JsonValue.Create(b),
                double d => JsonValue.Create(d),
                _ => JsonValue.Create(value.ToString()),
            };
        }

        if (children is not null)
        {
            node["children"] = new JsonArray([.. children.Select(c => (JsonNode?)c.Node.DeepClone())]);
        }

        if (action is not null)
        {
            node["action"] = action;
        }

        return new UiElement(node);
    }

    private static JsonObject Action(string command, IReadOnlyDictionary<string, string>? args)
    {
        JsonObject action = new() { ["command"] = command };
        if (args is { Count: > 0 })
        {
            action["args"] = new JsonObject([.. args.Select(a => new KeyValuePair<string, JsonNode?>(a.Key, a.Value))]);
        }

        return action;
    }
}
