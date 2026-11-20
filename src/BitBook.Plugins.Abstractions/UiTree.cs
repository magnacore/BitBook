// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace BitBook.Plugins.Abstractions;

/// <summary>What activating a node sends to its plugin: a command and its arguments (docs/design/plugin-api.md §6).</summary>
/// <param name="Command">The command's id.</param>
/// <param name="Args">Its arguments (strings).</param>
public sealed record UiAction(string Command, IReadOnlyDictionary<string, string> Args);

/// <summary>A row of a <c>list</c> node.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Subtitle">A second line, or null.</param>
/// <param name="Icon">A Material Symbols name, or null.</param>
/// <param name="Action">What tapping it does, or null.</param>
public sealed record UiListItem(string Title, string? Subtitle, string? Icon, UiAction? Action);

/// <summary>A section of a <c>settings-page</c>.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Children">Its nodes.</param>
public sealed record UiSection(string Title, IReadOnlyList<UiNode> Children);

/// <summary>
/// One node of a plugin's declarative UI (docs/design/plugin-api.md §6), as BitBook renders it with its own components:
/// <c>panel</c>, <c>card</c>, <c>text</c>, <c>list</c>, <c>button</c>, <c>chip</c>, <c>text-field</c>, <c>switch</c>,
/// <c>dropdown</c>, <c>progress</c>, <c>settings-page</c>. No colours, fonts, network images or free layout.
/// </summary>
/// <param name="Kind">The node's kind.</param>
/// <param name="Props">Its text properties (title, label, markdown, id, value, style…), as strings.</param>
/// <param name="Children">Its child nodes (panel, card).</param>
/// <param name="Action">What activating it does (button, chip).</param>
/// <param name="Items">A list's rows.</param>
/// <param name="Options">A dropdown's choices.</param>
/// <param name="Sections">A settings page's sections.</param>
public sealed record UiNode(
    string Kind, IReadOnlyDictionary<string, string> Props, IReadOnlyList<UiNode> Children, UiAction? Action, IReadOnlyList<UiListItem> Items,
    IReadOnlyList<string> Options, IReadOnlyList<UiSection> Sections)
{
    /// <summary>A text property, or <paramref name="fallback"/>.</summary>
    public string Prop(string name, string fallback = "") => Props.TryGetValue(name, out string? value) ? value : fallback;
}

/// <summary>
/// Reads a plugin's UI tree strictly (docs/design/plugin-api.md §6): known kinds and properties only, at most
/// <see cref="MaxNodes"/> nodes, <see cref="MaxTextBytes"/> of text and <see cref="MaxDepth"/> levels, unique field ids.
/// Anything else refuses the whole tree, so a plugin can't hand the app something it would draw wrongly.
/// </summary>
public static class UiTree
{
    /// <summary>The most nodes a tree may have.</summary>
    public const int MaxNodes = 500;

    /// <summary>The most text a tree may carry, in UTF-8 bytes.</summary>
    public const int MaxTextBytes = 64 * 1024;

    /// <summary>The deepest a tree may nest.</summary>
    public const int MaxDepth = 16;

    private static readonly Dictionary<string, (string[] Required, string[] Optional, bool Children, bool Action)> Kinds = new(StringComparer.Ordinal)
    {
        ["panel"] = (["title"], [], true, false),
        ["card"] = ([], [], true, false),
        ["text"] = (["markdown"], [], false, false),
        ["list"] = ([], [], false, false),
        ["button"] = (["label"], ["style"], false, true),
        ["chip"] = (["label"], ["selected"], false, true),
        ["text-field"] = (["id", "label"], ["value", "multiline"], false, false),
        ["switch"] = (["id", "label"], ["value"], false, false),
        ["dropdown"] = (["id", "label"], ["value"], false, false),
        ["progress"] = (["label"], ["value"], false, false),
        ["settings-page"] = ([], [], false, false),
    };

    private static readonly string[] ButtonStyles = ["filled", "tonal", "outlined", "text"];

    private static readonly string[] Flags = ["selected", "multiline"];

    private static readonly string[] Structural = ["type", "children", "action", "items", "options", "sections"];

    /// <summary>Reads a tree from its JSON; <paramref name="error"/> says why not.</summary>
    public static bool TryParse(string json, [NotNullWhen(true)] out UiNode? root, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(json);
        root = null;
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxTextBytes * 2)
        {
            error = "the tree is too large";
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = (MaxDepth * 3) + 4 });
            Budget budget = new();
            HashSet<string> fields = new(StringComparer.Ordinal);
            root = Node(document.RootElement, 1, budget, fields);
            error = null;
            return true;
        }
        catch (JsonException e)
        {
            error = $"not valid JSON: {e.Message}";
            return false;
        }
        catch (InvalidDataException e)
        {
            error = e.Message;
            return false;
        }
    }

    private static UiNode Node(JsonElement e, int depth, Budget budget, HashSet<string> fields)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException($"the tree nests deeper than {MaxDepth} levels");
        }

        if (++budget.Nodes > MaxNodes)
        {
            throw new InvalidDataException($"the tree has more than {MaxNodes} nodes");
        }

        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("type", out JsonElement typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("a node is an object with a type");
        }

        string kind = typeElement.GetString()!;
        if (!Kinds.TryGetValue(kind, out (string[] Required, string[] Optional, bool Children, bool Action) spec))
        {
            throw new InvalidDataException($"{kind} isn't a node BitBook draws");
        }

        Dictionary<string, string> props = new(StringComparer.Ordinal);
        foreach (JsonProperty p in e.EnumerateObject().Where(p => !Structural.Contains(p.Name)))
        {
            if (!spec.Required.Contains(p.Name) && !spec.Optional.Contains(p.Name))
            {
                throw new InvalidDataException($"{kind} has no property {p.Name}");
            }

            props[p.Name] = Scalar(p.Value, $"{kind}.{p.Name}", budget);
        }

        foreach (string required in spec.Required.Where(r => !props.ContainsKey(r)))
        {
            throw new InvalidDataException($"{kind} needs {required}");
        }

        CheckValues(kind, props, fields);
        List<UiNode> children = spec.Children ? Many(e, "children", depth, budget, fields) : NoneOf(e, "children", kind);
        UiAction? action = spec.Action ? (e.TryGetProperty("action", out JsonElement a) ? Action(a, budget) : throw new InvalidDataException($"{kind} needs an action")) : NoAction(e, kind);
        List<UiListItem> items = kind == "list" ? Items(e, budget) : NoneOf<UiListItem>(e, "items", kind);
        List<string> options = kind == "dropdown" ? Options(e, budget) : NoneOf<string>(e, "options", kind);
        List<UiSection> sections = kind == "settings-page" ? Sections(e, depth, budget, fields) : NoneOf<UiSection>(e, "sections", kind);
        if (kind == "dropdown" && props.TryGetValue("value", out string? chosen) && !options.Contains(chosen))
        {
            throw new InvalidDataException($"dropdown {props["id"]}: its value isn't one of its options");
        }

        return new UiNode(kind, props, children, action, items, options, sections);
    }

    private static void CheckValues(string kind, Dictionary<string, string> props, HashSet<string> fields)
    {
        if (props.TryGetValue("id", out string? id) && !fields.Add(id))
        {
            throw new InvalidDataException($"the field id {id} is used twice");
        }

        if (kind == "button" && props.TryGetValue("style", out string? style) && !ButtonStyles.Contains(style))
        {
            throw new InvalidDataException($"button style {style} isn't filled, tonal, outlined or text");
        }

        foreach (string flag in Flags.Where(props.ContainsKey))
        {
            Bool(props[flag], $"{kind}.{flag}");
        }

        if (kind == "switch" && props.TryGetValue("value", out string? on))
        {
            Bool(on, "switch.value");
        }

        if (kind == "progress" && props.TryGetValue("value", out string? progress)
            && (!double.TryParse(progress, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 0 || v > 1))
        {
            throw new InvalidDataException("progress.value is a number from 0 to 1");
        }
    }

    private static void Bool(string value, string what)
    {
        if (value is not ("true" or "false"))
        {
            throw new InvalidDataException($"{what} is true or false");
        }
    }

    private static string Scalar(JsonElement value, string what, Budget budget)
    {
        string text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException($"{what} must be text, a number or true/false"),
        };
        budget.Spend(text);
        return text;
    }

    private static List<UiNode> Many(JsonElement e, string name, int depth, Budget budget, HashSet<string> fields)
    {
        if (!e.TryGetProperty(name, out JsonElement list))
        {
            return [];
        }

        return list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(c => Node(c, depth + 1, budget, fields))]
            : throw new InvalidDataException($"{name} is a list");
    }

    private static UiAction Action(JsonElement a, Budget budget)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("command", out JsonElement command) || command.ValueKind != JsonValueKind.String
            || a.EnumerateObject().Any(p => p.Name is not ("command" or "args")))
        {
            throw new InvalidDataException("an action is { command, args }");
        }

        Dictionary<string, string> args = new(StringComparer.Ordinal);
        if (a.TryGetProperty("args", out JsonElement argsElement))
        {
            if (argsElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("an action's args are an object");
            }

            foreach (JsonProperty p in argsElement.EnumerateObject())
            {
                args[p.Name] = Scalar(p.Value, $"args.{p.Name}", budget);
            }
        }

        string id = command.GetString()!;
        budget.Spend(id);
        return new UiAction(id, args);
    }

    private static List<UiListItem> Items(JsonElement e, Budget budget)
    {
        if (!e.TryGetProperty("items", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("a list needs items");
        }

        List<UiListItem> items = [];
        foreach (JsonElement i in list.EnumerateArray())
        {
            if (++budget.Nodes > MaxNodes)
            {
                throw new InvalidDataException($"the tree has more than {MaxNodes} nodes");
            }

            if (i.ValueKind != JsonValueKind.Object || !i.TryGetProperty("title", out JsonElement title)
                || i.EnumerateObject().Any(p => p.Name is not ("title" or "subtitle" or "icon" or "action")))
            {
                throw new InvalidDataException("a list item is { title, subtitle?, icon?, action? }");
            }

            items.Add(new UiListItem(
                Scalar(title, "item.title", budget),
                i.TryGetProperty("subtitle", out JsonElement s) ? Scalar(s, "item.subtitle", budget) : null,
                i.TryGetProperty("icon", out JsonElement icon) ? Scalar(icon, "item.icon", budget) : null,
                i.TryGetProperty("action", out JsonElement action) ? Action(action, budget) : null));
        }

        return items;
    }

    private static List<string> Options(JsonElement e, Budget budget)
    {
        if (!e.TryGetProperty("options", out JsonElement list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            throw new InvalidDataException("a dropdown needs options");
        }

        return [.. list.EnumerateArray().Select(o => o.ValueKind == JsonValueKind.String ? Spent(o.GetString()!, budget) : throw new InvalidDataException("options are text"))];
    }

    private static List<UiSection> Sections(JsonElement e, int depth, Budget budget, HashSet<string> fields)
    {
        if (!e.TryGetProperty("sections", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("a settings page needs sections");
        }

        List<UiSection> sections = [];
        foreach (JsonElement s in list.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("title", out JsonElement title) || s.EnumerateObject().Any(p => p.Name is not ("title" or "children")))
            {
                throw new InvalidDataException("a section is { title, children }");
            }

            sections.Add(new UiSection(Scalar(title, "section.title", budget), Many(s, "children", depth, budget, fields)));
        }

        return sections;
    }

    private static string Spent(string text, Budget budget)
    {
        budget.Spend(text);
        return text;
    }

    private static List<T> NoneOf<T>(JsonElement e, string name, string kind) => e.TryGetProperty(name, out _) ? throw new InvalidDataException($"{kind} has no {name}") : [];

    private static List<UiNode> NoneOf(JsonElement e, string name, string kind) => NoneOf<UiNode>(e, name, kind);

    private static UiAction? NoAction(JsonElement e, string kind) => e.TryGetProperty("action", out _) ? throw new InvalidDataException($"{kind} has no action") : null;

    private sealed class Budget
    {
        private int _bytes;

        public int Nodes { get; set; }

        public void Spend(string text)
        {
            _bytes += System.Text.Encoding.UTF8.GetByteCount(text);
            if (_bytes > MaxTextBytes)
            {
                throw new InvalidDataException($"the tree has more than {MaxTextBytes / 1024} KiB of text");
            }
        }
    }
}
