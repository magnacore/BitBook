// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.SelfFeed;
using BitBook.Daemon.Publishing;
using BitBook.Index;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Keeps <c>.local/index.db</c> (a cache, SPEC §4.2) in line with the folder: a feed is loaded and verified again
/// with <see cref="FeedLoader"/> and replaced whole in the index (rows are a function of the feed). Requests are queued
/// and coalesced, and one worker writes: the index's single writer (AGENTS.md → Parallelism). In a friend's feed, a
/// file the index had that's now missing from the folder stays listed until the watcher purged it: the index is the
/// evidence that it was there, so a sync doesn't fetch back what the user removed by hand.
/// </summary>
public sealed partial class FeedIndexer : IAsyncDisposable
{
    /// <summary>How long a pass waits before looking again whether an own write has finished.</summary>
    private static readonly TimeSpan WriteWait = TimeSpan.FromMilliseconds(10);

    private readonly DaemonOptions _options;
    private readonly FeedWriter _writer;
    private readonly ILogger<FeedIndexer> _logger;
    private readonly Watching.PurgeList _purged;
    private Running? _running;

    /// <summary>Creates the indexer; own batches queue their feed.</summary>
    public FeedIndexer(DaemonOptions options, FeedWriter writer, Watching.PurgeList purged, ILogger<FeedIndexer> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _purged = purged ?? throw new ArgumentNullException(nameof(purged));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        writer.Subscribe((published, _) =>
        {
            if (published.Feed.Kind is FeedKind.Main or FeedKind.Audience or FeedKind.ChatOutbox)
            {
                Queue(published.Owner, published.Feed);
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>A feed was indexed again.</summary>
    public event EventHandler<FeedUpdated>? Updated;

    /// <summary>The index, while running.</summary>
    public IIndexReader? Reader => _running?.Index;

    /// <summary>Opens the index and queues every feed in the folder.</summary>
    public async Task StartAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        SqliteIndex index = await SqliteIndex.OpenAsync(Path.Combine(_options.Folder, ".local", "index.db"), cancellationToken).ConfigureAwait(false);
        Running running = new(identity, new FolderLayout(_options.Folder, identity), index, Channel.CreateUnbounded<IndexJob>(), new CancellationTokenSource());
        _running = running;
        foreach (FeedName feed in FolderFeeds.Own(running.Layout).Where(f => f.Kind != FeedKind.Self))
        {
            Queue(identity, feed);
        }

        foreach ((IdentityKey owner, FeedName feed) in FolderFeeds.Received(running.Layout))
        {
            Queue(owner, feed);
        }

        running.Worker = Task.Run(() => WorkAsync(running, running.Stop.Token), CancellationToken.None);
    }

    /// <summary>Stops the worker and closes the index.</summary>
    public async Task StopAsync()
    {
        Running? running = Interlocked.Exchange(ref _running, null);
        if (running is null)
        {
            return;
        }

        running.Queue.Writer.TryComplete();
        await running.Stop.CancelAsync().ConfigureAwait(false);
        if (running.Worker is not null)
        {
            await running.Worker.ConfigureAwait(false);
        }

        running.Stop.Dispose();
        await running.Index.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }

    /// <summary>Asks for a feed to be indexed again soon.</summary>
    public void Queue(IdentityKey owner, FeedName feed)
    {
        _running?.Queue.Writer.TryWrite(new IndexJob(owner, feed));
    }

    /// <summary>
    /// Records an attachment's download state (a fetch on request, TODO 3.5), in turn with the indexing: the indexer is the
    /// index's only writer. A later indexing keeps it unless the file is then in the folder.
    /// </summary>
    public void SetMediaState(IdentityKey owner, FeedName feed, string path, Index.MediaState state)
    {
        ArgumentNullException.ThrowIfNull(path);
        _running?.Queue.Writer.TryWrite(new IndexJob(owner, feed, (index, ct) => index.SetMediaStateAsync(owner, feed, path, state, ct), Announce: true));
    }

    /// <summary>
    /// Records the folded self feed (friends and read markers, SPEC §7.5), so unread counts follow every own device's
    /// markers. Announced as a change of the self feed.
    /// </summary>
    public void ReplaceSelfState(SelfState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_running is { } running)
        {
            running.Queue.Writer.TryWrite(new IndexJob(running.Identity, FeedName.Self, (index, ct) => index.ReplaceSelfStateAsync(state, ct), Announce: true));
        }
    }

    /// <summary>
    /// Records that a feed was just synced: each chain's held head (<c>.manifest/&lt;signer&gt;/head.json</c>) with the
    /// time, which is when its owner was last synced (<c>Friend.last_synced</c>).
    /// </summary>
    public void RecordSynced(IdentityKey owner, FeedName feed, DateTimeOffset at)
    {
        if (_running is not { } running)
        {
            return;
        }

        running.Queue.Writer.TryWrite(new IndexJob(owner, feed, async (index, ct) =>
        {
            string manifests = Path.Combine(running.Layout.FeedDirectory(owner, feed), ".manifest");
            foreach (string file in Directory.Exists(manifests) ? Directory.EnumerateFiles(manifests, "head.json", SearchOption.AllDirectories) : [])
            {
                if (Head.TryParse(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false), out Head? head, out _))
                {
                    await index.SetChainAsync(owner, feed, head.Signer, head.Seq, head.BatchHash, at, ct).ConfigureAwait(false);
                }
            }
        }));
    }

    /// <summary>
    /// Asks for every feed of <paramref name="owner"/> held here to be indexed again: their device list changed, so what's
    /// valid may have too (a revocation, SPEC §3.2: what a revoked device wrote after its <c>last_seq</c> disappears).
    /// </summary>
    public void QueueOwner(IdentityKey owner)
    {
        if (_running is not { } running)
        {
            return;
        }

        IEnumerable<FeedName> feeds = owner == running.Identity
            ? FolderFeeds.Own(running.Layout).Where(f => f.Kind != FeedKind.Self)
            : FolderFeeds.Received(running.Layout).Where(r => r.Owner == owner).Select(r => r.Feed);
        foreach (FeedName feed in feeds)
        {
            Queue(owner, feed);
        }
    }

    /// <summary>The files indexed for a feed: what was in the folder when it was last indexed.</summary>
    public async Task<IReadOnlyList<FeedFile>?> FilesAsync(IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        Running? running = _running;
        return running is null ? null : await running.Index.FilesAsync(owner, feed, cancellationToken).ConfigureAwait(false);
    }

    private async Task WorkAsync(Running running, CancellationToken cancellationToken)
    {
        try
        {
            while (await running.Queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Coalesce: a burst of changes to one feed is indexed once.
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                List<IndexJob> jobs = [];
                while (running.Queue.Reader.TryRead(out IndexJob? job))
                {
                    jobs.Add(job);
                }

                // Single writes first, in order, then each feed once: an indexing after a media state keeps it (or finds the file).
                foreach (IndexJob write in jobs.Where(j => j.Write is not null))
                {
                    await LongRunning.TryAsync("a write to the index", () => WriteAsync(running, write, cancellationToken), _logger, cancellationToken).ConfigureAwait(false);
                }

                foreach ((IdentityKey owner, FeedName feed) in jobs.Where(j => j.Write is null).Select(j => (j.Owner, j.Feed)).Distinct())
                {
                    await LongRunning.TryAsync("indexing a feed", () => IndexAsync(running, owner, feed, cancellationToken), _logger, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private async Task WriteAsync(Running running, IndexJob job, CancellationToken cancellationToken)
    {
        try
        {
            await job.Write!(running.Index, cancellationToken).ConfigureAwait(false);
            if (job.Announce)
            {
                Updated?.Invoke(this, new FeedUpdated { Owner = job.Owner.ToString(), Feed = job.Feed.Name });
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            LogIndexFailed(_logger, job.Owner, job.Feed.Name, e);
        }
    }

    private async Task IndexAsync(Running running, IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        try
        {
            if (!FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _))
            {
                return;
            }

            // An own feed read while this daemon writes would be half a batch: a replaced profile.md without its batch
            // reads as no profile, and the index would drop it for a moment (seen in GuiFlowTests under load). So a
            // pass waits out a write in progress (they take milliseconds), and one that overlapped a write runs again.
            long version = _writer.Version;
            while (owner == running.Identity && version % 2 != 0)
            {
                await Task.Delay(WriteWait, cancellationToken).ConfigureAwait(false);
                version = _writer.Version;
            }

            LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, owner, feed, devices, null, cancellationToken).ConfigureAwait(false);
            if (owner == running.Identity && _writer.Version != version)
            {
                Queue(owner, feed);
                return;
            }

            FeedSnapshot snapshot = FeedSnapshot.From(loaded);
            if (owner != running.Identity && loaded.Missing.Count > 0)
            {
                // Removed by hand and not yet purged by the watcher: keep the evidence (see the class summary).
                HashSet<string> missing = [.. loaded.Missing];
                IReadOnlyList<FeedFile> held = await running.Index.FilesAsync(owner, feed, cancellationToken).ConfigureAwait(false);
                snapshot = snapshot with { Files = [.. snapshot.Files, .. held.Where(f => missing.Contains(f.Path) && !_purged.IsPurged(owner, feed, f.Path))] };
            }

            await running.Index.ReplaceFeedAsync(snapshot, cancellationToken).ConfigureAwait(false);
            Updated?.Invoke(this, new FeedUpdated { Owner = owner.ToString(), Feed = feed.Name, Posts = (uint)loaded.Records.Posts.Count });
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Usually a file that moved while the feed was read (a sync or a hand change in progress): try again soon,
            // a few times, so the index doesn't stay behind the folder.
            int attempt = running.Retries.AddOrUpdate((owner, feed), 1, (_, n) => n + 1);
            if (attempt <= 3)
            {
                Queue(owner, feed);
            }
            else
            {
                running.Retries.TryRemove((owner, feed), out _);
                LogIndexFailed(_logger, owner, feed.Name, e);
            }

            return;
        }

        running.Retries.TryRemove((owner, feed), out _);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Indexing {Owner}'s {Feed} failed.")]
    private static partial void LogIndexFailed(ILogger logger, IdentityKey owner, string feed, Exception exception);

    /// <summary>
    /// A job for the index's writer: index a feed again (no <paramref name="Write"/>), or one write in turn (a media state,
    /// the self state, sync times), announced as a change of the feed if <paramref name="Announce"/>.
    /// </summary>
    private sealed record IndexJob(IdentityKey Owner, FeedName Feed, Func<SqliteIndex, CancellationToken, Task>? Write = null, bool Announce = false);

    private sealed record Running(IdentityKey Identity, FolderLayout Layout, SqliteIndex Index, Channel<IndexJob> Queue, CancellationTokenSource Stop)
    {
        public System.Collections.Concurrent.ConcurrentDictionary<(IdentityKey, FeedName), int> Retries { get; } = new();

        public Task? Worker { get; set; }
    }
}
