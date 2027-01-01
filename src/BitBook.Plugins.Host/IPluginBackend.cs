// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Plugin.V1;

namespace BitBook.Plugins.Host;

/// <summary>Something that happened, for plugins that may know (docs/design/plugin-api.md §5 Events).</summary>
/// <param name="Kind">post.received, chat.received, friend.accepted, sync.completed.</param>
/// <param name="Identity">The feed's owner, or the friend.</param>
/// <param name="Audience">The audience feed (post.received), or empty.</param>
public sealed record PluginEvent(string Kind, string Identity, string Audience);

/// <summary>
/// What the daemon does for plugins (TODO 4.14). The host checks permissions, ownership and limits before it calls any
/// of this; the daemon does the work as it would for the user (signed by the device, through its single writer), and
/// marks what a plugin wrote with its <c>generator</c> (SPEC §6.1). Refusals come back as gRPC errors.
/// </summary>
public interface IPluginBackend
{
    /// <summary>Whether the daemon runs (plugins only run then).</summary>
    public bool IsRunning { get; }

    /// <summary>The user's identity (bech32m).</summary>
    public string Identity { get; }

    /// <summary>Posts the user can see, newest first, older than <paramref name="before"/> if given.</summary>
    public Task<IReadOnlyList<Post>> TimelineAsync(int limit, string? before, CancellationToken cancellationToken);

    /// <summary>One post, or null.</summary>
    public Task<Post?> GetPostAsync(string author, string id, CancellationToken cancellationToken);

    /// <summary>Publishes a post; its ULID.</summary>
    public Task<string> CreatePostAsync(string audience, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken);

    /// <summary>Edits an own post (keeping its attachments); the edit's ULID.</summary>
    public Task<string> EditPostAsync(string id, string body, string generator, CancellationToken cancellationToken);

    /// <summary>Deletes an own post.</summary>
    public Task DeletePostAsync(string id, string generator, CancellationToken cancellationToken);

    /// <summary>The conversations.</summary>
    public Task<IReadOnlyList<Conversation>> ConversationsAsync(CancellationToken cancellationToken);

    /// <summary>A conversation's messages, newest first.</summary>
    public Task<IReadOnlyList<ChatMessage>> MessagesAsync(string friendIdentity, int limit, CancellationToken cancellationToken);

    /// <summary>Sends a chat message; its ULID.</summary>
    public Task<string> SendChatAsync(string friendIdentity, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken);

    /// <summary>The friends: names, identities and audiences (never addresses or devices).</summary>
    public Task<IReadOnlyList<Friend>> FriendsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Shows a notification from a plugin, which <paramref name="pluginName"/> names; without one it's BitBook's own, about
    /// the plugin.
    /// </summary>
    public void Notify(string pluginId, string title, string body, string? pluginName = null);

    /// <summary>What happens.</summary>
    public event EventHandler<PluginEvent>? Happened;
}
