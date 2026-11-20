// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.RegularExpressions;
using BitBook.Plugins.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>
/// One node of a plugin's declarative UI (DESIGN.md §11, docs/design/plugin-api.md §6), as the app shows it with its own
/// components. A plugin never ships UI code: its tree, already checked by the daemon, is read again here
/// (<see cref="UiTree.TryParse"/>) and becomes these view models.
/// </summary>
public abstract class PluginNode : ObservableObject
{
    /// <summary>Builds the view models of a checked tree; actions go to <paramref name="owner"/>.</summary>
    public static PluginNode Build(UiNode node, IPluginActions owner)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(owner);
        IReadOnlyList<PluginNode> Children() => [.. node.Children.Select(c => Build(c, owner))];
        return node.Kind switch
        {
            "panel" => new PluginPanelNode(node.Prop("title"), Children()),
            "card" => new PluginCardNode(Children()),
            "text" => new PluginTextNode(PluginText.Plain(node.Prop("markdown"))),
            "list" => new PluginListNode([.. node.Items.Select(i => new PluginListRow(i.Title, i.Subtitle, i.Action, owner))]),
            "button" => new PluginButtonNode(node.Prop("label"), node.Prop("style", "filled"), node.Action, owner),
            "chip" => new PluginChipNode(node.Prop("label"), node.Prop("selected") == "true", node.Action, owner),
            "text-field" => new PluginTextFieldNode(node.Prop("id"), node.Prop("label"), node.Prop("value"), node.Prop("multiline") == "true"),
            "switch" => new PluginSwitchNode(node.Prop("id"), node.Prop("label"), node.Prop("value") == "true"),
            "dropdown" => new PluginDropdownNode(node.Prop("id"), node.Prop("label"), node.Options, node.Prop("value")),
            "progress" => new PluginProgressNode(node.Prop("label"), double.TryParse(node.Prop("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null),
            "settings-page" => new PluginSettingsPageNode([.. node.Sections.Select(s => new PluginSectionNode(s.Title, [.. s.Children.Select(c => Build(c, owner))]))]),
            _ => new PluginTextNode(string.Empty),
        };
    }

    /// <summary>Every field in this subtree (text fields, switches, dropdowns).</summary>
    public virtual IEnumerable<PluginFieldNode> Fields() => [];
}

/// <summary>What activating a plugin's button, chip or list row does.</summary>
public interface IPluginActions
{
    /// <summary>Sends <paramref name="action"/> to the plugin with the contribution's current field values.</summary>
    public Task ActivateAsync(UiAction action);
}

/// <summary>A node with children.</summary>
/// <param name="children">Its children.</param>
public abstract class PluginContainerNode(IReadOnlyList<PluginNode> children) : PluginNode
{
    /// <summary>Its children.</summary>
    public IReadOnlyList<PluginNode> Children { get; } = children;

    /// <inheritdoc />
    public override IEnumerable<PluginFieldNode> Fields() => Children.SelectMany(c => c.Fields());
}

/// <summary>A panel: a title and its content.</summary>
/// <param name="title">Its title.</param>
/// <param name="children">Its content.</param>
public sealed class PluginPanelNode(string title, IReadOnlyList<PluginNode> children) : PluginContainerNode(children)
{
    /// <summary>Its title.</summary>
    public string Title { get; } = title;
}

/// <summary>A card around its content.</summary>
/// <param name="children">Its content.</param>
public sealed class PluginCardNode(IReadOnlyList<PluginNode> children) : PluginContainerNode(children);

/// <summary>Text.</summary>
/// <param name="text">The text (Markdown shown as plain text).</param>
public sealed class PluginTextNode(string text) : PluginNode
{
    /// <summary>The text.</summary>
    public string Text { get; } = text;
}

/// <summary>A list of rows.</summary>
/// <param name="rows">Its rows.</param>
public sealed class PluginListNode(IReadOnlyList<PluginListRow> rows) : PluginNode
{
    /// <summary>Its rows.</summary>
    public IReadOnlyList<PluginListRow> Rows { get; } = rows;
}

/// <summary>A list row, which may do something when tapped.</summary>
public sealed class PluginListRow
{
    /// <summary>Creates it.</summary>
    public PluginListRow(string title, string? subtitle, UiAction? action, IPluginActions owner)
    {
        Title = title;
        Subtitle = subtitle ?? string.Empty;
        Activate = new AsyncRelayCommand(() => action is null ? Task.CompletedTask : owner.ActivateAsync(action), () => action is not null);
        IsActionable = action is not null;
    }

    /// <summary>Its title.</summary>
    public string Title { get; }

    /// <summary>Its second line, or empty.</summary>
    public string Subtitle { get; }

    /// <summary>Whether it has a second line.</summary>
    public bool HasSubtitle => Subtitle.Length > 0;

    /// <summary>Whether tapping it does something.</summary>
    public bool IsActionable { get; }

    /// <summary>Tapping it.</summary>
    public IAsyncRelayCommand Activate { get; }
}

/// <summary>A button: filled, tonal, outlined or text.</summary>
public sealed class PluginButtonNode : PluginNode
{
    /// <summary>Creates it.</summary>
    public PluginButtonNode(string label, string style, UiAction? action, IPluginActions owner)
    {
        Label = label;
        Style = style is "filled" or "tonal" or "outlined" or "text" ? style : "filled";
        Activate = new AsyncRelayCommand(() => action is null ? Task.CompletedTask : owner.ActivateAsync(action));
    }

    /// <summary>Its label.</summary>
    public string Label { get; }

    /// <summary>Its style.</summary>
    public string Style { get; }

    /// <summary>Whether it's filled.</summary>
    public bool IsFilled => Style == "filled";

    /// <summary>Whether it's tonal.</summary>
    public bool IsTonal => Style == "tonal";

    /// <summary>Whether it's outlined.</summary>
    public bool IsOutlined => Style == "outlined";

    /// <summary>Whether it's a text button.</summary>
    public bool IsText => Style == "text";

    /// <summary>Pressing it.</summary>
    public IAsyncRelayCommand Activate { get; }
}

/// <summary>A chip, selected or not.</summary>
public sealed class PluginChipNode : PluginNode
{
    /// <summary>Creates it.</summary>
    public PluginChipNode(string label, bool selected, UiAction? action, IPluginActions owner)
    {
        Label = label;
        Selected = selected;
        Activate = new AsyncRelayCommand(() => action is null ? Task.CompletedTask : owner.ActivateAsync(action));
    }

    /// <summary>Its label.</summary>
    public string Label { get; }

    /// <summary>Whether it's selected.</summary>
    public bool Selected { get; }

    /// <summary>Tapping it.</summary>
    public IAsyncRelayCommand Activate { get; }
}

/// <summary>A field: its value goes to the plugin with every action of its contribution.</summary>
/// <param name="id">Its id.</param>
/// <param name="label">Its label.</param>
public abstract class PluginFieldNode(string id, string label) : PluginNode
{
    /// <summary>Its id.</summary>
    public string Id { get; } = id;

    /// <summary>Its label.</summary>
    public string Label { get; } = label;

    /// <summary>Its value as the plugin receives it ("true"/"false" for a switch).</summary>
    public abstract string FieldValue { get; set; }

    /// <inheritdoc />
    public override IEnumerable<PluginFieldNode> Fields() => [this];
}

/// <summary>A text field.</summary>
public sealed partial class PluginTextFieldNode : PluginFieldNode
{
    /// <summary>Creates it.</summary>
    public PluginTextFieldNode(string id, string label, string value, bool multiline)
        : base(id, label)
    {
        Value = value;
        Multiline = multiline;
    }

    /// <summary>Its text.</summary>
    [ObservableProperty]
    public partial string Value { get; set; }

    /// <summary>Whether it takes several lines.</summary>
    public bool Multiline { get; }

    /// <inheritdoc />
    public override string FieldValue { get => Value; set => Value = value; }
}

/// <summary>A switch.</summary>
public sealed partial class PluginSwitchNode : PluginFieldNode
{
    /// <summary>Creates it.</summary>
    public PluginSwitchNode(string id, string label, bool value)
        : base(id, label)
    {
        Value = value;
    }

    /// <summary>Whether it's on.</summary>
    [ObservableProperty]
    public partial bool Value { get; set; }

    /// <inheritdoc />
    public override string FieldValue { get => Value ? "true" : "false"; set => Value = value == "true"; }
}

/// <summary>A dropdown.</summary>
public sealed partial class PluginDropdownNode : PluginFieldNode
{
    /// <summary>Creates it.</summary>
    public PluginDropdownNode(string id, string label, IReadOnlyList<string> options, string value)
        : base(id, label)
    {
        Options = options;
        Value = options.Contains(value) ? value : options.Count > 0 ? options[0] : string.Empty;
    }

    /// <summary>Its choices.</summary>
    public IReadOnlyList<string> Options { get; }

    /// <summary>The choice.</summary>
    [ObservableProperty]
    public partial string Value { get; set; }

    /// <inheritdoc />
    public override string FieldValue { get => Value; set => Value = Options.Contains(value) ? value : Value; }
}

/// <summary>Progress, with a label: a fraction, or indeterminate.</summary>
/// <param name="label">What's in progress.</param>
/// <param name="value">The fraction done (0 to 1), or null if unknown.</param>
public sealed class PluginProgressNode(string label, double? value) : PluginNode
{
    /// <summary>What's in progress.</summary>
    public string Label { get; } = label;

    /// <summary>Whether how far it is is unknown.</summary>
    public bool IsIndeterminate => value is null;

    /// <summary>How far it is, 0 to 100.</summary>
    public double Percent => Math.Clamp((value ?? 0) * 100, 0, 100);
}

/// <summary>A settings page of titled sections.</summary>
/// <param name="sections">Its sections.</param>
public sealed class PluginSettingsPageNode(IReadOnlyList<PluginSectionNode> sections) : PluginNode
{
    /// <summary>Its sections.</summary>
    public IReadOnlyList<PluginSectionNode> Sections { get; } = sections;

    /// <inheritdoc />
    public override IEnumerable<PluginFieldNode> Fields() => Sections.SelectMany(s => s.Fields());
}

/// <summary>A section of a settings page.</summary>
/// <param name="title">Its title.</param>
/// <param name="children">Its content.</param>
public sealed class PluginSectionNode(string title, IReadOnlyList<PluginNode> children) : PluginContainerNode(children)
{
    /// <summary>Its title.</summary>
    public string Title { get; } = title;
}

/// <summary>Plugin text: the Markdown subset shown as plain text (emphasis and code marks dropped).</summary>
public static partial class PluginText
{
    /// <summary>The text without Markdown's emphasis and code marks.</summary>
    public static string Plain(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        return Marks().Replace(markdown, string.Empty);
    }

    [GeneratedRegex(@"\*\*|__|`", RegexOptions.CultureInvariant)]
    private static partial Regex Marks();
}
