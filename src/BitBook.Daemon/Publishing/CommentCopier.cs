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
/// </summary>
public sealed partial class CommentCopier(DaemonOptions options, FeedWriter writer, ILogger<CommentCopier> logger) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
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
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogCopyFailed(logger, friend, e);
            return 0;
        }
        finally
        {
            _gate.Release();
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
        Dictionary<FeedName, List<string>> removals = [];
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
                    : HoldsCopy(merged, copies.GetValueOrDefault(feed), target.Id);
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
            if (list.All(c => c.Path != path))
            {
                list.Add(new FileWrite(path, PathKind(record), bytes, origin));
            }

            // A deleted comment leaves the feed too (SPEC §6.6): removed if it's here, never copied if it was about to be.
            if (record is DeleteRecord)
            {
                foreach (string copied in new[] { RecordKind.Comment, RecordKind.Reaction }.Select(k => RecordValidator.ExpectedPath(k, target.Id)!))
                {
                    list.RemoveAll(c => c.Path == copied);
                    if (feeds[home].Files.ContainsKey(copied))
                    {
                        List<string> gone = removals.TryGetValue(home, out List<string>? r) ? r : removals[home] = [];
                        gone.Add(copied);
                    }
                }
            }
        }

        if (copies.Count == 0)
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

        foreach ((FeedName feed, List<FileWrite> files) in copies)
        {
            await writer.PublishAsync(self, feed, signer, files, cancellationToken, removals: removals.GetValueOrDefault(feed)).ConfigureAwait(false);
        }

        int count = copies.Values.Sum(c => c.Count);
        LogCopied(logger, count, friend);
        return count;
    }

    private static bool HoldsCopy(FeedMergeResult merged, List<FileWrite>? planned, Ulid id)
    {
        string comment = RecordValidator.ExpectedPath(RecordKind.Comment, id)!;
        string reaction = RecordValidator.ExpectedPath(RecordKind.Reaction, id)!;
        return merged.Files.ContainsKey(comment) || merged.Files.ContainsKey(reaction) || planned?.Any(p => p.Path == comment || p.Path == reaction) == true;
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Copying from {Friend}'s outbox failed.")]
    private static partial void LogCopyFailed(ILogger logger, IdentityKey friend, Exception exception);
}
