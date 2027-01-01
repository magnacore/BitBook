// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Watching;

namespace BitBook.Daemon.Sync;

/// <summary>What a retention run removed.</summary>
/// <param name="Expired">Records and media older than <c>retention.months</c>.</param>
/// <param name="Evicted">Media removed, from whoever takes most, to bring friends' media under <c>storage.disk_cap_gb</c>.</param>
/// <param name="Emptied">Folders of <c>.local/trash/</c> deleted for good, older than <c>storage.trash_months</c>.</param>
public sealed record RetentionResult(int Expired, int Evicted, int Emptied = 0);

/// <summary>
/// Receiver retention and the disk cap (SPEC §13, §15, TODO 3.6), in friends' feeds only (their outboxes to this user
/// included), never in own ones:
/// <list type="bullet">
/// <item>records and their media older than <c>retention.months</c> (by their ULID time) are deleted;</item>
/// <item>then, while friends' media take more than <c>storage.disk_cap_gb</c>, the oldest media of the friend whose media
/// take most go: whoever posts more than the others pays for it themselves (THREAT_MODEL A7);</item>
/// <item>and what waited in <c>.local/trash/</c> longer than <c>storage.trash_months</c> is deleted for good (SPEC 1.4
/// §15, TODO 5.19): removed files (deleted posts, removed attachments, replaced photos, removed plugins' data) aren't
/// lost at once, but don't fill the disk either.</item>
/// </list>
/// Each removal becomes a local purge first (<see cref="PurgeList"/>), so it's never fetched again and acts as a tombstone
/// here only (SPEC §8.3); it's never signalled to anyone. A file removed this way comes back only if the user asks for it
/// (FetchMedia). Batches and state documents stay: chains are verified with them.
/// </summary>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="writer">The folder's writer, which does the deleting.</param>
/// <param name="purged">The local purges.</param>
/// <param name="indexer">The index, told what changed.</param>
/// <param name="clock">The clock.</param>
/// <param name="logger">Logging.</param>
public sealed partial class Retention(DaemonOptions options, FeedWriter writer, PurgeList purged, FeedIndexer indexer, TimeProvider clock, ILogger<Retention> logger) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;

    /// <summary>
    /// Runs retention once <paramref name="ready"/> completes (the file watcher's first check), then every
    /// <paramref name="interval"/>, until <see cref="StopAsync"/>.
    /// </summary>
    public void Start(IdentityKey self, int months, long capBytes, TimeSpan interval, Task ready, int? trashMonths = null)
    {
        ArgumentNullException.ThrowIfNull(ready);
        lock (_lock)
        {
            if (_loop is not null)
            {
                return;
            }

            _stop = new CancellationTokenSource();
            CancellationToken token = _stop.Token;
            _loop = Task.Run(() => LoopAsync(self, months, capBytes, interval, ready, trashMonths, token), CancellationToken.None);
        }
    }

    /// <summary>Stops the loop (a run in progress finishes its current file).</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? stop;
        Task? loop;
        lock (_lock)
        {
            (stop, loop, _stop, _loop) = (_stop, _loop, null, null);
        }

        if (stop is null || loop is null)
        {
            return;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        stop.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }

    private async Task LoopAsync(IdentityKey self, int months, long capBytes, TimeSpan interval, Task ready, int? trashMonths, CancellationToken cancellationToken)
    {
        await ready.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await LongRunning.RepeatAsync("retention", async ct =>
        {
            await RunAsync(self, months, capBytes, ct, trashMonths).ConfigureAwait(false);
            return interval;
        }, interval, clock, logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs once: expires old records and media, then evicts media over the cap.</summary>
    /// <param name="self">This identity.</param>
    /// <param name="months">How long received content is kept (<c>retention.months</c>).</param>
    /// <param name="capBytes">The budget for friends' media (<c>storage.disk_cap_gb</c>).</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <param name="trashMonths">How long removed files wait in <c>.local/trash/</c> (<c>storage.trash_months</c>); <see langword="null"/> leaves the trash alone.</param>
    public async Task<RetentionResult> RunAsync(IdentityKey self, int months, long capBytes, CancellationToken cancellationToken, int? trashMonths = null)
    {
        FolderLayout layout = new(options.Folder, self);
        DateTimeOffset cutoff = clock.GetUtcNow().AddMonths(-months);
        List<Held> media = [];
        int expired = 0;
        foreach ((IdentityKey owner, FeedName feed) in FolderFeeds.Received(layout).ToList())
        {
            // The friend's photo belongs to their profile, a state document: it stays, whatever its age (SPEC 1.3.1 §13).
            string? avatar = feed == FeedName.Main ? Avatar(layout, owner) : null;
            List<Held> files = [.. Scan(layout, owner, feed).Where(f => f.Path != avatar)];
            List<string> old = [.. files.Where(f => f.Time < cutoff).Select(f => f.Path)];
            expired += await PruneAsync(self, owner, feed, old, cancellationToken).ConfigureAwait(false);
            media.AddRange(files.Where(f => f.IsMedia && f.Time >= cutoff));
        }

        int evicted = 0;
        foreach (IGrouping<(IdentityKey Owner, FeedName Feed), Held> group in OverTheCap(media, capBytes).GroupBy(f => (f.Owner, f.Feed)))
        {
            evicted += await PruneAsync(self, group.Key.Owner, group.Key.Feed, [.. group.Select(f => f.Path)], cancellationToken).ConfigureAwait(false);
        }

        if (expired + evicted > 0)
        {
            LogPruned(logger, expired, months, evicted, capBytes / 1024 / 1024 / 1024);
        }

        int emptied = trashMonths is int keep ? EmptyTrash(keep) : 0;
        return new RetentionResult(expired, evicted, emptied);
    }

    /// <summary>
    /// The media to remove so that the rest fits in <paramref name="capBytes"/>: again and again the oldest of the friend
    /// whose media take most. Never records (they're small, and they're what the user reads).
    /// </summary>
    private static List<Held> OverTheCap(List<Held> media, long capBytes)
    {
        long total = media.Sum(m => m.Size);
        PriorityQueue<Queue<Held>, long> owners = new();
        foreach (IGrouping<IdentityKey, Held> owner in media.GroupBy(m => m.Owner))
        {
            owners.Enqueue(new Queue<Held>(owner.OrderBy(m => m.Time).ThenBy(m => m.Path, StringComparer.Ordinal)), -owner.Sum(m => m.Size));
        }

        List<Held> evict = [];
        while (total > capBytes && owners.TryDequeue(out Queue<Held>? most, out long takes))
        {
            Held oldest = most.Dequeue();
            evict.Add(oldest);
            total -= oldest.Size;
            if (most.Count > 0)
            {
                owners.Enqueue(most, takes + oldest.Size);
            }
        }

        return evict;
    }

    /// <summary>
    /// Deletes for good the folders of <c>.local/trash/</c> older than <paramref name="months"/> (by the time at the end
    /// of their name: <c>&lt;time&gt;</c> for removed feed files, <c>plugin-&lt;id&gt;-&lt;time&gt;</c> for a removed plugin's
    /// data). A folder without such a time was put there by someone else and stays.
    /// </summary>
    private int EmptyTrash(int months)
    {
        string trash = Path.Combine(options.Folder, ".local", "trash");
        if (!Directory.Exists(trash))
        {
            return 0;
        }

        DateTimeOffset cutoff = clock.GetUtcNow().AddMonths(-months);
        int emptied = 0;
        foreach (string directory in Directory.EnumerateDirectories(trash))
        {
            string name = Path.GetFileName(directory);
            if (name.Length >= TrashTime.Length
                && DateTimeOffset.TryParseExact(name[^TrashTime.Length..], TrashTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset at)
                && (months == 0 || at < cutoff))
            {
                PatientFile.DeleteDirectory(directory);
                emptied++;
            }
        }

        if (emptied > 0)
        {
            LogTrashEmptied(logger, emptied, months);
        }

        return emptied;
    }

    /// <summary>How the trash's folders end: the time they were put there (<c>FeedWriter</c>, <c>PluginStore</c>).</summary>
    private const string TrashTimeFormat = "yyyyMMdd'T'HHmmss'Z'";

    /// <summary>An example of that time, for its length.</summary>
    private const string TrashTime = "20261219T000000Z";

    [LoggerMessage(Level = LogLevel.Information, Message = "Emptied {Count} folders of the trash older than {Months} months.")]
    private static partial void LogTrashEmptied(ILogger logger, int count, int months);

    /// <summary>The path the current profile of <paramref name="owner"/> names as its photo, if any.</summary>
    private static string? Avatar(FolderLayout layout, IdentityKey owner)
    {
        string path = layout.FileInFeed(owner, FeedName.Main, "profile.md");
        try
        {
            return File.Exists(path) && RecordReader.TryRead(File.ReadAllBytes(path), out BitBook.Core.Records.Record? record, out _) && record is ProfileRecord profile ? profile.Avatar : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The dated files of a feed: records (<c>&lt;kind&gt;/YYYY/MM/&lt;ULID&gt;.md</c>) and media and thumbnails
    /// (<c>media/YYYY/MM/&lt;ULID&gt;/…</c>), each with its record's ULID time, and files of kinds this version doesn't know
    /// (<c>x/…</c>, SPEC §17.1), treated as media. State documents stay. The author chose the ULID, so nothing counts as newer
    /// than it arrived: a post from the year 2100 would never go.
    /// </summary>
    private static IEnumerable<Held> Scan(FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        string directory = layout.FeedDirectory(owner, feed);
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            string[] parts = path.Split('/');
            bool unknown = parts[0] == "x";
            if (parts[0] == ".manifest" || (!unknown && parts.Length < 4))
            {
                continue;
            }

            bool isMedia = parts[0] == "media";
            string ulid = unknown ? string.Empty : isMedia ? parts[3] : Path.GetFileNameWithoutExtension(parts[3]);
            Ulid id = default;
            if (unknown || ((isMedia ? parts.Length >= 5 : parts.Length == 4 && parts[3].EndsWith(".md", StringComparison.Ordinal)) && Ulid.TryParse(ulid, out id)))
            {
                long size;
                DateTimeOffset arrived;
                try
                {
                    FileInfo info = new(file);
                    (size, arrived) = (info.Length, info.LastWriteTimeUtc);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                yield return new Held(owner, feed, path, unknown || id.Time > arrived ? arrived : id.Time, isMedia || unknown, size);
            }
        }
    }

    private async Task<int> PruneAsync(IdentityKey self, IdentityKey owner, FeedName feed, List<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
        {
            return 0;
        }

        foreach (string path in paths)
        {
            purged.Add(owner, feed, path);
        }

        await writer.PruneReceivedAsync(self, owner, feed, paths, cancellationToken).ConfigureAwait(false);
        indexer.Queue(owner, feed);
        return paths.Count;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention removed {Expired} files older than {Months} months, and {Evicted} media files over the {Cap} GB cap.")]
    private static partial void LogPruned(ILogger logger, int expired, int months, int evicted, long cap);

    private sealed record Held(IdentityKey Owner, FeedName Feed, string Path, DateTimeOffset Time, bool IsMedia, long Size);
}
