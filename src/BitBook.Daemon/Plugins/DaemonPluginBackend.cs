// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Records;
using BitBook.Daemon.Publishing;
using BitBook.Plugins.Host;
using Grpc.Core;
using PluginApi = BitBook.Contracts.Plugin.V1;

namespace BitBook.Daemon.Plugins;

/// <summary>
/// What the daemon does for plugins (TODO 4.14): <see cref="DaemonCore"/>'s own calls, so a plugin's post is signed by
/// this device and written through the single writer exactly like the user's, marked with its <c>generator</c>
/// (SPEC §6.1). The host checked permissions, ownership and limits before any call reaches here; what the core refuses
/// goes back to the plugin as a gRPC error.
/// </summary>
/// <param name="core">The daemon.</param>
public sealed class DaemonPluginBackend(DaemonCore core) : IPluginBackend
{
    /// <inheritdoc />
    public bool IsRunning => core.GetStatus().State == DaemonState.Running;

    /// <inheritdoc />
    public string Identity => core.GetStatus().Identity;

    /// <inheritdoc />
    public event EventHandler<PluginEvent>? Happened;

    /// <inheritdoc />
    public Task<IReadOnlyList<PluginApi.Post>> TimelineAsync(int limit, string? before, CancellationToken cancellationToken)
    {
        return Mapped<IReadOnlyList<PluginApi.Post>>(async () =>
            [.. (await core.TimelineAsync(limit, before ?? string.Empty, cancellationToken).ConfigureAwait(false)).Posts.Where(p => p.Kind == "post").Select(ToPost)]);
    }

    /// <inheritdoc />
    public async Task<PluginApi.Post?> GetPostAsync(string author, string id, CancellationToken cancellationToken)
    {
        return await RecordAsync(author, id, cancellationToken).ConfigureAwait(false) is { Kind: "post" } post ? ToPost(post) : null;
    }

    /// <inheritdoc />
    public Task<string> CreatePostAsync(string audience, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken)
    {
        return Mapped(async () => (await core.CreatePostAsync(audience, body, files, cancellationToken, generator).ConfigureAwait(false)).Id.ToString());
    }

    /// <inheritdoc />
    public Task<string> EditPostAsync(string id, string body, string generator, CancellationToken cancellationToken)
    {
        return Mapped(async () =>
        {
            // A plugin edits text only: the attachments stay.
            TimelinePost post = await RecordAsync(Identity, id, cancellationToken).ConfigureAwait(false) ?? throw new DaemonRefusedException(DaemonRefusal.NotFound, "No such post.");
            PublishedPost edited = await core.EditAsync(ParseId(id), body, [.. post.AttachmentList.Select(a => a.Path)], [], cancellationToken, generator).ConfigureAwait(false);
            return edited.Id.ToString();
        });
    }

    /// <inheritdoc />
    public Task DeletePostAsync(string id, string generator, CancellationToken cancellationToken)
    {
        return Mapped(async () => (await core.DeleteAsync(ParseId(id), cancellationToken, generator).ConfigureAwait(false)).Id.ToString());
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PluginApi.Conversation>> ConversationsAsync(CancellationToken cancellationToken)
    {
        return Mapped<IReadOnlyList<PluginApi.Conversation>>(async () =>
        {
            string inbox = $"chat-{Identity}";
            UnreadResponse unread = await core.UnreadAsync(cancellationToken).ConfigureAwait(false);
            FriendList friends = await core.ListFriendsAsync(cancellationToken).ConfigureAwait(false);
            return [.. friends.Friends.Select(f => new PluginApi.Conversation
            {
                Friend = f.Identity,
                Name = f.Name,
                Unread = unread.Feeds.FirstOrDefault(u => u.FeedOwner == f.Identity && u.Feed == inbox)?.Unread ?? 0,
            })];
        });
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PluginApi.ChatMessage>> MessagesAsync(string friendIdentity, int limit, CancellationToken cancellationToken)
    {
        return Mapped<IReadOnlyList<PluginApi.ChatMessage>>(async () =>
            [.. (await core.ChatAsync(ParseIdentity(friendIdentity), limit, string.Empty, cancellationToken).ConfigureAwait(false)).Messages
                .Select(m => new PluginApi.ChatMessage { Author = m.Author, Id = m.Id, Body = m.Body, Generator = m.Generator })]);
    }

    /// <inheritdoc />
    public Task<string> SendChatAsync(string friendIdentity, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken)
    {
        return Mapped(async () => (await core.SendChatAsync(ParseIdentity(friendIdentity), body, files, cancellationToken, generator).ConfigureAwait(false)).Id.ToString());
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PluginApi.Friend>> FriendsAsync(CancellationToken cancellationToken)
    {
        // Names, identities and audiences only: never addresses, relays or devices.
        return Mapped<IReadOnlyList<PluginApi.Friend>>(async () =>
            [.. (await core.ListFriendsAsync(cancellationToken).ConfigureAwait(false)).Friends.Select(f => new PluginApi.Friend { Identity = f.Identity, Name = f.Name, Audiences = { f.Audiences } })]);
    }

    /// <inheritdoc />
    public void Notify(string pluginId, string title, string body, string? pluginName = null)
    {
        core.Announce(new DaemonEvent { PluginNotification = new PluginNotification { PluginId = pluginId, Title = title, Body = body, PluginName = pluginName ?? string.Empty } });
    }

    /// <summary>
    /// Turns a daemon event into what plugins may hear of: a friend's post feed changed (post.received, and
    /// sync.completed), a chat arrived (chat.received), a friend accepted (friend.accepted). Own feeds never count.
    /// </summary>
    internal void Observe(DaemonEvent item)
    {
        string self = Identity;
        if (item.FeedUpdated is { } updated && updated.Owner != self)
        {
            if (updated.Feed == "main" || updated.Feed.StartsWith("aud-", StringComparison.Ordinal))
            {
                Happened?.Invoke(this, new PluginEvent("post.received", updated.Owner, updated.Feed));
                Happened?.Invoke(this, new PluginEvent("sync.completed", updated.Owner, string.Empty));
            }
            else if (updated.Feed == $"chat-{self}")
            {
                Happened?.Invoke(this, new PluginEvent("chat.received", updated.Owner, string.Empty));
            }
        }
        else if (item.Friend is { State: FriendState.Accepted } friend)
        {
            Happened?.Invoke(this, new PluginEvent("friend.accepted", friend.Identity, string.Empty));
        }
    }

    private static PluginApi.Post ToPost(TimelinePost post)
    {
        return new PluginApi.Post
        {
            Author = post.Author,
            AuthorName = post.AuthorName,
            Id = post.Id,
            Audience = post.Feed,
            Body = post.Body,
            Edited = post.Edited,
            Generator = post.Generator,
            Comments = post.Comments,
            Reactions = post.Reactions,
            Attachments = { post.AttachmentList.Select(a => new PluginApi.Attachment { Path = a.Path, Mime = a.Mime, Size = a.Size }) },
        };
    }

    private async Task<TimelinePost?> RecordAsync(string author, string id, CancellationToken cancellationToken)
    {
        if (!IdentityKey.TryParse(author, out IdentityKey identity) || !Ulid.TryParse(id, out Ulid ulid))
        {
            return null;
        }

        try
        {
            return await core.GetRecordAsync(new RecordTarget(identity, ulid), cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonRefusedException e) when (e.Kind == DaemonRefusal.NotFound)
        {
            return null;
        }
        catch (DaemonRefusedException e)
        {
            throw ToRpc(e);
        }
    }

    private static Ulid ParseId(string id)
    {
        return Ulid.TryParse(id, out Ulid ulid) ? ulid : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "id must be a ULID.");
    }

    private static IdentityKey ParseIdentity(string text)
    {
        return IdentityKey.TryParse(text, out IdentityKey identity) ? identity : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That isn't an identity (bb1…).");
    }

    private static async Task<T> Mapped<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (DaemonRefusedException e)
        {
            throw ToRpc(e);
        }
    }

    private static RpcException ToRpc(DaemonRefusedException e) => new(new Grpc.Core.Status(DaemonGrpcService.CodeOf(e.Kind), e.Message));
}
