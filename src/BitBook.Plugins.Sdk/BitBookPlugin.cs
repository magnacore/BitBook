// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;

namespace BitBook.Plugins.Sdk;

/// <summary>A command or UI action the user triggered.</summary>
/// <param name="Command">Its id.</param>
/// <param name="Args">The action's arguments.</param>
/// <param name="Fields">The contribution's field values, by id.</param>
/// <param name="PostAuthor">For a post action: the post's author.</param>
/// <param name="PostId">For a post action: the post.</param>
public sealed record PluginCall(string Command, IReadOnlyDictionary<string, string> Args, IReadOnlyDictionary<string, string> Fields, string? PostAuthor, string? PostId);

/// <summary>What a command did, in plain words for the user.</summary>
/// <param name="Ok">Whether it worked.</param>
/// <param name="Message">What to tell the user.</param>
public sealed record PluginResult(bool Ok, string Message)
{
    /// <summary>It worked.</summary>
    public static PluginResult Done(string message = "") => new(true, message);

    /// <summary>It didn't.</summary>
    public static PluginResult Failed(string message) => new(false, message);
}

/// <summary>
/// What a plugin talks to (docs/design/plugin-api.md §5): typed clients for each service (every call carries the
/// plugin's token), what the user granted, and the plugin's own data directory, the only place it may write.
/// </summary>
public sealed class PluginContext
{
    internal PluginContext(CallInvoker invoker, PluginManifest manifest, IReadOnlyList<string> granted, string dataDirectory)
    {
        Manifest = manifest;
        Granted = granted;
        DataDirectory = dataDirectory;
        Session = new Session.SessionClient(invoker);
        Timeline = new Timeline.TimelineClient(invoker);
        Publishing = new Publishing.PublishingClient(invoker);
        Chats = new Chats.ChatsClient(invoker);
        Friends = new Friends.FriendsClient(invoker);
        Events = new Events.EventsClient(invoker);
        Notifications = new Notifications.NotificationsClient(invoker);
        Ui = new Contracts.Plugin.V1.Ui.UiClient(invoker);
    }

    /// <summary>The plugin's manifest.</summary>
    public PluginManifest Manifest { get; }

    /// <summary>What the user granted (<c>posts.write:main</c>…).</summary>
    public IReadOnlyList<string> Granted { get; }

    /// <summary>Where the plugin may keep data.</summary>
    public string DataDirectory { get; }

    /// <summary>The session.</summary>
    public Session.SessionClient Session { get; }

    /// <summary>Posts (timeline.read, posts.read).</summary>
    public Timeline.TimelineClient Timeline { get; }

    /// <summary>Writing (posts.write, media.write).</summary>
    public Publishing.PublishingClient Publishing { get; }

    /// <summary>Chats (chats.read, chats.write).</summary>
    public Chats.ChatsClient Chats { get; }

    /// <summary>Friends (friends.read).</summary>
    public Friends.FriendsClient Friends { get; }

    /// <summary>Events.</summary>
    public Events.EventsClient Events { get; }

    /// <summary>Notifications (notifications).</summary>
    public Notifications.NotificationsClient Notifications { get; }

    /// <summary>Declarative UI (ui.contribute).</summary>
    public Contracts.Plugin.V1.Ui.UiClient Ui { get; }

    /// <summary>Whether <paramref name="scope"/> was granted.</summary>
    public bool Has(string scope) => Granted.Contains(scope);

    /// <summary>Shows <paramref name="tree"/> as the contribution <paramref name="id"/>.</summary>
    public async Task ShowAsync(string id, UiElement tree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tree);
        await Ui.SetContributionAsync(new Contribution { Id = id, Tree = tree.ToJson() }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A BitBook plugin (docs/design/plugin-api.md §9). Derive from it and start it from <c>Main</c> with
/// <c>return await BitBookPlugin.RunAsync(args, new MyPlugin());</c>: it connects to the socket the host named, with the
/// token from stdin, says Hello, then runs <see cref="StartAsync"/> and answers commands until the host shuts it down.
/// </summary>
public abstract class BitBookPlugin
{
    private readonly Dictionary<string, Func<PluginCall, CancellationToken, Task<PluginResult>>> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<Event, CancellationToken, Task>> _events = new(StringComparer.Ordinal);

    /// <summary>The connection, once started.</summary>
    protected PluginContext Context { get; private set; } = null!;

    /// <summary>Cancelled when the plugin stops: background work started in <see cref="StartAsync"/> ends with it.</summary>
    protected CancellationToken Stopping { get; private set; }

    /// <summary>
    /// Registers what a command (from <c>[[commands]]</c>) or a UI action does; <see cref="OnCommandAsync"/> calls it.
    /// Register in the constructor or in <see cref="StartAsync"/>.
    /// </summary>
    protected void Command(string id, Func<PluginCall, CancellationToken, Task<PluginResult>> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        _commands[id] = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary>
    /// Registers what to do when <paramref name="kind"/> happens (post.received, chat.received, friend.accepted,
    /// sync.completed). The host sends only the kinds the plugin's permissions cover. Register in the constructor or in
    /// <see cref="StartAsync"/>; the subscription starts after it.
    /// </summary>
    protected void On(string kind, Func<Event, CancellationToken, Task> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        _events[kind] = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary>Runs <paramref name="plugin"/> until the host stops it. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, BitBookPlugin plugin, TextReader? input = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(plugin);
        string? socket = Arg(args, "--bitbook-socket");
        string data = Arg(args, "--bitbook-data") ?? AppContext.BaseDirectory;
        string? token = await (input ?? Console.In).ReadLineAsync(cancellationToken).ConfigureAwait(false);
        string manifestPath = Path.Combine(AppContext.BaseDirectory, "..", "plugin.toml");
        if (socket is null || string.IsNullOrEmpty(token) || !File.Exists(manifestPath)
            || !PluginManifest.TryParse(await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false), out PluginManifest? manifest, out _))
        {
            await Console.Error.WriteLineAsync("A BitBook plugin is started by BitBook: it needs --bitbook-socket, its token on stdin, and its plugin.toml.").ConfigureAwait(false);
            return 2;
        }

        return await plugin.RunAsync(socket, token.Trim(), manifest, data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs against a socket and token directly (tests, and <see cref="RunAsync(string[], BitBookPlugin, TextReader?, CancellationToken)"/>).</summary>
    public async Task<int> RunAsync(string socket, string token, PluginManifest manifest, string dataDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        using GrpcChannel channel = DaemonChannel.Create(socket);
        CallInvoker invoker = channel.Intercept(metadata =>
        {
            metadata.Add("bitbook-plugin-token", token);
            return metadata;
        });
        Session.SessionClient session = new(invoker);
        HelloReply hello = await session.HelloAsync(new HelloRequest { PluginId = manifest.Id, Api = PluginApi.Version }, cancellationToken: cancellationToken).ConfigureAwait(false);
        Context = new PluginContext(invoker, manifest, [.. hello.Granted], dataDirectory);
        using AsyncDuplexStreamingCall<PluginMessage, HostMessage> calls = session.Channel(cancellationToken: cancellationToken);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Stopping = stopping.Token;
        try
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode is not (StatusCode.Cancelled or StatusCode.Unavailable))
        {
            // A refusal while starting (a permission taken back, a limit) must not make the plugin crash at every start
            // until the host turns it off: it runs on, without what was refused.
            await Console.Error.WriteLineAsync($"Starting: {e.Status.Detail}").ConfigureAwait(false);
        }

        Task events = _events.Count > 0 ? Task.Run(() => FollowEventsAsync(stopping.Token), CancellationToken.None) : Task.CompletedTask;
        try
        {
            while (await calls.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
            {
                HostMessage message = calls.ResponseStream.Current;
                if (message.Shutdown is not null)
                {
                    break;
                }

                if (message.Ping is { } ping)
                {
                    await calls.RequestStream.WriteAsync(new PluginMessage { Pong = new Pong { Nonce = ping.Nonce } }, cancellationToken).ConfigureAwait(false);
                }
                else if (message.Invoke is { } invoke)
                {
                    PluginResult result;
                    try
                    {
                        result = await OnCommandAsync(new PluginCall(invoke.Command, invoke.Args, invoke.Fields, invoke.PostAuthor.Length > 0 ? invoke.PostAuthor : null, invoke.PostId.Length > 0 ? invoke.PostId : null), cancellationToken).ConfigureAwait(false);
                    }
                    catch (RpcException e)
                    {
                        result = PluginResult.Failed(e.Status.Detail);
                    }

                    await calls.RequestStream.WriteAsync(new PluginMessage { Result = new InvokeResult { CallId = invoke.CallId, Ok = result.Ok, Message = result.Message } }, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.Cancelled or StatusCode.Unavailable)
        {
            // The host went.
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await events.ConfigureAwait(false);
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>After Hello: set up UI, subscribe to events.</summary>
    protected virtual Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>A command or UI action: by default, the handler registered with <see cref="Command"/>.</summary>
    protected virtual Task<PluginResult> OnCommandAsync(PluginCall request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _commands.TryGetValue(request.Command, out Func<PluginCall, CancellationToken, Task<PluginResult>>? handler)
            ? handler(request, cancellationToken)
            : Task.FromResult(PluginResult.Failed($"{request.Command} isn't a command of this plugin."));
    }

    /// <summary>Before the plugin exits.</summary>
    protected virtual Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task FollowEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            SubscribeRequest request = new() { Kinds = { _events.Keys } };
            using AsyncServerStreamingCall<Event> stream = Context.Events.Subscribe(request, cancellationToken: cancellationToken);
            await foreach (Event item in stream.ResponseStream.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_events.TryGetValue(item.Kind, out Func<Event, CancellationToken, Task>? handler))
                {
                    try
                    {
                        await handler(item, cancellationToken).ConfigureAwait(false);
                    }
                    catch (RpcException e) when (e.StatusCode is not (StatusCode.Cancelled or StatusCode.Unavailable))
                    {
                        // A refused call in a handler (a limit, a permission) doesn't end the subscription.
                        await Console.Error.WriteLineAsync($"{item.Kind}: {e.Status.Detail}").ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException || (e is RpcException r && r.StatusCode is StatusCode.Cancelled or StatusCode.Unavailable))
        {
            // Stopped, or the host went.
        }
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
