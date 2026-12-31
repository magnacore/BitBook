// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using BitBook.Plugins.Host;
using BitBook.Plugins.Sdk;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;

namespace BitBook.Plugins.Testing;

/// <summary>
/// Runs a plugin in this process against BitBook's real plugin host: its own socket, token, Hello, permission checks,
/// rate limits and UI validation, over a <see cref="FakeBitBook"/> instead of a daemon. A test starts it with the
/// permissions the user would grant, invokes commands as the GUI would, and checks what the plugin did.
/// <code>
/// await using PluginTestHost host = await PluginTestHost.StartAsync(new MyPlugin(), manifest, ["posts.write:main"]);
/// InvokeResult result = await host.InvokeAsync("post-hello");
/// Assert.Single(host.Backend.Posts);
/// </code>
/// </summary>
public sealed class PluginTestHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly List<GrpcChannel> _channels = [];
    private readonly WebApplication _server;
    private readonly Task<int> _run;
    private readonly string _work;
    private readonly bool _ownsWork;

    private PluginTestHost(PluginSession session, FakeBitBook backend, WebApplication server, Task<int> run, string socket, string work, bool ownsWork, CancellationTokenSource stop)
    {
        Session = session;
        Backend = backend;
        _server = server;
        _run = run;
        Socket = socket;
        _work = work;
        _ownsWork = ownsWork;
        _stop = stop;
    }

    /// <summary>The host's view of the plugin: its grants, its contributions, its token.</summary>
    public PluginSession Session { get; }

    /// <summary>The in-memory BitBook.</summary>
    public FakeBitBook Backend { get; }

    /// <summary>The plugin's socket.</summary>
    public string Socket { get; }

    /// <summary>The plugin's data directory.</summary>
    public string DataDirectory => Path.Combine(_work, "data");

    /// <summary>
    /// Starts <paramref name="plugin"/> with <paramref name="grants"/> (each one its manifest asks for) and waits until
    /// it's connected. <paramref name="workDirectory"/> holds its socket, data and log (default: a new temporary
    /// directory, deleted at the end); keep it short, since socket paths are limited to about 100 bytes.
    /// </summary>
    /// <exception cref="ArgumentException">A grant the manifest doesn't ask for.</exception>
    /// <exception cref="InvalidOperationException">The plugin stopped or didn't connect within 30 seconds.</exception>
    public static async Task<PluginTestHost> StartAsync(
        BitBookPlugin plugin, PluginManifest manifest, IEnumerable<string> grants, FakeBitBook? backend = null, string? workDirectory = null, TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grants);
        List<PluginScope> granted = [];
        foreach (string grant in grants)
        {
            granted.Add(PluginScope.TryParse(grant, out PluginScope? scope) && manifest.Permissions.Contains(scope)
                ? scope
                : throw new ArgumentException($"{grant} isn't a permission {manifest.Id} asks for.", nameof(grants)));
        }

        bool ownsWork = workDirectory is null;
        string work = workDirectory ?? Path.Combine(Path.GetTempPath(), $"bbp-{Guid.NewGuid():N}"[..12]);
        Directory.CreateDirectory(Path.Combine(work, "data"));
        clock ??= TimeProvider.System;
        backend ??= new FakeBitBook(clock: clock);
        PluginSession session = new(manifest, granted, backend, Path.Combine(work, "staging"), new PluginLog(Path.Combine(work, "plugins.log"), clock), clock);
        Directory.CreateDirectory(session.StagingDirectory);
        string socket = Path.Combine(work, "p.sock");
        WebApplication server = await PluginServer.StartAsync(session, socket, identity: null, cancellationToken).ConfigureAwait(false);
        CancellationTokenSource stop = new();
        Task<int> run = Task.Run(() => plugin.RunAsync(socket, session.Token, manifest, Path.Combine(work, "data"), stop.Token), CancellationToken.None);
        PluginTestHost host = new(session, backend, server, run, socket, work, ownsWork, stop);
        try
        {
            using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            while (!session.HasChannel)
            {
                if (run.IsCompleted)
                {
                    int code = await run.ConfigureAwait(false);
                    throw new InvalidOperationException($"{manifest.Id} stopped before it connected (exit code {code}).");
                }

                await Task.Delay(10, wait.Token).ConfigureAwait(false);
            }

            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Runs a command or UI action as the GUI would, with the contribution's field values and, for a post action, the post.</summary>
    public Task<InvokeResult> InvokeAsync(
        string command, IReadOnlyDictionary<string, string>? args = null, IReadOnlyDictionary<string, string>? fields = null, Post? post = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Invoke invoke = new() { Command = command, PostAuthor = post?.Author ?? string.Empty, PostId = post?.Id ?? string.Empty };
        foreach (KeyValuePair<string, string> arg in args ?? new Dictionary<string, string>())
        {
            invoke.Args[arg.Key] = arg.Value;
        }

        foreach (KeyValuePair<string, string> field in fields ?? new Dictionary<string, string>())
        {
            invoke.Fields[field.Key] = field.Value;
        }

        return Session.InvokeAsync(invoke, timeout ?? TimeSpan.FromSeconds(30), cancellationToken);
    }

    /// <summary>A contribution's current tree (JSON), or null until the plugin set it.</summary>
    public string? Contribution(string id) => Session.Contributions.GetValueOrDefault(id);

    /// <summary>
    /// A raw connection to the plugin's socket, as another program would make one: with <paramref name="token"/> (or
    /// none) on each call. For tests of what the host refuses.
    /// </summary>
    public CallInvoker Connect(string? token)
    {
        GrpcChannel channel = DaemonChannel.Create(Socket);
        lock (_channels)
        {
            _channels.Add(channel);
        }

        return token is null ? channel.CreateCallInvoker() : channel.Intercept(metadata =>
        {
            metadata.Add(PluginTokenInterceptor.Header, token);
            return metadata;
        });
    }

    /// <summary>Asks the plugin to stop, as the host does, and returns its exit code.</summary>
    public async Task<int> StopAsync()
    {
        Session.Send(new HostMessage { Shutdown = new Shutdown() });
        try
        {
            return await _run.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            return -1;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_run.IsCompleted)
        {
            await StopAsync().ConfigureAwait(false);
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _run.ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or RpcException)
        {
            // Cancelled.
        }

        lock (_channels)
        {
            _channels.ForEach(c => c.Dispose());
        }

        await PluginServer.StopAsync(_server).ConfigureAwait(false);
        _stop.Dispose();
        if (_ownsWork && Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }
}
