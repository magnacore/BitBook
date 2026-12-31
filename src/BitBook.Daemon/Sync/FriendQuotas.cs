// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Per-friend quotas (SPEC §16, THREAT_MODEL A7, TODO 3.5), a local policy against a friend (or a stolen device of theirs)
/// flooding this folder: a friend's feed may take up to <see cref="FeedBytes"/> here, not counting media the user asked
/// for, and a friend's feeds may bring <see cref="BatchesPerHour"/> new batches an hour. Past either, fetching from them
/// pauses until it's under again, and the user is told once per pause. The media asked for is remembered in
/// <c>.local/requested-media.json</c> (a local record, SPEC §4.2); the hour's count lives in memory. Thread-safe.
/// </summary>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="clock">The clock.</param>
public sealed class FriendQuotas(DaemonOptions options, TimeProvider clock)
{
    /// <summary>Stored bytes per friend feed, media asked for excluded (SPEC §16 default: 10 GiB).</summary>
    public const long FeedBytes = 10L * 1024 * 1024 * 1024;

    /// <summary>New batches per friend per hour (SPEC §16 default: 600).</summary>
    public const int BatchesPerHour = 600;

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly Lock _lock = new();
    private readonly string _requestedPath = Path.Combine(options.Folder, ".local", "requested-media.json");
    private readonly Dictionary<IdentityKey, Queue<(DateTimeOffset At, int Batches)>> _arrivals = [];
    private readonly Dictionary<string, (IdentityKey Owner, FeedName Feed, string Reason, DateTimeOffset Since)> _paused = new(StringComparer.Ordinal);
    private HashSet<string>? _requested;

    /// <summary>Raised when fetching from a friend's feed pauses (once per pause): the reason, in plain words.</summary>
    public event EventHandler<(IdentityKey Owner, FeedName Feed, string Reason)>? Paused;

    /// <summary>
    /// Whether <paramref name="owner"/>'s <paramref name="feed"/> may be fetched now (always, for own feeds). Raises
    /// <see cref="Paused"/> when a pause starts.
    /// </summary>
    public bool Allows(FolderLayout layout, IdentityKey owner, FeedName feed, long feedBytes = FeedBytes, int batchesPerHour = BatchesPerHour)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        if (owner == layout.Owner)
        {
            return true;
        }

        string? reason = null;
        lock (_lock)
        {
            int lastHour = Arrivals(owner).Sum(a => a.Batches);
            if (lastHour >= batchesPerHour)
            {
                reason = $"{lastHour} new batches in the last hour, more than {batchesPerHour}";
            }
        }

        long stored = reason is null ? StoredBytes(layout, owner, feed) : 0;
        if (reason is null && stored >= feedBytes)
        {
            reason = $"it takes {stored / 1024 / 1024} MiB here, more than {feedBytes / 1024 / 1024} MiB";
        }

        string key = $"{owner}/{feed.Name}";
        string message = $"Fetching from {owner}'s {feed.Name} is paused: {reason} (SPEC §16).";
        lock (_lock)
        {
            if (reason is null)
            {
                _paused.Remove(key);
                return true;
            }

            if (!_paused.TryAdd(key, (owner, feed, message, clock.GetUtcNow())))
            {
                return false;
            }
        }

        Paused?.Invoke(this, (owner, feed, message));
        return false;
    }

    /// <summary>The pauses in effect now: whose feed, why, and since when.</summary>
    public IReadOnlyList<(IdentityKey Owner, FeedName Feed, string Reason, DateTimeOffset Since)> CurrentPauses()
    {
        lock (_lock)
        {
            return [.. _paused.Values.OrderByDescending(p => p.Since)];
        }
    }

    /// <summary>Counts the new batches a sync of a friend's feed stored.</summary>
    public void Arrived(IdentityKey owner, int batches)
    {
        if (batches <= 0)
        {
            return;
        }

        lock (_lock)
        {
            Arrivals(owner).Enqueue((clock.GetUtcNow(), batches));
        }
    }

    /// <summary>Notes a media file the user asked for (FetchMedia): it doesn't count against its feed's quota.</summary>
    public void Requested(IdentityKey owner, FeedName feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        lock (_lock)
        {
            HashSet<string> requested = LoadRequested();
            if (requested.Add($"{owner}/{feed.Name}/{path}"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_requestedPath)!);
                JsonObject document = new([
                    new("format", new JsonInt(1)),
                    new("type", new JsonString("requested-media")),
                    new("files", new JsonArray(requested.Order(StringComparer.Ordinal).Select(r => (JsonValue)new JsonString(r)))),
                ]);
                File.WriteAllBytes(_requestedPath + ".new", Jcs.SerializeUtf8(document));
                PatientFile.Move(_requestedPath + ".new", _requestedPath, overwrite: true);
            }
        }
    }

    /// <summary>What a friend's feed takes here: every file under its folder, minus the media the user asked for.</summary>
    public long StoredBytes(FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        string directory = layout.FeedDirectory(owner, feed);
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        HashSet<string> requested;
        lock (_lock)
        {
            requested = [.. LoadRequested()];
        }

        string prefix = $"{owner}/{feed.Name}/";
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            if (!requested.Contains(prefix + path))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (FileNotFoundException)
                {
                    // Removed while counted.
                }
            }
        }

        return total;
    }

    private Queue<(DateTimeOffset At, int Batches)> Arrivals(IdentityKey owner)
    {
        if (!_arrivals.TryGetValue(owner, out Queue<(DateTimeOffset At, int Batches)>? arrivals))
        {
            _arrivals[owner] = arrivals = new Queue<(DateTimeOffset, int)>();
        }

        DateTimeOffset since = clock.GetUtcNow() - Hour;
        while (arrivals.TryPeek(out (DateTimeOffset At, int Batches) oldest) && oldest.At <= since)
        {
            arrivals.Dequeue();
        }

        return arrivals;
    }

    private HashSet<string> LoadRequested()
    {
        if (_requested is not null)
        {
            return _requested;
        }

        _requested = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(_requestedPath) && StrictJson.TryParse(File.ReadAllBytes(_requestedPath), out JsonValue? value, out _) && value is JsonObject o
            && o.TryGet("files", out JsonValue? files) && files is JsonArray list)
        {
            _requested.UnionWith(list.Items.OfType<JsonString>().Select(s => s.Value));
        }

        return _requested;
    }
}
