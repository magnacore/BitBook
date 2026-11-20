// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace BitBook.Plugins.Abstractions;

/// <summary>What a permission lets a plugin do (docs/design/plugin-api.md §4). There is no scope for keys, the folder,
/// the network identity, devices, pairing, friend requests, or settings beyond the plugin's own.</summary>
public enum PluginScopeKind
{
    /// <summary>Read posts, comments and reactions the user can see, in every audience.</summary>
    TimelineRead,

    /// <summary>Read posts of one audience.</summary>
    PostsRead,

    /// <summary>Create posts in one audience, and edit or delete the posts it created there.</summary>
    PostsWrite,

    /// <summary>Read chats.</summary>
    ChatsRead,

    /// <summary>Send chat messages.</summary>
    ChatsWrite,

    /// <summary>Read the attachments of posts it may read.</summary>
    MediaRead,

    /// <summary>Upload attachments for its own posts and messages.</summary>
    MediaWrite,

    /// <summary>Friends' names, identity keys and audiences (never addresses or devices).</summary>
    FriendsRead,

    /// <summary>Show notifications.</summary>
    Notifications,

    /// <summary>Register declarative UI.</summary>
    UiContribute,

    /// <summary>Register commands.</summary>
    Commands,
}

/// <summary>
/// One permission a plugin asks for, as <c>plugin.toml</c> writes it: <c>timeline.read</c>, <c>posts.write:main</c>.
/// Denied unless the user granted it; every API call is checked against the granted ones.
/// </summary>
/// <param name="Kind">What it grants.</param>
/// <param name="Audience">For <c>posts.read</c> and <c>posts.write</c>: the audience feed (<c>main</c> or <c>aud-…</c>).</param>
public sealed partial record PluginScope(PluginScopeKind Kind, string? Audience = null)
{
    private static readonly Dictionary<string, PluginScopeKind> Names = new(StringComparer.Ordinal)
    {
        ["timeline.read"] = PluginScopeKind.TimelineRead,
        ["posts.read"] = PluginScopeKind.PostsRead,
        ["posts.write"] = PluginScopeKind.PostsWrite,
        ["chats.read"] = PluginScopeKind.ChatsRead,
        ["chats.write"] = PluginScopeKind.ChatsWrite,
        ["media.read"] = PluginScopeKind.MediaRead,
        ["media.write"] = PluginScopeKind.MediaWrite,
        ["friends.read"] = PluginScopeKind.FriendsRead,
        ["notifications"] = PluginScopeKind.Notifications,
        ["ui.contribute"] = PluginScopeKind.UiContribute,
        ["commands"] = PluginScopeKind.Commands,
    };

    /// <summary>Whether this scope names an audience.</summary>
    public static bool TakesAudience(PluginScopeKind kind) => kind is PluginScopeKind.PostsRead or PluginScopeKind.PostsWrite;

    /// <summary>Reads a scope; an unknown name, a missing or stray audience, or a malformed one is refused.</summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out PluginScope? scope)
    {
        scope = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int colon = text.IndexOf(':', StringComparison.Ordinal);
        string name = colon < 0 ? text : text[..colon];
        string? audience = colon < 0 ? null : text[(colon + 1)..];
        if (!Names.TryGetValue(name, out PluginScopeKind kind) || TakesAudience(kind) != (audience is not null)
            || (audience is not null && !AudiencePattern().IsMatch(audience)))
        {
            return false;
        }

        scope = new PluginScope(kind, audience);
        return true;
    }

    /// <summary>Whether this scope allows what <paramref name="needed"/> asks for.</summary>
    public bool Covers(PluginScope needed)
    {
        ArgumentNullException.ThrowIfNull(needed);
        return Kind == needed.Kind && string.Equals(Audience, needed.Audience, StringComparison.Ordinal);
    }

    /// <summary>The consent dialog's words (docs/design/plugin-api.md §4); <paramref name="audienceName"/> names the audience as the user knows it.</summary>
    public string ConsentText(string? audienceName = null)
    {
        string audience = audienceName ?? (Audience == "main" ? "Friends" : Audience?.StartsWith("aud-", StringComparison.Ordinal) == true ? Audience["aud-".Length..] : Audience ?? string.Empty);
        return Kind switch
        {
            PluginScopeKind.TimelineRead => "Read your timeline",
            PluginScopeKind.PostsRead => $"Read posts shared with {audience}",
            PluginScopeKind.PostsWrite => $"Post as you to {audience}",
            PluginScopeKind.ChatsRead => "Read your chats",
            PluginScopeKind.ChatsWrite => "Send chat messages as you",
            PluginScopeKind.MediaRead => "Open photos and videos in posts it can read",
            PluginScopeKind.MediaWrite => "Attach photos and videos",
            PluginScopeKind.FriendsRead => "See your friends list",
            PluginScopeKind.Notifications => "Show notifications",
            PluginScopeKind.UiContribute => "Add screens and buttons",
            _ => "Add commands",
        };
    }

    /// <inheritdoc />
    public override string ToString()
    {
        string name = Names.First(n => n.Value == Kind).Key;
        return Audience is null ? name : $"{name}:{Audience}";
    }

    [GeneratedRegex("^(main|aud-[a-z0-9-]{1,32})$", RegexOptions.CultureInvariant)]
    private static partial Regex AudiencePattern();
}
