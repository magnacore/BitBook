// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using BitBook.Contracts;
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
    /// <summary>At most this many updates a second to one contribution.</summary>
    public const int ContributionUpdatesPerSecond = 10;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<InvokeResult>> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _contributions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _contributionTimes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private Channel<HostMessage>? _outgoing;

    /// <summary>Creates the session with a fresh token. <paramref name="limits"/> is what the plugin did before, in an earlier session.</summary>
    public PluginSession(PluginManifest manifest, IReadOnlyList<PluginScope> granted, IPluginBackend backend, string stagingDirectory, PluginLog log, TimeProvider clock, PluginLimits? limits = null)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Granted = granted ?? throw new ArgumentNullException(nameof(granted));
        Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        StagingDirectory = stagingDirectory;
        Log = log;
        _clock = clock;
        Limits = limits ?? new PluginLimits(clock);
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

    /// <summary>What it did lately, counted against its limits.</summary>
    public PluginLimits Limits { get; }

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
    public void CountPost() => Within(Limits.TryPost(), $"{PluginLimits.PostsPerHour} posts an hour");

    /// <summary>Counts a chat message against the hourly limit, or fails.</summary>
    public void CountChat() => Within(Limits.TryChat(), $"{PluginLimits.ChatsPerHour} chat messages an hour");

    /// <summary>Counts a notification against the hourly limit, or fails.</summary>
    public void CountNotification() => Within(Limits.TryNotification(), $"{PluginLimits.NotificationsPerHour} notifications an hour");

    /// <summary>Counts uploaded bytes against the daily limit, or fails.</summary>
    public void CountMedia(long bytes) => Within(Limits.TryMedia(bytes), $"{PluginLimits.MediaBytesPerDay / 1024 / 1024} MiB of media a day");

    /// <summary>Sets a contribution's tree (already checked), or fails past the update rate.</summary>
    public void SetContribution(string id, string tree)
    {
        lock (_gate)
        {
            Within(PluginLimits.TryCount(_contributionTimes.GetOrAdd(id, _ => new Queue<DateTimeOffset>()), ContributionUpdatesPerSecond, TimeSpan.FromSeconds(1), _clock.GetUtcNow()), $"{ContributionUpdatesPerSecond} updates a second");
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

    private void Within(bool allowed, string limit)
    {
        if (!allowed)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, $"{Manifest.Id} reached its limit of {limit}."));
        }
    }
}

/// <summary>
/// What one plugin did lately, counted against its limits (docs/design/plugin-api.md §4). The host keeps it for as long as it
/// runs itself, so a plugin that ends and is started again doesn't begin at zero.
/// </summary>
/// <param name="clock">The clock.</param>
public sealed class PluginLimits(TimeProvider clock)
{
    /// <summary>At most this many posts an hour.</summary>
    public const int PostsPerHour = 60;

    /// <summary>At most this many chat messages an hour.</summary>
    public const int ChatsPerHour = 300;

    /// <summary>At most this many notifications an hour.</summary>
    public const int NotificationsPerHour = 60;

    /// <summary>At most this much media a day.</summary>
    public const long MediaBytesPerDay = 500L * 1024 * 1024;

    /// <summary>At most this many lines of what it prints are logged a minute.</summary>
    public const int LinesPerMinute = 120;

    private readonly Queue<DateTimeOffset> _posts = new();
    private readonly Queue<DateTimeOffset> _chats = new();
    private readonly Queue<DateTimeOffset> _notifications = new();
    private readonly Queue<DateTimeOffset> _lines = new();

    // One entry a minute, so the smallest uploads can't make it long.
    private readonly Queue<DateTimeOffset> _mediaTimes = new();
    private readonly Dictionary<DateTimeOffset, long> _media = [];
    private readonly Lock _gate = new();

    /// <summary>Counts a post; false when there were too many.</summary>
    public bool TryPost() => TryCount(_posts, PostsPerHour, TimeSpan.FromHours(1));

    /// <summary>Counts a chat message; false when there were too many.</summary>
    public bool TryChat() => TryCount(_chats, ChatsPerHour, TimeSpan.FromHours(1));

    /// <summary>Counts a notification; false when there were too many.</summary>
    public bool TryNotification() => TryCount(_notifications, NotificationsPerHour, TimeSpan.FromHours(1));

    /// <summary>Counts a printed line; false when there were too many.</summary>
    public bool TryLine() => TryCount(_lines, LinesPerMinute, TimeSpan.FromMinutes(1));

    /// <summary>Counts uploaded bytes; false when it would be too much.</summary>
    public bool TryMedia(long bytes)
    {
        lock (_gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            while (_mediaTimes.Count > 0 && now - _mediaTimes.Peek() > TimeSpan.FromDays(1))
            {
                _media.Remove(_mediaTimes.Dequeue());
            }

            if (_media.Values.Sum() + bytes > MediaBytesPerDay)
            {
                return false;
            }

            DateTimeOffset minute = new(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), now.Offset);
            if (_media.TryAdd(minute, bytes))
            {
                _mediaTimes.Enqueue(minute);
            }
            else
            {
                _media[minute] += bytes;
            }

            return true;
        }
    }

    /// <summary>Counts one more in <paramref name="times"/>; false when there are <paramref name="limit"/> in the last <paramref name="window"/>.</summary>
    internal static bool TryCount(Queue<DateTimeOffset> times, int limit, TimeSpan window, DateTimeOffset now)
    {
        while (times.Count > 0 && now - times.Peek() > window)
        {
            times.Dequeue();
        }

        if (times.Count >= limit)
        {
            return false;
        }

        times.Enqueue(now);
        return true;
    }

    private bool TryCount(Queue<DateTimeOffset> times, int limit, TimeSpan window)
    {
        lock (_gate)
        {
            return TryCount(times, limit, window, clock.GetUtcNow());
        }
    }
}

/// <summary>
/// Every plugin action, one line each, in <c>.local/logs/plugins.log</c> (docs/design/plugin-api.md §4). A full one becomes
/// <c>plugins.old.log</c>, in place of the one before it.
/// </summary>
/// <param name="path">The log file.</param>
/// <param name="clock">The clock.</param>
public sealed class PluginLog(string path, TimeProvider clock)
{
    /// <summary>How large the log grows.</summary>
    public const long MaxBytes = 4 * 1024 * 1024;

    private readonly Lock _gate = new();

    /// <summary>Records what <paramref name="plugin"/> did.</summary>
    public void Write(string plugin, string action)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (new FileInfo(path) is { Exists: true, Length: > MaxBytes })
            {
                PatientFile.Move(path, Path.ChangeExtension(path, ".old.log"), overwrite: true);
            }

            // One line each, and nothing a terminal showing the log would obey.
            string line = string.Create(action.Length, action, static (to, from) =>
            {
                for (int i = 0; i < from.Length; i++)
                {
                    to[i] = char.IsControl(from[i]) || from[i] is '\u2028' or '\u2029' ? ' ' : from[i];
                }
            });
            File.AppendAllText(path, $"{clock.GetUtcNow():yyyy-MM-dd'T'HH:mm:ss'Z'} {plugin} {line}\n");
        }
    }
}
