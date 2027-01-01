// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Core.State;
using CoreRecord = BitBook.Core.Records.Record;

namespace BitBook.Daemon.Publishing;

/// <summary>
/// The post author's side of comments and reactions (SPEC §6.4, TODO 2.14): records a friend wrote into their outbox to
/// this user are copied <b>unchanged</b> into the own feed that holds the target post, each with an <c>origin</c> naming
/// the outbox chain and batch that carried it, and the friend's <c>devices.json</c> is copied to
/// <c>authors/&lt;friend&gt;.json</c> in <c>main</c>, so audience members who aren't the friend's friends can verify them.
/// Their edits and deletes of what was copied follow the same way. Only records the loader verified are copied, only
/// onto own posts, only from friends in the target feed's audience, and never over a removal (tombstone).
/// <para>
/// A friend isn't trusted with this feed (THREAT_MODEL A7): an edit or delete counts only for a copied record <b>they</b>
/// wrote, which the record here says, not the ID they name. And what one friend brings in an hour is limited
/// (<see cref="CopiesPerHour"/>, <see cref="CopyBytesPerHour"/>), as own feeds are never thinned out; the rest waits for
/// <see cref="CopyWaitingAsync"/>.
/// </para>
/// </summary>
/// <param name="options">The folder.</param>
/// <param name="writer">The single writer.</param>
/// <param name="clock">The clock the hourly limit goes by.</param>
/// <param name="logger">The log.</param>
public sealed partial class CommentCopier(DaemonOptions options, FeedWriter writer, TimeProvider clock, ILogger<CommentCopier> logger) : IDisposable
{
    /// <summary>The most records copied from one friend in an hour. Deletes aren't counted: each needs a copy to remove.</summary>
    public const int CopiesPerHour = 500;

    /// <summary>The most bytes of them.</summary>
    public const long CopyBytesPerHour = 8 * 1024 * 1024;

    /// <summary>The most copies in one batch, far below a batch's 1 MiB (SPEC §16).</summary>
    private const int CopiesPerBatch = 250;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<IdentityKey, List<(DateTimeOffset At, int Count, long Bytes)>> _copied = [];
    private readonly HashSet<IdentityKey> _waiting = [];
    private (IdentityKey Identity, Ed25519KeyPair Signer)? _running;

    /// <summary>Starts copying with an unlocked device.</summary>
    public void Start(DeviceSecrets secrets, IdentityKey identity)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        _running = (identity, Ed25519KeyPair.FromSeed(secrets.SigningSeed));
    }

    /// <summary>Stops copying and zeroes the key.</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _running?.Signer.Dispose();
            _running = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _running?.Signer.Dispose();
        _gate.Dispose();
    }

    /// <summary>Copies what's new in <paramref name="friend"/>'s outbox to this user. Returns how many records were copied.</summary>
    public async Task<int> CopyFromAsync(IdentityKey friend, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running is not { } running)
            {
                return 0;
            }

            return await CopyAsync(running.Identity, running.Signer, friend, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            LogCopyFailed(logger, friend, e);
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Copies what waited for the next hour (once every sync round).</summary>
    public async Task CopyWaitingAsync(CancellationToken cancellationToken)
    {
        IdentityKey[] waiting;
        lock (_waiting)
        {
            waiting = [.. _waiting];
        }

        foreach (IdentityKey friend in waiting)
        {
            await CopyFromAsync(friend, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> CopyAsync(IdentityKey self, Ed25519KeyPair signer, IdentityKey friend, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(options.Folder, self);
        FeedName inbox = FeedName.ChatTo(self);
        if (!FeedLoader.TryLoadDevices(layout, friend, out DeviceList? friendDevices, out _))
        {
            return 0;
        }

        // Everything taken from the outbox was verified again by the loader: its chain, its hash, its signature.
        LoadedFeed outbox = await FeedLoader.LoadAsync(layout, friend, inbox, friendDevices, null, cancellationToken).ConfigureAwait(false);
        Key32 outboxId = inbox.FeedId(friend);
        HashSet<string> verified = [.. outbox.Files.Select(f => f.Path)];
        List<(CoreRecord Record, string Path, byte[] Bytes, Origin Origin)> candidates = [];
        foreach (MergedFile file in outbox.Merge.Files.Values.Where(f => f.Version.Kind is "comment" or "reaction" or "edit" or "delete" && verified.Contains(f.Path)))
        {
            byte[] bytes = await File.ReadAllBytesAsync(layout.FileInFeed(friend, inbox, file.Path), cancellationToken).ConfigureAwait(false);
            if (RecordReader.TryRead(bytes, out CoreRecord? record, out _) && record.Author == friend)
            {
                candidates.Add((record, file.Path, bytes, new Origin(file.Origin.Signer, file.Origin.Seq, outboxId)));
            }
        }

        // Comments and reactions first, so an edit or delete in the same round finds what it changes.
        Dictionary<FeedName, FeedMergeResult> feeds = [];
        Dictionary<FeedName, List<FileWrite>> copies = [];
        Dictionary<FeedName, List<(FileWrite Delete, List<string> Gone)>> deletes = [];
        (int room, long bytesLeft) = Allowance(friend);
        bool left = false;
        foreach ((CoreRecord record, string path, byte[] bytes, Origin origin) in candidates.OrderBy(c => c.Record is EditRecord or DeleteRecord ? 1 : 0).ThenBy(c => c.Record.Id))
        {
            RecordTarget? target = record switch
            {
                CommentRecord c => c.Target.Author == self ? c.Target : null,
                ReactionRecord r => r.Target.Author == self ? r.Target : null,
                EditRecord e => e.Target.Author == friend ? e.Target : null,
                DeleteRecord d => d.Target.Author == friend ? d.Target : null,
                _ => null,
            };
            if (target is null)
            {
                continue;
            }

            // The feed that holds the post (for comments and reactions) or the copied record (for edits and deletes).
            FeedName? home = null;
            foreach (FeedName feed in FolderFeeds.Own(layout).Where(f => f.Kind is FeedKind.Main or FeedKind.Audience))
            {
                FeedMergeResult merged = feeds.TryGetValue(feed, out FeedMergeResult? m) ? m : feeds[feed] = FeedChains.MergeOwn(layout, feed);
                bool holds = record is CommentRecord or ReactionRecord
                    ? merged.Files.ContainsKey(RecordValidator.ExpectedPath(RecordKind.Post, target.Id)!)
                    : HoldsCopyOf(friend, layout, feed, merged, copies.GetValueOrDefault(feed), target.Id);
                if (holds)
                {
                    home = feed;
                    break;
                }
            }

            if (home is null || feeds[home].Files.ContainsKey(path) || feeds[home].Tombstones.Contains(path) || !IsInAudience(layout, self, home, friend))
            {
                continue;
            }

            List<FileWrite> list = copies.TryGetValue(home, out List<FileWrite>? l) ? l : copies[home] = [];
            FileWrite copy = new(path, PathKind(record), bytes, origin);
            if (record is DeleteRecord)
            {
                // A deleted comment leaves the feed too (SPEC §6.6): removed if it's here, never copied if it was about to be,
                // and then its delete isn't either (it would delete nothing).
                string[] copied = [.. CopyPaths(target.Id)];
                list.RemoveAll(c => copied.Contains(c.Path));
                List<string> gone = [.. copied.Where(feeds[home].Files.ContainsKey)];
                if (gone.Count > 0)
                {
                    (deletes.TryGetValue(home, out List<(FileWrite, List<string>)>? d) ? d : deletes[home] = []).Add((copy, gone));
                }
            }
            else if (list.Any(c => c.Path == path))
            {
                continue;
            }
            else if (room > 0 && bytesLeft >= bytes.Length)
            {
                room--;
                bytesLeft -= bytes.Length;
                list.Add(copy);
            }
            else
            {
                left = true;
            }
        }

        Wait(friend, left);
        if (copies.Values.All(c => c.Count == 0) && deletes.Count == 0)
        {
            return 0;
        }

        // The friend's current device list, for everyone who verifies the copies (SPEC §6.4); never an older one.
        string authorsPath = $"authors/{friend}.json";
        string heldAuthors = layout.FileInFeed(self, FeedName.Main, authorsPath);
        bool newer = !File.Exists(heldAuthors) || !DeviceList.TryParse(await File.ReadAllBytesAsync(heldAuthors, cancellationToken).ConfigureAwait(false), out DeviceList? held, out _)
            || held.Seq < friendDevices.Seq;
        if (newer)
        {
            await writer.PublishAsync(self, FeedName.Main, signer, [new FileWrite(authorsPath, "state", friendDevices.StoredBytes)], cancellationToken).ConfigureAwait(false);
        }

        int count = 0;
        foreach (FeedName feed in copies.Keys.Union(deletes.Keys))
        {
            // Deletes first: each goes in one batch with the removal it's for.
            foreach ((FileWrite Delete, List<string> Gone)[] some in (deletes.GetValueOrDefault(feed) ?? []).Chunk(CopiesPerBatch))
            {
                await writer.PublishAsync(self, feed, signer, [.. some.Select(d => d.Delete)], cancellationToken, removals: [.. some.SelectMany(d => d.Gone).Distinct()]).ConfigureAwait(false);
                count += some.Length;
            }

            foreach (FileWrite[] some in (copies.GetValueOrDefault(feed) ?? []).Chunk(CopiesPerBatch))
            {
                await writer.PublishAsync(self, feed, signer, some, cancellationToken).ConfigureAwait(false);
                Count(friend, some.Length, some.Sum(f => (long)f.Content.Length));
                count += some.Length;
            }
        }

        LogCopied(logger, count, friend);
        return count;
    }

    /// <summary>Where a copied comment or reaction with this ID would be.</summary>
    private static IEnumerable<string> CopyPaths(Ulid id) => new[] { RecordKind.Comment, RecordKind.Reaction }.Select(k => RecordValidator.ExpectedPath(k, id)!);

    /// <summary>
    /// Whether the feed holds (or is about to get) a copied comment or reaction with this ID <b>that
    /// <paramref name="friend"/> wrote</b>. Anyone who sees the post can read everyone's IDs, so an ID alone proves nothing.
    /// A copy whose file isn't here yet (another own device made it) is looked at again with the next copying.
    /// </summary>
    private static bool HoldsCopyOf(IdentityKey friend, FolderLayout layout, FeedName feed, FeedMergeResult merged, List<FileWrite>? planned, Ulid id)
    {
        foreach (string path in CopyPaths(id))
        {
            if (planned?.Any(p => p.Path == path) == true)
            {
                return true;
            }

            string file = layout.FileInFeed(layout.Owner, feed, path);
            if (merged.Files.ContainsKey(path) && File.Exists(file) && RecordReader.TryRead(File.ReadAllBytes(file), out CoreRecord? held, out _) && held.Author == friend)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>How much more may be copied from a friend this hour.</summary>
    private (int Records, long Bytes) Allowance(IdentityKey friend)
    {
        if (!_copied.TryGetValue(friend, out List<(DateTimeOffset At, int Count, long Bytes)>? made))
        {
            return (CopiesPerHour, CopyBytesPerHour);
        }

        made.RemoveAll(m => clock.GetUtcNow() - m.At >= TimeSpan.FromHours(1));
        return (CopiesPerHour - made.Sum(m => m.Count), CopyBytesPerHour - made.Sum(m => m.Bytes));
    }

    private void Count(IdentityKey friend, int records, long bytes) =>
        (_copied.TryGetValue(friend, out List<(DateTimeOffset, int, long)>? made) ? made : _copied[friend] = []).Add((clock.GetUtcNow(), records, bytes));

    private void Wait(IdentityKey friend, bool left)
    {
        bool first;
        lock (_waiting)
        {
            first = left ? _waiting.Add(friend) : _waiting.Remove(friend) && false;
        }

        if (first)
        {
            LogWaits(logger, friend, CopiesPerHour);
        }
    }

    /// <summary>Whether the friend may see the feed at all (its current <c>audience.json</c>).</summary>
    private static bool IsInAudience(FolderLayout layout, IdentityKey self, FeedName feed, IdentityKey friend)
    {
        string path = layout.FileInFeed(self, feed, "audience.json");
        return File.Exists(path) && AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out _) && audience.Members.Contains(friend);
    }

    private static string PathKind(CoreRecord record)
    {
        return record switch
        {
            CommentRecord => "comment",
            ReactionRecord => "reaction",
            EditRecord => "edit",
            _ => "delete",
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Copied {Count} comments, reactions or changes from {Friend}.")]
    private static partial void LogCopied(ILogger logger, int count, IdentityKey friend);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Friend} sent more comments than are taken in an hour ({Limit}): the rest waits.")]
    private static partial void LogWaits(ILogger logger, IdentityKey friend, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Copying from {Friend}'s outbox failed.")]
    private static partial void LogCopyFailed(ILogger logger, IdentityKey friend, Exception exception);
}
