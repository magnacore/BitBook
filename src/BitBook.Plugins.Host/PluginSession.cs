// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using Grpc.Core;

namespace BitBook.Plugins.Host;

/// <summary>
/// One running plugin as the host sees it (TODO 4.14): who it is, its one-time token, what the user granted, its rate
/// limits, the UI it contributed, and the channel the host calls it on. Every API call goes through <see cref="Require"/>.
/// </summary>
public sealed class PluginSession
{
    /// <summary>At most this many posts an hour (docs/design/plugin-api.md §4).</summary>
    public const int PostsPerHour = 60;

    /// <summary>At most this many chat messages an hour.</summary>
    public const int ChatsPerHour = 300;

    /// <summary>At most this much media a day.</summary>
    public const long MediaBytesPerDay = 500L * 1024 * 1024;

    /// <summary>At most this many updates a second to one contribution.</summary>
    public const int ContributionUpdatesPerSecond = 10;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<InvokeResult>> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _contributions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _contributionTimes = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _posts = new();
    private readonly Queue<DateTimeOffset> _chats = new();
    private readonly Queue<(DateTimeOffset At, long Bytes)> _media = new();
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private Channel<HostMessage>? _outgoing;

    /// <summary>Creates the session with a fresh token.</summary>
    public PluginSession(PluginManifest manifest, IReadOnlyList<PluginScope> granted, IPluginBackend backend, string stagingDirectory, PluginLog log, TimeProvider clock)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Granted = granted ?? throw new ArgumentNullException(nameof(granted));
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        StagingDirectory = stagingDirectory;
        Log = log;
        _clock = clock;
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>The plugin's manifest.</summary>
    public PluginManifest Manifest { get; }

    /// <summary>What the user granted.</summary>
    public IReadOnlyList<PluginScope> Granted { get; }

    /// <summary>The daemon.</summary>
    public IPluginBackend Backend { get; }

    /// <summary>Where its uploads wait to be attached.</summary>
    public string StagingDirectory { get; }

    /// <summary>The log of its actions.</summary>
    public PluginLog Log { get; }

    /// <summary>The token it must send with every call (given on its stdin, never in an argument).</summary>
    public string Token { get; }

    /// <summary>What it writes into records' <c>generator</c> (SPEC §6.1).</summary>
    public string Generator => $"{Manifest.Id}/{Manifest.Version.ToString(3)}";

    /// <summary>Whether it said Hello.</summary>
    public bool Greeted { get; set; }

    /// <summary>When it last answered a ping (health).</summary>
    public DateTimeOffset LastPong { get; set; }

    /// <summary>It answered a ping.</summary>
    public void Ponged() => LastPong = _clock.GetUtcNow();

    /// <summary>Its current contributions (id → tree JSON).</summary>
    public IReadOnlyDictionary<string, string> Contributions => _contributions;

    /// <summary>Whether its channel is open (it can take commands).</summary>
    public bool HasChannel => _outgoing is not null;

    /// <summary>Whether it was granted <paramref name="needed"/>.</summary>
    public bool Has(PluginScope needed) => Granted.Any(g => g.Covers(needed));

    /// <summary>Whether it was granted any scope of <paramref name="kind"/>.</summary>
    public bool HasAny(PluginScopeKind kind) => Granted.Any(g => g.Kind == kind);

    /// <summary>Fails the call unless <paramref name="needed"/> was granted.</summary>
    public void Require(PluginScope needed)
    {
        ArgumentNullException.ThrowIfNull(needed);
        if (!Has(needed))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"{Manifest.Id} wasn't granted {needed}."));
        }
    }

    /// <summary>Fails the call unless some scope of <paramref name="kind"/> was granted.</summary>
    public void RequireAny(PluginScopeKind kind)
    {
        if (!HasAny(kind))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"{Manifest.Id} wasn't granted {new PluginScope(kind, PluginScope.TakesAudience(kind) ? "main" : null).ToString().Split(':')[0]}."));
        }
    }

    /// <summary>Counts a post against the hourly limit, or fails.</summary>
    public void CountPost() => Count(_posts, PostsPerHour, TimeSpan.FromHours(1), "posts an hour");

    /// <summary>Counts a chat message against the hourly limit, or fails.</summary>
    public void CountChat() => Count(_chats, ChatsPerHour, TimeSpan.FromHours(1), "chat messages an hour");

    /// <summary>Counts uploaded bytes against the daily limit, or fails.</summary>
    public void CountMedia(long bytes)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            while (_media.Count > 0 && now - _media.Peek().At > TimeSpan.FromDays(1))
            {
                _media.Dequeue();
            }

            if (_media.Sum(m => m.Bytes) + bytes > MediaBytesPerDay)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, $"{Manifest.Id} reached its limit of {MediaBytesPerDay / 1024 / 1024} MiB of media a day."));
            }

            _media.Enqueue((now, bytes));
        }
    }

    /// <summary>Sets a contribution's tree (already checked), or fails past the update rate.</summary>
    public void SetContribution(string id, string tree)
    {
        lock (_gate)
        {
            Count(_contributionTimes.GetOrAdd(id, _ => new Queue<DateTimeOffset>()), ContributionUpdatesPerSecond, TimeSpan.FromSeconds(1), "updates a second");
            _contributions[id] = tree;
        }

        ContributionChanged?.Invoke(this, id);
    }

    /// <summary>A contribution's tree changed (the GUI reloads it).</summary>
    public event EventHandler<string>? ContributionChanged;

    /// <summary>The plugin's channel opened: the host can call it.</summary>
    public Channel<HostMessage> OpenChannel()
    {
        Channel<HostMessage> channel = Channel.CreateBounded<HostMessage>(new BoundedChannelOptions(64) { SingleReader = true });
        _outgoing = channel;
        Connected?.Invoke(this, EventArgs.Empty);
        return channel;
    }

    /// <summary>The plugin opened its channel: it's up, and can take commands.</summary>
    public event EventHandler? Connected;

    /// <summary>The channel closed.</summary>
    public void CloseChannel()
    {
        _outgoing = null;
        foreach (TaskCompletionSource<InvokeResult> pending in _calls.Values)
        {
            pending.TrySetResult(new InvokeResult { Ok = false, Message = "The plugin stopped." });
        }

        _calls.Clear();
    }

    /// <summary>Sends a message to the plugin (a ping, a shutdown); false if its channel isn't open.</summary>
    public bool Send(HostMessage message) => _outgoing?.Writer.TryWrite(message) ?? false;

    /// <summary>Calls a command or UI action on the plugin, waiting at most <paramref name="timeout"/> for its answer.</summary>
    public async Task<InvokeResult> InvokeAsync(Invoke invoke, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        invoke.CallId = Guid.NewGuid().ToString("N");
        TaskCompletionSource<InvokeResult> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[invoke.CallId] = answer;
        try
        {
            if (!Send(new HostMessage { Invoke = invoke }))
            {
                return new InvokeResult { CallId = invoke.CallId, Ok = false, Message = $"{Manifest.Name} isn't running." };
            }

            return await answer.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new InvokeResult { CallId = invoke.CallId, Ok = false, Message = $"{Manifest.Name} didn't answer." };
        }
        finally
        {
            _calls.TryRemove(invoke.CallId, out _);
        }
    }

    /// <summary>The plugin answered a call.</summary>
    public void Answered(InvokeResult result)
    {
        if (result is not null && _calls.TryGetValue(result.CallId, out TaskCompletionSource<InvokeResult>? waiting))
        {
            waiting.TrySetResult(result);
        }
    }

    private void Count(Queue<DateTimeOffset> times, int limit, TimeSpan window, string what)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            while (times.Count > 0 && now - times.Peek() > window)
            {
                times.Dequeue();
            }

            if (times.Count >= limit)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, $"{Manifest.Id} reached its limit of {limit} {what}."));
            }

            times.Enqueue(now);
        }
    }
}

/// <summary>Every plugin action, one line each, in <c>.local/logs/plugins.log</c> (docs/design/plugin-api.md §4).</summary>
/// <param name="path">The log file.</param>
/// <param name="clock">The clock.</param>
public sealed class PluginLog(string path, TimeProvider clock)
{
    private readonly Lock _gate = new();

    /// <summary>Records what <paramref name="plugin"/> did.</summary>
    public void Write(string plugin, string action)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{clock.GetUtcNow():yyyy-MM-dd'T'HH:mm:ss'Z'} {plugin} {action.ReplaceLineEndings(" ")}\n");
        }
    }
}
