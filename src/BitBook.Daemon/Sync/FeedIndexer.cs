// SPDX-License-Identifier: GPL-3.0-or-later
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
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
    private readonly DaemonOptions _options;
    private readonly ILogger<FeedIndexer> _logger;
    private readonly Watching.PurgeList _purged;
    private Running? _running;

    /// <summary>Creates the indexer; own batches queue their feed.</summary>
    public FeedIndexer(DaemonOptions options, FeedWriter writer, Watching.PurgeList purged, ILogger<FeedIndexer> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _purged = purged ?? throw new ArgumentNullException(nameof(purged));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        (writer ?? throw new ArgumentNullException(nameof(writer))).Subscribe((published, _) =>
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
        _running?.Queue.Writer.TryWrite(new IndexJob(owner, feed, null, default));
    }

    /// <summary>
    /// Records an attachment's download state (a fetch on request, TODO 3.5), in turn with the indexing: the indexer is the
    /// index's only writer. A later indexing keeps it unless the file is then in the folder.
    /// </summary>
    public void SetMediaState(IdentityKey owner, FeedName feed, string path, Index.MediaState state)
    {
        _running?.Queue.Writer.TryWrite(new IndexJob(owner, feed, path, state));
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

                // Media states first, in order, then each feed once: an indexing after a state keeps it (or finds the file).
                foreach (IndexJob state in jobs.Where(j => j.Path is not null))
                {
                    await SetStateAsync(running, state, cancellationToken).ConfigureAwait(false);
                }

                foreach ((IdentityKey owner, FeedName feed) in jobs.Where(j => j.Path is null).Select(j => (j.Owner, j.Feed)).Distinct())
                {
                    await IndexAsync(running, owner, feed, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private async Task SetStateAsync(Running running, IndexJob job, CancellationToken cancellationToken)
    {
        try
        {
            await running.Index.SetMediaStateAsync(job.Owner, job.Feed, job.Path!, job.State, cancellationToken).ConfigureAwait(false);
            Updated?.Invoke(this, new FeedUpdated { Owner = job.Owner.ToString(), Feed = job.Feed.Name });
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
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

            LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, owner, feed, devices, null, cancellationToken).ConfigureAwait(false);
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

    /// <summary>A job for the index's writer: index a feed again (no path), or set one attachment's state.</summary>
    private sealed record IndexJob(IdentityKey Owner, FeedName Feed, string? Path, Index.MediaState State);

    private sealed record Running(IdentityKey Identity, FolderLayout Layout, SqliteIndex Index, Channel<IndexJob> Queue, CancellationTokenSource Stop)
    {
        public System.Collections.Concurrent.ConcurrentDictionary<(IdentityKey, FeedName), int> Retries { get; } = new();

        public Task? Worker { get; set; }
    }
}
