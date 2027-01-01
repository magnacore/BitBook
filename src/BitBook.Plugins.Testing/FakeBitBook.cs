// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Contracts.Plugin.V1;
using BitBook.Core.Encodings;
using BitBook.Plugins.Host;
using Grpc.Core;

namespace BitBook.Plugins.Testing;

/// <summary>A notification a plugin showed.</summary>
/// <param name="PluginId">Whose.</param>
/// <param name="Title">Its title.</param>
/// <param name="Body">Its text.</param>
/// <param name="PluginName">The plugin's name when it's the plugin speaking; null when it's BitBook, about the plugin.</param>
public sealed record ShownNotification(string PluginId, string Title, string Body, string? PluginName = null);

/// <summary>A file a plugin attached, as the daemon would have copied it.</summary>
/// <param name="RecordId">The post or message.</param>
/// <param name="Name">The file's name.</param>
/// <param name="Bytes">Its content.</param>
public sealed record AttachedFile(string RecordId, string Name, byte[] Bytes);

/// <summary>
/// An in-memory BitBook for plugin tests: a user, their friends, posts and chats, behind the same interface the daemon
/// gives the plugin host. Seed it, run the plugin with <see cref="PluginTestHost"/>, then look at what the plugin did.
/// It stands in for the daemon only: the host in front of it checks permissions and limits exactly as in BitBook.
/// </summary>
public sealed class FakeBitBook : IPluginBackend
{
    private readonly Lock _gate = new();
    private readonly List<Post> _posts = [];
    private readonly Dictionary<string, List<ChatMessage>> _chats = new(StringComparer.Ordinal);
    private readonly List<Friend> _friends = [];
    private readonly ConcurrentQueue<ShownNotification> _notifications = new();
    private readonly ConcurrentQueue<AttachedFile> _attachments = new();
    private readonly TimeProvider _clock;

    /// <summary>Creates it for the user <paramref name="identity"/>.</summary>
    public FakeBitBook(string identity = "bb1testuser", TimeProvider? clock = null)
    {
        Identity = identity;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsRunning => true;

    /// <inheritdoc />
    public string Identity { get; }

    /// <summary>Every post, newest first.</summary>
    public IReadOnlyList<Post> Posts
    {
        get
        {
            lock (_gate)
            {
                return [.. _posts];
            }
        }
    }

    /// <summary>The notifications plugins showed, in order.</summary>
    public IReadOnlyList<ShownNotification> Notifications => [.. _notifications];

    /// <summary>The files plugins attached, in order.</summary>
    public IReadOnlyList<AttachedFile> Attachments => [.. _attachments];

    /// <inheritdoc />
    public event EventHandler<PluginEvent>? Happened;

    /// <summary>Whether a plugin subscribed to events (wait for it before raising one: it subscribes after it starts).</summary>
    public bool HasSubscribers => Happened is not null;

    /// <summary>Adds a friend.</summary>
    public FakeBitBook WithFriend(string identity, string name, params string[] audiences)
    {
        lock (_gate)
        {
            _friends.Add(new Friend { Identity = identity, Name = name, Audiences = { audiences.Length == 0 ? ["main"] : audiences } });
        }

        return this;
    }

    /// <summary>Adds a post (by the user, or by a friend) and returns it.</summary>
    public Post AddPost(string author, string body, string audience = "main", string generator = "")
    {
        Post post = new() { Author = author, Id = NewId(), Audience = audience, Body = body, Generator = generator };
        lock (_gate)
        {
            _posts.Insert(0, post);
        }

        return post;
    }

    /// <summary>A friend's chat message arrives (and raises chat.received).</summary>
    public ChatMessage Receive(string friendIdentity, string body)
    {
        ChatMessage message = new() { Author = friendIdentity, Id = NewId(), Body = body };
        lock (_gate)
        {
            Conversation(friendIdentity).Insert(0, message);
        }

        Raise(new PluginEvent("chat.received", friendIdentity, string.Empty));
        return message;
    }

    /// <summary>The messages of a conversation, newest first.</summary>
    public IReadOnlyList<ChatMessage> Chat(string friendIdentity)
    {
        lock (_gate)
        {
            return [.. Conversation(friendIdentity)];
        }
    }

    /// <summary>Raises an event, as the daemon would.</summary>
    public void Raise(PluginEvent happened) => Happened?.Invoke(this, happened);

    /// <inheritdoc />
    public Task<IReadOnlyList<Post>> TimelineAsync(int limit, string? before, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IEnumerable<Post> posts = _posts;
            if (before is not null)
            {
                posts = posts.Where(p => string.CompareOrdinal(p.Id, before) < 0);
            }

            return Task.FromResult<IReadOnlyList<Post>>([.. posts.Take(limit).Select(p => p.Clone())]);
        }
    }

    /// <inheritdoc />
    public Task<Post?> GetPostAsync(string author, string id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_posts.FirstOrDefault(p => p.Author == author && p.Id == id)?.Clone());
        }
    }

    /// <inheritdoc />
    public Task<string> CreatePostAsync(string audience, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        Post post = AddPost(Identity, body, audience, generator);
        Attach(post.Id, files);
        lock (_gate)
        {
            post.Attachments.AddRange(files.Select(f => new Attachment { Path = $"media/{post.Id}/{Path.GetFileName(f)}", Size = (ulong)new FileInfo(f).Length }));
        }

        return Task.FromResult(post.Id);
    }

    /// <inheritdoc />
    public Task<string> EditPostAsync(string id, string body, string generator, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Post post = _posts.FirstOrDefault(p => p.Author == Identity && p.Id == id) ?? throw new RpcException(new Status(StatusCode.NotFound, "No such post."));
            post.Body = body;
            post.Edited = true;
            post.Generator = generator;
        }

        return Task.FromResult(NewId());
    }

    /// <inheritdoc />
    public Task DeletePostAsync(string id, string generator, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _posts.RemoveAll(p => p.Author == Identity && p.Id == id);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Conversation>> ConversationsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Conversation>>([.. _friends.Select(f => new Conversation { Friend = f.Identity, Name = f.Name })]);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ChatMessage>> MessagesAsync(string friendIdentity, int limit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ChatMessage>>([.. Conversation(friendIdentity).Take(limit).Select(m => m.Clone())]);
        }
    }

    /// <inheritdoc />
    public Task<string> SendChatAsync(string friendIdentity, string body, IReadOnlyList<string> files, string generator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ChatMessage message = new() { Author = Identity, Id = NewId(), Body = body, Generator = generator };
        lock (_gate)
        {
            if (_friends.All(f => f.Identity != friendIdentity))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Messages go to friends only."));
            }

            Conversation(friendIdentity).Insert(0, message);
        }

        Attach(message.Id, files);
        return Task.FromResult(message.Id);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Friend>> FriendsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Friend>>([.. _friends.Select(f => f.Clone())]);
        }
    }

    /// <inheritdoc />
    public void Notify(string pluginId, string title, string body, string? pluginName = null) => _notifications.Enqueue(new ShownNotification(pluginId, title, body, pluginName));

    private List<ChatMessage> Conversation(string friendIdentity)
    {
        if (!_chats.TryGetValue(friendIdentity, out List<ChatMessage>? messages))
        {
            messages = [];
            _chats[friendIdentity] = messages;
        }

        return messages;
    }

    private void Attach(string recordId, IReadOnlyList<string> files)
    {
        // The daemon copies attachments before the host drops the uploads; so does this.
        foreach (string file in files)
        {
            _attachments.Enqueue(new AttachedFile(recordId, Path.GetFileName(file), File.ReadAllBytes(file)));
        }
    }

    private string NewId() => Ulid.New(_clock.GetUtcNow()).ToString();
}
