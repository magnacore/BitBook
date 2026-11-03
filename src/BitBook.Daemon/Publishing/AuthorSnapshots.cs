// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Daemon.Devices;
using BitBook.Net;

namespace BitBook.Daemon.Publishing;

/// <summary>What a snapshot run did.</summary>
/// <param name="Written">Snapshot batches written, one per feed at most.</param>
/// <param name="Pruned">Old batches of this device's chains removed.</param>
public sealed record SnapshotRun(int Written, int Pruned);

/// <summary>
/// Author snapshots and author retention (SPEC §8.1, §13, TODO 3.6), in the own feeds this device writes:
/// <list type="bullet">
/// <item>once this device's chain has batches after its last snapshot, and that snapshot (or the chain's first batch) is
/// older than <c>retention.snapshot_interval_days</c>, a snapshot of the whole feed is appended: every file and removal
/// the merge of all the owner's chains knows, so a reader can start from it (SPEC §8.4 step 2);</item>
/// <item>then the chain is pruned below its previous snapshot, from the folder and the blob store. One interval of
/// history stays for readers who are a little behind; those further behind start from a snapshot.</item>
/// </list>
/// Only <c>full</c> devices write snapshots: other roles' chains may carry only their own documents (SPEC §3.2, E4).
/// Friends' feeds are never touched (receiver retention is <see cref="Sync.Retention"/>).
/// </summary>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="writer">The folder's writer.</param>
/// <param name="own">This identity's device list.</param>
/// <param name="clock">The clock.</param>
/// <param name="logger">Logging.</param>
public sealed partial class AuthorSnapshots(DaemonOptions options, FeedWriter writer, OwnDevices own, TimeProvider clock, ILogger<AuthorSnapshots> logger) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;

    /// <summary>
    /// Runs once <paramref name="ready"/> completes (the file watcher's first check), then every
    /// <paramref name="check"/>, until <see cref="StopAsync"/>. The loop owns <paramref name="signer"/> and disposes it.
    /// </summary>
    /// <param name="self">This identity.</param>
    /// <param name="signer">This device's signing key.</param>
    /// <param name="every">How old the last snapshot may get (<c>retention.snapshot_interval_days</c>).</param>
    /// <param name="check">How often that's checked.</param>
    /// <param name="network">The network, whose blob store stops serving pruned batches.</param>
    /// <param name="ready">When to start.</param>
    public void Start(IdentityKey self, Ed25519KeyPair signer, TimeSpan every, TimeSpan check, INetworkTransport network, Task ready)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(ready);
        lock (_lock)
        {
            if (_loop is not null)
            {
                signer.Dispose();
                return;
            }

            _stop = new CancellationTokenSource();
            CancellationToken token = _stop.Token;
            _loop = Task.Run(() => LoopAsync(self, signer, every, check, network, ready, token), CancellationToken.None);
        }
    }

    /// <summary>Stops the loop (a snapshot being written is finished first).</summary>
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

    /// <summary>Runs once: a snapshot in every own feed that's due, then pruning below the previous one.</summary>
    /// <param name="self">This identity.</param>
    /// <param name="signer">This device's signing key.</param>
    /// <param name="every">How old the last snapshot may get.</param>
    /// <param name="network">The network, whose blob store stops serving pruned batches, if running.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public async Task<SnapshotRun> RunAsync(IdentityKey self, Ed25519KeyPair signer, TimeSpan every, INetworkTransport? network, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signer);
        FolderLayout layout = new(options.Folder, self);
        DeviceList devices = own.Current;
        SigningKey signing = new(signer.PublicKey);
        if (devices.FindBySigning(signing) is not { IsRevoked: false, Role: DeviceRole.Full })
        {
            return new SnapshotRun(0, 0);
        }

        int written = 0;
        int pruned = 0;
        foreach (FeedName feed in FolderFeeds.Own(layout).ToList())
        {
            if (!FeedChains.ReadHeld(layout.FeedDirectory(self, feed)).TryGetValue(signing, out List<HeldBatch>? chain) || chain.Count == 0)
            {
                continue;
            }

            Batch tip = chain[^1].Batch;
            Batch? previous = chain.LastOrDefault(b => b.Batch.Snapshot is not null)?.Batch;
            if (tip.Snapshot is not null || (previous ?? chain[0].Batch).Time + every > clock.GetUtcNow())
            {
                continue;
            }

            LoadedFeed loaded = await FeedLoader.LoadAsync(layout, self, feed, devices, null, cancellationToken).ConfigureAwait(false);
            if (loaded.Problems.FirstOrDefault(p => p.Path.StartsWith(".manifest/", StringComparison.Ordinal)) is LoadProblem problem)
            {
                // A chain that doesn't load cleanly isn't summed up, let alone pruned: the user's data comes first.
                LogSkipped(logger, feed.Name, $"{problem.Path}: {problem.Reason}");
                continue;
            }

            // A state document's current version is the one in the folder (this device resolved it there).
            Dictionary<string, HashValue> onDisk = loaded.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.Ordinal);
            List<MergedFile> current = [.. loaded.Merge.StateCandidates
                .Select(c => c.Value.FirstOrDefault(v => onDisk.TryGetValue(c.Key, out HashValue hash) && v.Version.Hash == hash))
                .OfType<MergedFile>()];
            SnapshotManifest manifest = loaded.Merge.ToSnapshot(current);
            PublishedBatch? snapshot = await writer.PublishSnapshotAsync(self, feed, signer, manifest, devices, tip.Seq, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                // A batch was published meanwhile: the next run sums it up too.
                continue;
            }

            written++;
            LogWritten(logger, feed.Name, snapshot.Batch.Seq, manifest.Files.Count);
            if (previous is not null)
            {
                PrunedChain removed = await writer.PruneOwnChainAsync(self, feed, signing, previous.Seq, cancellationToken).ConfigureAwait(false);
                pruned += removed.Batches;
                if (network is not null && removed.Hashes.Count > 0)
                {
                    await network.DropAsync(removed.Hashes, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return new SnapshotRun(written, pruned);
    }

    private async Task LoopAsync(IdentityKey self, Ed25519KeyPair signer, TimeSpan every, TimeSpan check, INetworkTransport network, Task ready, CancellationToken cancellationToken)
    {
        using (signer)
        {
            try
            {
                await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await RunAsync(self, signer, every, network, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NetworkException)
                    {
                        // A file in use, a chain that changed meanwhile, or a manifest over its limits: the next run tries again.
                        LogRunFailed(logger, e);
                    }

                    await Task.Delay(check, clock, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote snapshot {Seq} of {Feed} ({Files} files).")]
    private static partial void LogWritten(ILogger logger, string feed, long seq, int files);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No snapshot of {Feed}: {Reason}.")]
    private static partial void LogSkipped(ILogger logger, string feed, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A snapshot run stopped early; the next one tries again.")]
    private static partial void LogRunFailed(ILogger logger, Exception exception);
}
