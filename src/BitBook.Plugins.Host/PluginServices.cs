// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BitBook.Contracts;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace BitBook.Plugins.Host;

/// <summary>
/// Every call to a plugin's socket carries its one-time token (<c>bitbook-plugin-token</c>), compared in constant time;
/// and every call but Hello comes after Hello. Anything else is refused before a service sees it.
/// </summary>
/// <param name="session">The plugin this socket belongs to.</param>
public sealed class PluginTokenInterceptor(PluginSession session) : Interceptor
{
    /// <summary>The metadata entry with the token.</summary>
    public const string Header = "bitbook-plugin-token";

    /// <inheritdoc />
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        Check(context);
        return continuation(request, context);
    }

    /// <inheritdoc />
    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        Check(context);
        return continuation(requestStream, context);
    }

    /// <inheritdoc />
    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        Check(context);
        return continuation(request, responseStream, context);
    }

    /// <inheritdoc />
    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        Check(context);
        return continuation(requestStream, responseStream, context);
    }

    private void Check(ServerCallContext context)
    {
        string presented = context.RequestHeaders.GetValue(Header) ?? string.Empty;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(session.Token)))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "This socket's token is missing or wrong."));
        }

        if (!session.Greeted && !context.Method.EndsWith("/Hello", StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Say Hello first."));
        }
    }
}

/// <summary>The session: Hello, and the host's channel to the plugin.</summary>
/// <param name="session">The plugin.</param>
public sealed class SessionService(PluginSession session) : Session.SessionBase
{
    /// <inheritdoc />
    public override Task<HelloReply> Hello(HelloRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PluginId != session.Manifest.Id || request.Api != PluginApi.Version)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"This socket is {session.Manifest.Id}'s, on {PluginApi.Version}."));
        }

        session.Greeted = true;
        HelloReply reply = new() { BitbookVersion = typeof(SessionService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" };
        reply.Granted.AddRange(session.Granted.Select(g => g.ToString()));
        return Task.FromResult(reply);
    }

    /// <inheritdoc />
    public override async Task Channel(IAsyncStreamReader<PluginMessage> requestStream, IServerStreamWriter<HostMessage> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        Channel<HostMessage> outgoing = session.OpenChannel();
        using CancellationTokenSource done = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        Task reading = Task.Run(
            async () =>
            {
                try
                {
                    while (await requestStream.MoveNext(done.Token).ConfigureAwait(false))
                    {
                        PluginMessage message = requestStream.Current;
                        if (message.Result is { } result)
                        {
                            session.Answered(result);
                        }
                        else if (message.Pong is not null)
                        {
                            session.Ponged();
                        }
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or RpcException)
                {
                    // The plugin went.
                }
                finally
                {
                    await done.CancelAsync().ConfigureAwait(false);
                }
            },
            CancellationToken.None);
        try
        {
            await foreach (HostMessage message in outgoing.Reader.ReadAllAsync(done.Token).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(message, done.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The plugin or the host went.
        }
        finally
        {
            session.CloseChannel();
            await reading.ConfigureAwait(false);
        }
    }
}

/// <summary>Reading posts.</summary>
/// <param name="session">The plugin.</param>
public sealed class TimelineService(PluginSession session) : Timeline.TimelineBase
{
    /// <inheritdoc />
    public override async Task<ListPostsReply> ListPosts(ListPostsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.Audience.Length > 0 ? !MayRead(session, request.Audience) : !session.HasAny(PluginScopeKind.TimelineRead) && !session.HasAny(PluginScopeKind.PostsRead))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"{session.Manifest.Id} may not read {(request.Audience.Length > 0 ? request.Audience : "the timeline")}."));
        }

        int limit = (int)Math.Clamp(request.Limit == 0 ? 50 : request.Limit, 1, 200);
        IReadOnlyList<Post> posts = await session.Backend.TimelineAsync(limit * 4, request.Before.Length > 0 ? request.Before : null, context.CancellationToken).ConfigureAwait(false);
        ListPostsReply reply = new();
        reply.Posts.AddRange(posts.Where(p => (request.Audience.Length == 0 || p.Audience == request.Audience) && MayRead(session, p.Audience)).Take(limit).Select(p => Shown(session, p)));
        return reply;
    }

    /// <inheritdoc />
    public override async Task<Post> GetPost(GetPostRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        Post? post = await session.Backend.GetPostAsync(request.Author, request.Id, context.CancellationToken).ConfigureAwait(false);

        // Not found and not allowed look alike: a plugin learns nothing about posts it may not read.
        return post is not null && MayRead(session, post.Audience) ? Shown(session, post) : throw new RpcException(new Status(StatusCode.NotFound, "No such post."));
    }

    /// <summary>Whether the plugin may read posts of <paramref name="audience"/>.</summary>
    internal static bool MayRead(PluginSession session, string audience) => session.HasAny(PluginScopeKind.TimelineRead) || session.Has(new PluginScope(PluginScopeKind.PostsRead, audience));

    private static Post Shown(PluginSession session, Post post)
    {
        if (session.HasAny(PluginScopeKind.MediaRead))
        {
            return post;
        }

        Post without = post.Clone();
        without.Attachments.Clear();
        return without;
    }
}

/// <summary>Writing posts, and uploads for them.</summary>
/// <param name="session">The plugin.</param>
public sealed partial class PublishingService(PluginSession session) : Publishing.PublishingBase
{
    /// <summary>The largest single upload.</summary>
    public const long MaxUpload = 256L * 1024 * 1024;

    /// <summary>At most this many uploads wait to be attached.</summary>
    public const int MaxWaiting = 64;

    /// <summary>How long an upload waits to be attached.</summary>
    public static readonly TimeSpan UploadLifetime = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public override async Task<CreatePostReply> CreatePost(CreatePostRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        string audience = request.Audience.Length == 0 ? "main" : request.Audience;
        session.Require(new PluginScope(PluginScopeKind.PostsWrite, audience));
        IReadOnlyList<string> files = Staged(request.Media);
        session.CountPost();
        string id = await session.Backend.CreatePostAsync(audience, request.Body, files, session.Generator, context.CancellationToken).ConfigureAwait(false);
        session.Log.Write(session.Manifest.Id, $"posted {id} to {audience} with {files.Count} attachments");
        Release(request.Media);
        return new CreatePostReply { Id = id };
    }

    /// <inheritdoc />
    public override async Task<EditPostReply> EditPost(EditPostRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        Post post = await OwnPostAsync(request.Id, context.CancellationToken).ConfigureAwait(false);
        session.CountPost();
        string id = await session.Backend.EditPostAsync(request.Id, request.Body, session.Generator, context.CancellationToken).ConfigureAwait(false);
        session.Log.Write(session.Manifest.Id, $"edited {post.Id}");
        return new EditPostReply { Id = id };
    }

    /// <inheritdoc />
    public override async Task<DeletePostReply> DeletePost(DeletePostRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        Post post = await OwnPostAsync(request.Id, context.CancellationToken).ConfigureAwait(false);
        await session.Backend.DeletePostAsync(request.Id, session.Generator, context.CancellationToken).ConfigureAwait(false);
        session.Log.Write(session.Manifest.Id, $"deleted {post.Id}");
        return new DeletePostReply();
    }

    /// <inheritdoc />
    public override async Task<MediaHandle> UploadMedia(IAsyncStreamReader<MediaChunk> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        session.RequireAny(PluginScopeKind.MediaWrite);
        MakeRoom();
        string handle = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string? path = null;
        long size = 0;
        try
        {
            FileStream? file = null;
            try
            {
                while (await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
                {
                    MediaChunk chunk = requestStream.Current;
                    if (file is null)
                    {
                        if (!FileName().IsMatch(chunk.Name))
                        {
                            throw new RpcException(new Status(StatusCode.InvalidArgument, "The first chunk names the file: letters, digits, '.', '-' and '_', not starting with '.'."));
                        }

                        string directory = Path.Combine(session.StagingDirectory, handle);
                        Directory.CreateDirectory(directory);
                        path = Path.Combine(directory, chunk.Name);
                        file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    }

                    size += chunk.Data.Length;
                    if (size > MaxUpload)
                    {
                        throw new RpcException(new Status(StatusCode.InvalidArgument, $"A file is at most {MaxUpload / 1024 / 1024} MiB."));
                    }

                    session.CountMedia(chunk.Data.Length);
                    chunk.Data.WriteTo(file);
                }
            }
            finally
            {
                if (file is not null)
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
            }

            return path is null || size == 0 ? throw new RpcException(new Status(StatusCode.InvalidArgument, "The upload was empty.")) : new MediaHandle { Handle = handle, Size = (ulong)size };
        }
        catch
        {
            Release([handle]);
            throw;
        }
    }

    /// <summary>Drops uploads that were never attached, and refuses more while too many wait.</summary>
    private void MakeRoom()
    {
        if (!Directory.Exists(session.StagingDirectory))
        {
            return;
        }

        int waiting = 0;
        foreach (DirectoryInfo upload in new DirectoryInfo(session.StagingDirectory).EnumerateDirectories())
        {
            if (DateTime.UtcNow - upload.LastWriteTimeUtc > UploadLifetime)
            {
                PatientFile.DeleteDirectory(upload.FullName);
            }
            else
            {
                waiting++;
            }
        }

        if (waiting >= MaxWaiting)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, $"{MaxWaiting} uploads are waiting: attach them to posts first."));
        }
    }

    /// <summary>The files behind upload handles (each one this plugin uploaded).</summary>
    internal IReadOnlyList<string> Staged(IEnumerable<string> handles)
    {
        List<string> files = [];
        foreach (string handle in handles)
        {
            session.RequireAny(PluginScopeKind.MediaWrite);
            string directory = Path.Combine(session.StagingDirectory, handle);
            if (!Handle().IsMatch(handle) || !Directory.Exists(directory) || Directory.GetFiles(directory) is not [string file])
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"{handle} isn't one of this plugin's uploads."));
            }

            files.Add(file);
        }

        return files;
    }

    /// <summary>Drops uploads once attached (the daemon copied them) or abandoned.</summary>
    internal void Release(IEnumerable<string> handles)
    {
        foreach (string directory in handles.Where(h => Handle().IsMatch(h)).Select(h => Path.Combine(session.StagingDirectory, h)).Where(Directory.Exists))
        {
            PatientFile.DeleteDirectory(directory);
        }
    }

    private async Task<Post> OwnPostAsync(string id, CancellationToken cancellationToken)
    {
        Post? post = await session.Backend.GetPostAsync(session.Backend.Identity, id, cancellationToken).ConfigureAwait(false);
        if (post is null || !post.Generator.StartsWith(session.Manifest.Id + "/", StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"{session.Manifest.Id} may edit and delete only the posts it created."));
        }

        session.Require(new PluginScope(PluginScopeKind.PostsWrite, post.Audience));
        return post;
    }

    [GeneratedRegex("^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex Handle();
}

/// <summary>Chats.</summary>
/// <param name="session">The plugin.</param>
/// <param name="publishing">For uploads attached to messages.</param>
public sealed class ChatsService(PluginSession session, PublishingService publishing) : Chats.ChatsBase
{
    /// <inheritdoc />
    public override async Task<ListConversationsReply> ListConversations(ListConversationsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        session.RequireAny(PluginScopeKind.ChatsRead);
        ListConversationsReply reply = new();
        reply.Conversations.AddRange(await session.Backend.ConversationsAsync(context.CancellationToken).ConfigureAwait(false));
        return reply;
    }

    /// <inheritdoc />
    public override async Task<ListMessagesReply> ListMessages(ListMessagesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        session.RequireAny(PluginScopeKind.ChatsRead);
        ListMessagesReply reply = new();
        reply.Messages.AddRange(await session.Backend.MessagesAsync(request.Friend, (int)Math.Clamp(request.Limit == 0 ? 50 : request.Limit, 1, 200), context.CancellationToken).ConfigureAwait(false));
        return reply;
    }

    /// <inheritdoc />
    public override async Task<SendMessageReply> SendMessage(SendMessageRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        session.RequireAny(PluginScopeKind.ChatsWrite);
        IReadOnlyList<string> files = publishing.Staged(request.Media);
        session.CountChat();
        string id = await session.Backend.SendChatAsync(request.Friend, request.Body, files, session.Generator, context.CancellationToken).ConfigureAwait(false);
        session.Log.Write(session.Manifest.Id, $"sent message {id}");
        publishing.Release(request.Media);
        return new SendMessageReply { Id = id };
    }
}

/// <summary>Friends.</summary>
/// <param name="session">The plugin.</param>
public sealed class FriendsService(PluginSession session) : Friends.FriendsBase
{
    /// <inheritdoc />
    public override async Task<ListFriendsReply> ListFriends(ListFriendsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        session.RequireAny(PluginScopeKind.FriendsRead);
        ListFriendsReply reply = new();
        reply.Friends.AddRange(await session.Backend.FriendsAsync(context.CancellationToken).ConfigureAwait(false));
        return reply;
    }
}

/// <summary>Events, filtered to what the plugin may know.</summary>
/// <param name="session">The plugin.</param>
public sealed class EventsService(PluginSession session) : Events.EventsBase
{
    /// <inheritdoc />
    public override async Task Subscribe(SubscribeRequest request, IServerStreamWriter<Event> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        HashSet<string> wanted = [.. request.Kinds];
        Channel<Event> events = System.Threading.Channels.Channel.CreateBounded<Event>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        void OnEvent(object? sender, PluginEvent e)
        {
            if ((wanted.Count == 0 || wanted.Contains(e.Kind)) && MayKnow(e))
            {
                events.Writer.TryWrite(new Event { Kind = e.Kind, Identity = e.Identity, Audience = e.Audience });
            }
        }

        session.Backend.Happened += OnEvent;
        try
        {
            await foreach (Event e in events.Reader.ReadAllAsync(context.CancellationToken).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(e, context.CancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Unsubscribed.
        }
        finally
        {
            session.Backend.Happened -= OnEvent;
        }
    }

    private bool MayKnow(PluginEvent e) => e.Kind switch
    {
        "post.received" => TimelineService.MayRead(session, e.Audience),
        "chat.received" => session.HasAny(PluginScopeKind.ChatsRead),
        "friend.accepted" => session.HasAny(PluginScopeKind.FriendsRead),
        _ => true,
    };
}

/// <summary>Notifications.</summary>
/// <param name="session">The plugin.</param>
public sealed class NotificationsService(PluginSession session) : Notifications.NotificationsBase
{
    /// <inheritdoc />
    public override Task<NotifyReply> Notify(NotifyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        session.RequireAny(PluginScopeKind.Notifications);
        if (request.Title.Length is 0 or > 100 || request.Body.Length > 500)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A notification has a title of up to 100 characters and a body of up to 500."));
        }

        session.CountNotification();
        session.Backend.Notify(session.Manifest.Id, request.Title, request.Body, session.Manifest.Name);
        session.Log.Write(session.Manifest.Id, $"notified: {request.Title}");
        return Task.FromResult(new NotifyReply());
    }
}

/// <summary>Declarative UI.</summary>
/// <param name="session">The plugin.</param>
public sealed class UiService(PluginSession session) : Ui.UiBase
{
    /// <inheritdoc />
    public override Task<SetContributionReply> SetContribution(Contribution request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        session.RequireAny(PluginScopeKind.UiContribute);
        if (session.Manifest.Contributions.All(c => c.Id != request.Id))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"{request.Id} isn't one of the contributions plugin.toml declares."));
        }

        if (!UiTree.TryParse(request.Tree, out _, out string? error))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"The UI tree is refused: {error}"));
        }

        session.SetContribution(request.Id, request.Tree);
        return Task.FromResult(new SetContributionReply());
    }
}
