// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Net;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Lets the blob store forget what the folder no longer holds (TODO 5.42): a friend's deleted post, what retention
/// removed, replaced state documents, and whatever an interrupted read left. The store is a cache of the folder (SPEC §4):
/// each blob in it should be a file that's there.
/// </summary>
/// <remarks>
/// <b>It can't lose data:</b> it only ever drops blobs, never touches the folder, and the store never deletes a file it only
/// points at. A blob dropped by mistake is served again after the next start. Two things keep even that from happening:
/// <b>whatever is on disk stays</b>, whether or not a batch names it (a sync places files before their batch), and a blob
/// goes only when <b>two sweeps in a row</b> found no file for it (a download is in the store before its file is on disk).
/// </remarks>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="clock">The clock.</param>
/// <param name="logger">Logging.</param>
public sealed partial class BlobSweep(DaemonOptions options, TimeProvider clock, ILogger<BlobSweep> logger) : IAsyncDisposable
{
    /// <summary>After a start, when there's the most to do: the first sweep, which only marks.</summary>
    private static readonly TimeSpan First = TimeSpan.FromMinutes(10);

    /// <summary>Then the second: soon enough for a computer that's on for an hour or two a day.</summary>
    private static readonly TimeSpan Second = TimeSpan.FromHours(1);

    /// <summary>The most hashes in one call to the blob store.</summary>
    private const int DropAtOnce = 1000;

    private readonly Lock _lock = new();
    private HashSet<HashValue> _marked = [];
    private (CancellationTokenSource Stop, Task Loop)? _running;

    /// <summary>Starts the sweeps: ten minutes after the start, an hour later, then every <paramref name="interval"/>.</summary>
    public void Start(INetworkTransport network, IdentityKey identity, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(network);
        lock (_lock)
        {
            if (_running is not null)
            {
                return;
            }

            _marked = [];
            CancellationTokenSource stop = new();
            CancellationToken token = stop.Token;
            _running = (stop, Task.Run(
                async () =>
                {
                    int round = 0;
                    await LongRunning.RepeatAsync("the blob store's sweep", async ct =>
                    {
                        if (round++ == 0)
                        {
                            return First;
                        }

                        await SweepAsync(network, identity, ct).ConfigureAwait(false);
                        return round == 2 ? Second : interval;
                    }, interval, clock, logger, token).ConfigureAwait(false);
                },
                CancellationToken.None));
        }
    }

    /// <summary>Stops them.</summary>
    public async Task StopAsync()
    {
        (CancellationTokenSource Stop, Task Loop)? running;
        lock (_lock)
        {
            (running, _running) = (_running, null);
        }

        if (running is { } r)
        {
            await r.Stop.CancelAsync().ConfigureAwait(false);
            await r.Loop.ConfigureAwait(false);
            r.Stop.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>One sweep: drops the blobs without a file that the sweep before found too, and marks the others. Returns how many went.</summary>
    public async Task<int> SweepAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);

        // The store first, then the folder: what arrives in between is in neither list, or in both.
        IReadOnlyList<HashValue> kept = await network.ListBlobsAsync(cancellationToken).ConfigureAwait(false);
        FolderLayout layout = new(options.Folder, identity);
        HashSet<HashValue> held = [];
        foreach ((IdentityKey owner, FeedName feed) in FolderFeeds.Own(layout).Concat(FolderFeeds.Mirrors(layout)).Select(f => (identity, f)).Concat(FolderFeeds.Received(layout)).ToList())
        {
            await AddHeldAsync(layout, owner, feed, held, cancellationToken).ConfigureAwait(false);
        }

        HashSet<HashValue> unneeded = [.. kept.Where(h => !held.Contains(h))];
        HashValue[] gone = [.. unneeded.Where(_marked.Contains)];
        foreach (HashValue[] some in gone.Chunk(DropAtOnce))
        {
            await network.DropAsync(some, cancellationToken).ConfigureAwait(false);
        }

        unneeded.ExceptWith(gone);
        _marked = unneeded;
        if (gone.Length > 0)
        {
            LogSwept(logger, gone.Length, kept.Count);
        }

        return gone.Length;
    }

    /// <summary>
    /// Adds the blob of every file on disk in a feed's directory. Content never changes, so its hash comes from the manifest;
    /// the rest (batches, state documents, what no batch names yet) is small or rare, and hashed.
    /// </summary>
    private static async Task AddHeldAsync(FolderLayout layout, IdentityKey owner, FeedName feed, HashSet<HashValue> held, CancellationToken cancellationToken)
    {
        string directory = layout.FeedDirectory(owner, feed);
        if (!Directory.Exists(directory))
        {
            return;
        }

        FeedMergeResult merged = FeedChains.Merge(owner, feed, FeedChains.ReadHeld(directory));
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            if (merged.Files.TryGetValue(path, out MergedFile? content))
            {
                held.Add(content.Version.Hash);
                continue;
            }

            try
            {
                held.Add((await BlobHasher.HashFileAsync(file, cancellationToken).ConfigureAwait(false)).Hash);
            }
            catch (IOException) when (!File.Exists(file))
            {
                // Removed or replaced since the directory was read.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The blob store let go of {Gone} of {Kept} blobs: the folder no longer has those files.")]
    private static partial void LogSwept(ILogger logger, int gone, int kept);
}
