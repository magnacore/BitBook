// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Records;
using BitBook.Daemon.Publishing;
using BitBook.Index;
using CoreRecord = BitBook.Core.Records.Record;

namespace BitBook.Daemon.Watching;

/// <summary>
/// The file watcher (SPEC §4.2, TODO 2.8): the folder belongs to the daemon, so a change made by hand becomes what the
/// person meant, published properly, and the folder is brought back in line with its batches.
/// <list type="bullet">
/// <item>Own <c>main</c> and <c>aud-*</c>: an edited record becomes an <c>edit</c> (the signed original is put back), a
/// deleted record a <c>delete</c>, a deleted or changed attachment an edit of its post, an edited <c>profile.md</c> a new
/// profile version (SPEC §6.5, §6.6). Others' comments removed from the feed are removed (moderation).</item>
/// <item>Files that can't change by hand (state documents, events, edit and delete records, the self feed, own chat
/// outboxes): put back from <c>.local/originals/</c>; the changed copy goes to <c>.local/quarantine/</c>.</item>
/// <item>Friends' feeds: a removed or changed file is a local purge (<see cref="PurgeList"/>).</item>
/// </list>
/// Changes are noticed by a file-system watcher (after a quiet period, so an editor's save is complete) and by a full,
/// verifying check of every feed at unlock (changes made while the daemon wasn't running). Nothing is ever deleted:
/// what leaves a feed goes to <c>.local/trash/</c> or <c>.local/quarantine/</c>.
/// </summary>
public sealed partial class FolderWatcher : IAsyncDisposable
{
    private readonly DaemonOptions _options;
    private readonly FeedWriter _writer;
    private readonly Devices.OwnDevices _own;
    private readonly Sync.FeedIndexer _indexer;
    private readonly TimeProvider _clock;
    private readonly ILogger<FolderWatcher> _logger;

    /// <summary>What failures are logged as.</summary>
    private const string Work = "watching the folder";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Running? _running;

    /// <summary>
    /// Creates the watcher and subscribes it to the writer (own batches update its baselines). Friends' feeds use the
    /// index as their baseline: what was there when the feed was last indexed.
    /// </summary>
    public FolderWatcher(DaemonOptions options, FeedWriter writer, Sync.FeedIndexer indexer, PurgeList purged, Devices.OwnDevices own, DaemonTimings timings, TimeProvider clock, ILogger<FolderWatcher> logger)
    {
        _own = own ?? throw new ArgumentNullException(nameof(own));
        ArgumentNullException.ThrowIfNull(timings);
        Quiet = timings.WatchQuiet;
        FullCheckInterval = timings.FullCheck;
        Purged = purged ?? throw new ArgumentNullException(nameof(purged));
        _indexer = indexer ?? throw new ArgumentNullException(nameof(indexer));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writer.Subscribe(OnPublishedAsync);
    }

    /// <summary>A hand change was handled.</summary>
    public event EventHandler<HandChange>? Changed;

    /// <summary>Completes once every feed was checked after unlock, so local purges are known before anything is fetched.</summary>
    public Task InitialCheck => _running?.Ready.Task ?? Task.CompletedTask;

    /// <summary>Friends' files purged by hand.</summary>
    public PurgeList Purged { get; }

    /// <summary>How long a feed must be quiet before its changes are handled (an editor's save is several writes).</summary>
    public TimeSpan Quiet { get; }

    /// <summary>
    /// How long an emptied file is left alone: 30 seconds. Programs save by emptying a file and then writing it, and on a busy
    /// computer the two can lie apart. Taken for an edit, the empty file would be replaced and the person's text lost (TODO 5.36).
    /// </summary>
    public TimeSpan EmptiedQuiet => Quiet * 15;

    /// <summary>How often every feed is checked in full anyway (file-system events can be lost or unavailable).</summary>
    public TimeSpan FullCheckInterval { get; }

    /// <summary>Starts watching with an unlocked device, checking every feed once.</summary>
    public async Task StartAsync(DeviceSecrets secrets, IdentityKey identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        FolderLayout layout = new(_options.Folder, identity);
        Running running = new(identity, layout, Ed25519KeyPair.FromSeed(secrets.SigningSeed), new CancellationTokenSource());
        foreach (string root in new[] { "feeds", "chats" })
        {
            string directory = Path.Combine(_options.Folder, root);
            Directory.CreateDirectory(directory);
            FileSystemWatcher watcher = new(directory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += (_, e) => Touch(running, e.FullPath);
            watcher.Created += (_, e) => Touch(running, e.FullPath);
            watcher.Deleted += (_, e) => Touch(running, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                Touch(running, e.OldFullPath);
                Touch(running, e.FullPath);
            };
            watcher.Error += (_, _) => TouchAll(running, full: true); // overflow: look at everything again
            try
            {
                watcher.EnableRaisingEvents = true;
                running.Watchers.Add(watcher);
            }
            catch (IOException e)
            {
                // For example the system's limit on inotify instances: the periodic full check still finds changes.
                watcher.Dispose();
                LogNoEvents(_logger, directory, e);
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _running = running;
        }
        finally
        {
            _gate.Release();
        }

        running.Loop = Task.Run(() => LoopAsync(running, running.Stop.Token), CancellationToken.None);
    }

    /// <summary>Stops watching.</summary>
    public async Task StopAsync()
    {
        Running? running;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            running = _running;
            _running = null;
        }
        finally
        {
            _gate.Release();
        }

        if (running is null)
        {
            return;
        }

        foreach (FileSystemWatcher watcher in running.Watchers)
        {
            watcher.Dispose();
        }

        await running.Stop.CancelAsync().ConfigureAwait(false);
        if (running.Loop is not null)
        {
            await running.Loop.ConfigureAwait(false);
        }

        running.Stop.Dispose();
        running.Signer.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>Checks every feed now, fully (tests and the unlock check use this path too).</summary>
    internal Task CheckAllNowAsync(CancellationToken cancellationToken)
    {
        return CheckAllAsync(_running ?? throw new InvalidOperationException("Not running."), cancellationToken);
    }

    private async Task CheckAllAsync(Running running, CancellationToken cancellationToken)
    {
        foreach (FeedTarget target in Targets(running).ToList())
        {
            // One feed that can't be read now leaves the others their check.
            await LongRunning.TryAsync(Work, () => CheckAsync(running, target, full: true, cancellationToken), _logger, cancellationToken).ConfigureAwait(false);
        }
    }

    private void Touch(Running running, string fullPath)
    {
        FeedTarget? target = TargetOf(running, fullPath);
        if (target is not null)
        {
            running.Dirty[target.Key] = (_clock.GetUtcNow(), running.Dirty.TryGetValue(target.Key, out (DateTimeOffset At, bool Full) was) && was.Full);
        }
    }

    /// <summary>
    /// Marks every feed for a check. Even a full check waits out the quiet period: an editor may be in the middle of
    /// saving, and a half-written file must never be taken for what the person meant.
    /// </summary>
    private void TouchAll(Running running, bool full = false)
    {
        foreach (FeedTarget target in Targets(running))
        {
            running.Dirty[target.Key] = (_clock.GetUtcNow(), full);
        }
    }

    private async Task LoopAsync(Running running, CancellationToken cancellationToken)
    {
        TimeSpan tick = Quiet / 4 > TimeSpan.FromMilliseconds(20) ? Quiet / 4 : TimeSpan.FromMilliseconds(20);
        DateTimeOffset nextFull = _clock.GetUtcNow() + FullCheckInterval;

        // First, everything that changed while the daemon wasn't watching (SPEC §4.2).
        await LongRunning.TryAsync(Work, () => CheckAllAsync(running, cancellationToken), _logger, cancellationToken).ConfigureAwait(false);
        running.Ready.TrySetResult();

        // A folder that changes under the watcher's feet never stops the watching: the next full check sees what a failed one missed.
        await LongRunning.RepeatAsync(Work, async ct =>
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (now >= nextFull)
            {
                TouchAll(running, full: true);
                nextFull = now + FullCheckInterval;
            }

            foreach ((string key, (DateTimeOffset at, bool full)) in running.Dirty.ToArray())
            {
                if (now - at < Quiet || !running.Dirty.TryRemove(new KeyValuePair<string, (DateTimeOffset, bool)>(key, (at, full))))
                {
                    continue;
                }

                FeedTarget? target = Targets(running).FirstOrDefault(t => t.Key == key);
                if (target is not null)
                {
                    await CheckAsync(running, target, full, ct).ConfigureAwait(false);
                }
            }

            return tick;
        }, tick, _clock, _logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks at one feed: a cheap size-and-time comparison with its baseline first (unless <paramref name="full"/>), then a
    /// full verifying load if anything known was changed or removed, and acts on what the load finds.
    /// </summary>
    private async Task CheckAsync(Running running, FeedTarget target, bool full, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running != running)
            {
                return;
            }

            // A check must not overlap a write: what it sees would be half a batch (FeedWriter.Version).
            long version = _writer.Version;
            if (version % 2 != 0)
            {
                running.Dirty[target.Key] = (_clock.GetUtcNow(), full);
                return;
            }

            string directory = Path.Combine(_options.Folder, target.Key);
            IReadOnlyList<FeedFile>? baseline = target.Role == FeedRole.Received
                ? await _indexer.FilesAsync(target.Owner, target.Feed, cancellationToken).ConfigureAwait(false)
                : running.Baselines.GetValueOrDefault(target.Key);
            if (!full && baseline is not null)
            {
                FeedDrift drift = FolderReconciler.Compare(baseline, FolderReconciler.Scan(directory));

                // In an own feed, a new file is this daemon's own write (already in the baseline) or a stray nobody vouches
                // for. In a friend's feed the baseline is the index, which leaves out a file that failed verification: a
                // file changed by hand there looks "new", so any difference is looked at.
                if (target.Role == FeedRole.Received ? !drift.IsDirty : drift.Removed.Count == 0 && drift.Changed.Count == 0)
                {
                    return;
                }
            }

            DeviceList? ownerDevices = target.Owner == running.Identity ? _own.Current : PeerDevices(running, target.Owner);
            if (ownerDevices is null)
            {
                return;
            }

            LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, target.Owner, target.Feed, ownerDevices, null, cancellationToken).ConfigureAwait(false);
            if (_writer.Version != version)
            {
                running.Dirty[target.Key] = (_clock.GetUtcNow(), full);
                return;
            }

            // The check at unlock has no events to wait for, and a save can begin just as the quiet period ends (TODO 5.29).
            if (target.Role != FeedRole.Received && IsBeingChanged(running, target, loaded))
            {
                running.Dirty[target.Key] = (_clock.GetUtcNow(), true);
                return;
            }

            bool acted = target.Role switch
            {
                FeedRole.OwnIntents => await HandleOwnAsync(running, target, loaded, intents: true, cancellationToken).ConfigureAwait(false),
                FeedRole.OwnRestoreOnly => await HandleOwnAsync(running, target, loaded, intents: false, cancellationToken).ConfigureAwait(false),
                _ => HandleReceived(running, target, loaded, baseline),
            };
            running.Baselines[target.Key] = loaded.Files;
            if (acted)
            {
                // Look again from scratch: more may have changed meanwhile, and a baseline taken now could hide it.
                running.Dirty[target.Key] = (_clock.GetUtcNow(), true);
            }

            if (target.Owner == running.Identity && !acted)
            {
                KeepOriginals(running, target, loaded);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            LogCheckFailed(_logger, target.Key, e);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Whether something found missing or changed was so until less than a quiet period ago: a save may still be going on,
    /// and acting on half of it would lose the rest. A missing file has no time of its own, so its folder's counts.
    /// </summary>
    private bool IsBeingChanged(Running running, FeedTarget target, LoadedFeed loaded)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        foreach (string path in loaded.Missing.Concat(loaded.Problems.Select(p => p.Path).Where(p => IsExpected(loaded, p))).Distinct(StringComparer.Ordinal))
        {
            FileSystemInfo changed = new FileInfo(running.Layout.FileInFeed(target.Owner, target.Feed, path));
            while (!changed.Exists && Path.GetDirectoryName(changed.FullName) is string parent)
            {
                changed = new DirectoryInfo(parent);
            }

            // A time in the future (another clock) says nothing about now, so it doesn't hold the check up for ever.
            if ((now - changed.LastWriteTimeUtc).Duration() < (changed is FileInfo { Length: 0 } ? EmptiedQuiet : Quiet))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> HandleOwnAsync(Running running, FeedTarget target, LoadedFeed loaded, bool intents, CancellationToken cancellationToken)
    {
        bool acted = false;
        foreach (string path in loaded.Missing)
        {
            acted |= await OnMissingAsync(running, target, loaded, path, intents, cancellationToken).ConfigureAwait(false);
        }

        foreach (string path in loaded.Problems.Select(p => p.Path).Distinct(StringComparer.Ordinal).Where(p => IsExpected(loaded, p)))
        {
            if (File.Exists(running.Layout.FileInFeed(target.Owner, target.Feed, path)))
            {
                acted |= await OnModifiedAsync(running, target, loaded, path, intents, cancellationToken).ConfigureAwait(false);
            }
        }

        return acted;
    }

    private async Task<bool> OnMissingAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, bool intents, CancellationToken cancellationToken)
    {
        if (intents && loaded.Merge.Files.TryGetValue(path, out MergedFile? file))
        {
            switch (file.Version.Kind)
            {
                case "post" or "comment" or "reaction":
                    return await DeleteRecordAsync(running, target, loaded, path, cancellationToken).ConfigureAwait(false);
                case "media" or "thumb":
                    return await RemoveAttachmentAsync(running, target, loaded, path, cancellationToken).ConfigureAwait(false);
            }
        }

        return await RestoreAsync(running, target, loaded, path, setAside: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> OnModifiedAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, bool intents, CancellationToken cancellationToken)
    {
        if (intents && loaded.Merge.Files.TryGetValue(path, out MergedFile? file))
        {
            switch (file.Version.Kind)
            {
                case "post" or "comment" or "edit":
                    return await EditRecordAsync(running, target, loaded, path, file, cancellationToken).ConfigureAwait(false);
                case "media":
                    return await ReplaceAttachmentAsync(running, target, loaded, path, cancellationToken).ConfigureAwait(false);
                case "thumb":
                    return await RemoveAttachmentAsync(running, target, loaded, path, cancellationToken).ConfigureAwait(false);
            }
        }

        if (intents && path == "profile.md")
        {
            return await UpdateProfileAsync(running, target, loaded, cancellationToken).ConfigureAwait(false);
        }

        return await RestoreAsync(running, target, loaded, path, setAside: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A record's text was edited: publish an <c>edit</c> of its root record, then put the original back.</summary>
    private async Task<bool> EditRecordAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, MergedFile file, CancellationToken cancellationToken)
    {
        string full = running.Layout.FileInFeed(target.Owner, target.Feed, path);
        byte[] changed = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);
        CoreRecord? original = ReadOriginal(file.Version.Hash);
        RecordTarget? root = original switch
        {
            EditRecord edit => edit.Target,
            null => null,
            _ => new RecordTarget(original.Author, original.Id),
        };
        CoreRecord? rootRecord = original is EditRecord ? FindView(loaded, root!)?.Record : original;
        if (root is null || rootRecord is null || root.Author != running.Identity)
        {
            // Someone else's record, or one this device can't trace: never edited in anyone's name.
            return await RestoreAsync(running, target, loaded, path, setAside: true, cancellationToken).ConfigureAwait(false);
        }

        string? body = HandEdits.Body(changed);
        if (body is null || Encoding.UTF8.GetByteCount(body) > Limits.PostBodyBytes)
        {
            await SetAsideAsync(target, path, changed, cancellationToken).ConfigureAwait(false);
            await _writer.RestoreAsync(target.Owner, target.Feed, path, file.Version.Hash, cancellationToken).ConfigureAwait(false);
            Raise(target, path, HandChangeKind.SetAside, body is null ? "The front matter was opened but never closed, so the new text couldn't be found." : "The new text is longer than 64 KiB.");
            return true;
        }

        (string currentBody, IReadOnlyList<Attachment> attachments) = Effective(loaded, rootRecord);
        if (body != currentBody)
        {
            await PublishEditAsync(running, target, root, attachments, body, [], [], cancellationToken).ConfigureAwait(false);
        }

        await _writer.RestoreAsync(target.Owner, target.Feed, path, file.Version.Hash, cancellationToken).ConfigureAwait(false);
        Raise(target, path, body != currentBody ? HandChangeKind.Edited : HandChangeKind.Restored, string.Empty);
        return true;
    }

    /// <summary>
    /// A record file was deleted: publish a <c>delete</c> (an own record) or just a removal (someone else's comment in
    /// this feed: moderation). Either way the record and its media (<c>media/YYYY/MM/&lt;ULID&gt;/</c>) leave the feed.
    /// </summary>
    private async Task<bool> DeleteRecordAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, CancellationToken cancellationToken)
    {
        MergedFile file = loaded.Merge.Files[path];
        CoreRecord? record = ReadOriginal(file.Version.Hash);
        Ulid? id = record?.Id ?? (Ulid.TryParse(Path.GetFileNameWithoutExtension(path), out Ulid parsed) ? parsed : null);
        IdentityKey? author = record?.Author ?? (file.Version.Kind == "post" ? running.Identity : null);
        List<string> removals = [path];
        if (id is Ulid recordId)
        {
            string media = $"media/{FeedPaths.YearMonth(recordId)}/{recordId}/";
            removals.AddRange(loaded.Merge.Files.Keys.Where(p => p.StartsWith(media, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        }

        List<FileWrite> files = [];
        bool own = author == running.Identity && id is not null;
        if (own)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            Ulid deleteId = Ulid.New(now);
            byte[] delete = RecordWriter.Delete(new RecordHeader(deleteId, running.Identity, now), new RecordTarget(running.Identity, id!.Value), running.Signer);
            files.Add(new FileWrite(RecordValidator.ExpectedPath(RecordKind.Delete, deleteId)!, "delete", delete));
        }

        await _writer.PublishAsync(target.Owner, target.Feed, running.Signer, files, cancellationToken, removals: removals).ConfigureAwait(false);
        Raise(target, path, HandChangeKind.Deleted, own ? string.Empty : "Someone else's record, removed from your feed.");
        return true;
    }

    /// <summary>An attachment (or its thumbnail) was deleted or its thumbnail changed: edit the post without it.</summary>
    private async Task<bool> RemoveAttachmentAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, CancellationToken cancellationToken)
    {
        (RecordView? view, Attachment? attachment) = FindAttachment(loaded, path);
        if (view is null || attachment is null || view.Record.Author != running.Identity)
        {
            await _writer.PublishAsync(target.Owner, target.Feed, running.Signer, [], cancellationToken, removals: [path]).ConfigureAwait(false);
        }
        else
        {
            bool thumbOnly = attachment.Thumb == path;
            List<Attachment> kept = [.. view.Attachments.Where(a => a != attachment)];
            if (thumbOnly)
            {
                kept.Insert(view.Attachments.ToList().IndexOf(attachment), attachment with { Thumb = null });
            }

            List<string> removals = thumbOnly || attachment.Thumb is null ? [path] : [path, attachment.Thumb];
            await PublishEditAsync(running, target, new RecordTarget(view.Record.Author, view.Record.Id), kept, view.Body, [], removals, cancellationToken).ConfigureAwait(false);
        }

        Raise(target, path, HandChangeKind.AttachmentRemoved, string.Empty);
        return true;
    }

    /// <summary>An attachment was changed in place: the post is edited to carry the changed file under a new name.</summary>
    private async Task<bool> ReplaceAttachmentAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, CancellationToken cancellationToken)
    {
        (RecordView? view, Attachment? attachment) = FindAttachment(loaded, path);
        if (view is null || attachment is null || view.Record.Author != running.Identity)
        {
            return await RestoreAsync(running, target, loaded, path, setAside: true, cancellationToken).ConfigureAwait(false);
        }

        string full = running.Layout.FileInFeed(target.Owner, target.Feed, path);
        BlobHashes hashes = await BlobHasher.HashFileAsync(full, cancellationToken).ConfigureAwait(false);
        string name = Path.GetFileName(path);
        string replacement = FeedPaths.MediaPath(view.Record.Id, $"edited-{name}");
        for (int n = 2; loaded.Merge.Files.ContainsKey(replacement) || loaded.Merge.Tombstones.Contains(replacement); n++)
        {
            replacement = FeedPaths.MediaPath(view.Record.Id, $"edited-{n.ToString(CultureInfo.InvariantCulture)}-{name}");
        }

        Attachment changed = attachment with
        {
            Path = replacement,
            Thumb = null,
            Size = hashes.Size,
            FileHash = hashes.FileHash,
            Hash = hashes.Hash,
            Blob = hashes.IsSequence ? BlobKind.HashSeq : BlobKind.Raw,
            PartSize = hashes.PartSize,
        };
        List<Attachment> attachments = [.. view.Attachments.Select(a => a == attachment ? changed : a)];
        List<string> removals = attachment.Thumb is null ? [path] : [path, attachment.Thumb];
        await PublishEditAsync(running, target, new RecordTarget(view.Record.Author, view.Record.Id), attachments, view.Body, [new StagedFile(replacement, "media", full, hashes)], removals, cancellationToken)
            .ConfigureAwait(false);
        Raise(target, path, HandChangeKind.AttachmentReplaced, replacement);
        return true;
    }

    /// <summary><c>profile.md</c> was edited: publish the next version with the new name (if readable) and bio.</summary>
    private async Task<bool> UpdateProfileAsync(Running running, FeedTarget target, LoadedFeed loaded, CancellationToken cancellationToken)
    {
        byte[] changed = await File.ReadAllBytesAsync(running.Layout.FileInFeed(target.Owner, target.Feed, "profile.md"), cancellationToken).ConfigureAwait(false);

        // The edited file can't be read as a record, so the versions it replaces come from the kept originals.
        List<ProfileRecord> versions = [.. (loaded.Merge.StateCandidates.GetValueOrDefault("profile.md") ?? []).Select(v => ReadOriginal(v.Version.Hash)).OfType<ProfileRecord>()];
        ProfileRecord? current = versions.MaxBy(v => v.Seq);
        string? bio = HandEdits.Body(changed);
        string? name = HandEdits.Name(changed);
        if (name is null || Encoding.UTF8.GetByteCount(name) is < 1 or > Limits.NameBytes)
        {
            name = current?.Name;
        }

        if (current is null || name is null || bio is null || Encoding.UTF8.GetByteCount(bio) > Limits.BioBytes)
        {
            return await RestoreAsync(running, target, loaded, "profile.md", setAside: true, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset now = _clock.GetUtcNow();
        byte[] profile = RecordWriter.Profile(new RecordHeader(Ulid.New(now), running.Identity, now), current.Seq + 1, name, current.Avatar, bio, running.Signer);
        await _writer.PublishAsync(target.Owner, target.Feed, running.Signer, [new FileWrite("profile.md", "profile", profile)], cancellationToken).ConfigureAwait(false);
        Raise(target, "profile.md", HandChangeKind.ProfileUpdated, name);
        return true;
    }

    /// <summary>Puts a file back from its kept original; a changed copy is set aside first.</summary>
    private async Task<bool> RestoreAsync(Running running, FeedTarget target, LoadedFeed loaded, string path, bool setAside, CancellationToken cancellationToken)
    {
        string full = running.Layout.FileInFeed(target.Owner, target.Feed, path);
        List<MergedFile> versions = loaded.Merge.Files.TryGetValue(path, out MergedFile? content) ? [content]
            : loaded.Merge.StateCandidates.TryGetValue(path, out IReadOnlyList<MergedFile>? state) ? [.. state.Reverse()] : [];
        if (setAside && File.Exists(full))
        {
            await SetAsideAsync(target, path, await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }

        foreach (MergedFile version in versions)
        {
            if (await _writer.RestoreAsync(target.Owner, target.Feed, path, version.Version.Hash, cancellationToken).ConfigureAwait(false))
            {
                Raise(target, path, HandChangeKind.Restored, string.Empty);
                return true;
            }
        }

        if (setAside && File.Exists(full))
        {
            PatientFile.Delete(full); // its copy is in quarantine; the original comes back with a fetch (TODO 2.9)
            Raise(target, path, HandChangeKind.SetAside, "No kept original: it returns when it's fetched from another device.");
            return true;
        }

        if (running.GaveUp.Add($"{target.Key}/{path}"))
        {
            LogNoOriginal(_logger, target.Key, path);
        }

        return false;
    }

    /// <summary>A friend's file was removed or changed by hand: a local purge (the changed copy is set aside).</summary>
    /// <summary>
    /// A friend's file removed or changed by hand: a local purge. Only files that were there (the index's last view)
    /// count as removed, never media that wasn't downloaded yet, and nothing the owner removed (no longer expected).
    /// </summary>
    private bool HandleReceived(Running running, FeedTarget target, LoadedFeed loaded, IReadOnlyList<FeedFile>? indexed)
    {
        bool acted = false;
        HashSet<string> wasThere = indexed is null ? [] : [.. indexed.Select(f => f.Path)];
        IEnumerable<string> removed = loaded.Missing.Where(wasThere.Contains);
        IEnumerable<string> changed = loaded.Problems.Select(p => p.Path).Distinct(StringComparer.Ordinal)
            .Where(p => IsExpected(loaded, p) && File.Exists(running.Layout.FileInFeed(target.Owner, target.Feed, p)));
        foreach (string path in removed.Concat(changed).Distinct(StringComparer.Ordinal))
        {
            string full = running.Layout.FileInFeed(target.Owner, target.Feed, path);
            if (File.Exists(full))
            {
                string aside = QuarantinePath(target, path);
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                PatientFile.Move(full, aside);
                acted = true;
            }

            if (Purged.Add(target.Owner, target.Feed, path))
            {
                Raise(target, path, HandChangeKind.Purged, string.Empty);
                _indexer.Queue(target.Owner, target.Feed); // the index drops it, and with it this baseline entry
            }
        }

        return acted;
    }

    private async Task PublishEditAsync(
        Running running, FeedTarget target, RecordTarget root, IReadOnlyList<Attachment> attachments, string body, IReadOnlyList<StagedFile> staged, IReadOnlyList<string> removals,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        Ulid id = Ulid.New(now);
        byte[] edit = RecordWriter.Edit(new RecordHeader(id, running.Identity, now), root, attachments, body, running.Signer);
        await _writer.PublishAsync(target.Owner, target.Feed, running.Signer, [new FileWrite(RecordValidator.ExpectedPath(RecordKind.Edit, id)!, "edit", edit)], cancellationToken, staged, removals)
            .ConfigureAwait(false);
    }

    private async Task SetAsideAsync(FeedTarget target, string path, byte[] content, CancellationToken cancellationToken)
    {
        string aside = QuarantinePath(target, path);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        await File.WriteAllBytesAsync(aside, content, cancellationToken).ConfigureAwait(false);
        LogSetAside(_logger, target.Key, path, aside);
    }

    private string QuarantinePath(FeedTarget target, string path)
    {
        string stamp = _clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string aside = Path.Combine(_options.Folder, ".local", "quarantine", "by-hand", stamp, target.Key.Replace('/', Path.DirectorySeparatorChar), path.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(aside) ? $"{aside}.{Guid.NewGuid().ToString("N")[..8]}" : aside;
    }

    /// <summary>After every own batch: its files join the feed's baseline, and its removals leave it.</summary>
    private Task OnPublishedAsync(PublishedBatch published, CancellationToken cancellationToken)
    {
        Running? running = _running;
        if (running is null)
        {
            return Task.CompletedTask;
        }

        string key = Path.GetRelativePath(_options.Folder, running.Layout.FeedDirectory(published.Owner, published.Feed)).Replace(Path.DirectorySeparatorChar, '/');
        if (!running.Baselines.TryGetValue(key, out IReadOnlyList<FeedFile>? baseline))
        {
            return Task.CompletedTask;
        }

        Dictionary<string, FeedFile> files = baseline.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach (RemoveOp removal in published.Batch.Ops.OfType<RemoveOp>())
        {
            files.Remove(removal.Path);
        }

        foreach (PublishedFile file in published.Files)
        {
            FileInfo info = new(file.FullPath);
            if (info.Exists)
            {
                files[file.Path] = new FeedFile(file.Path, file.Hash, info.Length, FeedFiles.ToMilliseconds(info.LastWriteTimeUtc));
            }
        }

        running.Baselines[key] = [.. files.Values];
        return Task.CompletedTask;
    }

    /// <summary>Small verified own files are kept in <c>.local/originals/</c> (refilled if that cache was cleared).</summary>
    private void KeepOriginals(Running running, FeedTarget target, LoadedFeed loaded)
    {
        foreach (FeedFile file in loaded.Files.Where(f => f.Size <= Limits.MessageBytes))
        {
            if (_writer.TryReadOriginal(file.Hash) is null)
            {
                _writer.KeepOriginal(File.ReadAllBytes(running.Layout.FileInFeed(target.Owner, target.Feed, file.Path)));
            }
        }
    }

    private CoreRecord? ReadOriginal(HashValue hash)
    {
        byte[]? bytes = _writer.TryReadOriginal(hash);
        return bytes is not null && RecordReader.TryRead(bytes, out CoreRecord? record, out _) ? record : null;
    }

    private static RecordView? FindView(LoadedFeed loaded, RecordTarget root)
    {
        return loaded.Records.Posts.Concat(loaded.Records.Comments).FirstOrDefault(v => v.Key == root);
    }

    private static (RecordView? View, Attachment? Attachment) FindAttachment(LoadedFeed loaded, string path)
    {
        foreach (RecordView view in loaded.Records.Posts)
        {
            Attachment? attachment = view.Attachments.FirstOrDefault(a => a.Path == path || a.Thumb == path);
            if (attachment is not null)
            {
                return (view, attachment);
            }
        }

        return (null, null);
    }

    private static bool IsExpected(LoadedFeed loaded, string path)
    {
        return loaded.Merge.Files.ContainsKey(path) || loaded.Merge.StateCandidates.ContainsKey(path);
    }

    /// <summary>
    /// A record's current text and attachments: its latest own edit's (by ULID), else its own (SPEC §6.6, E5). Edits are
    /// read from the verified edit files on disk, because the record itself may be the file that was changed.
    /// </summary>
    private (string Body, IReadOnlyList<Attachment> Attachments) Effective(LoadedFeed loaded, CoreRecord root)
    {
        // Edits come from the kept originals by the hash their batch carries, never from disk: the file on disk may be
        // the one just changed by hand, and its text isn't the record's.
        RecordTarget key = new(root.Author, root.Id);
        EditRecord? latest = loaded.Merge.Files.Values
            .Where(m => m.Version.Kind == "edit")
            .Select(m => ReadOriginal(m.Version.Hash))
            .OfType<EditRecord>()
            .Where(e => e.Target == key && e.Author == root.Author)
            .MaxBy(e => e.Id);
        return latest is not null ? (latest.Body, latest.Attachments) : (root.Body, root is PostRecord post ? post.Attachments : []);
    }

    private static DeviceList? PeerDevices(Running running, IdentityKey owner)
    {
        return FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _) ? devices : null;
    }

    /// <summary>The feed a changed path belongs to, if any (changes under <c>.manifest/</c> are checked at unlock only).</summary>
    private FeedTarget? TargetOf(Running running, string fullPath)
    {
        string relative = Path.GetRelativePath(_options.Folder, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        string[] parts = relative.Split('/');
        if (parts.Contains(".manifest"))
        {
            return null;
        }

        string? key = parts switch
        {
            ["feeds", "peers", string id, string feed, ..] => $"feeds/peers/{id}/{feed}",
            ["feeds", "peers", ..] => null,
            ["feeds", string feed, _, ..] => $"feeds/{feed}",
            ["chats", string id, string side, _, ..] => $"chats/{id}/{side}",
            _ => null,
        };
        return key is null ? null : Targets(running).FirstOrDefault(t => t.Key == key);
    }

    /// <summary>Every feed directory in the folder, with what may happen to hand changes in it.</summary>
    private IEnumerable<FeedTarget> Targets(Running running)
    {
        string feeds = Path.Combine(_options.Folder, "feeds");
        foreach (string directory in Directory.Exists(feeds) ? Directory.EnumerateDirectories(feeds) : [])
        {
            string name = Path.GetFileName(directory);
            if (name == "peers")
            {
                foreach (string owner in Directory.EnumerateDirectories(directory))
                {
                    if (!IdentityKey.TryParse(Path.GetFileName(owner), out IdentityKey friend) || friend == running.Identity)
                    {
                        continue;
                    }

                    foreach (string feedDirectory in Directory.EnumerateDirectories(owner))
                    {
                        if (FeedName.TryParse(Path.GetFileName(feedDirectory), out FeedName? feed) && feed.Kind is FeedKind.Main or FeedKind.Audience)
                        {
                            yield return new FeedTarget($"feeds/peers/{friend}/{feed.Name}", friend, feed, FeedRole.Received);
                        }
                    }
                }
            }
            else if (FeedName.TryParse(name, out FeedName? feed) && feed.Kind is FeedKind.Main or FeedKind.Audience or FeedKind.Self)
            {
                yield return new FeedTarget($"feeds/{feed.Name}", running.Identity, feed, feed.Kind == FeedKind.Self ? FeedRole.OwnRestoreOnly : FeedRole.OwnIntents);
            }
        }

        string chats = Path.Combine(_options.Folder, "chats");
        foreach (string directory in Directory.Exists(chats) ? Directory.EnumerateDirectories(chats) : [])
        {
            if (!IdentityKey.TryParse(Path.GetFileName(directory), out IdentityKey friend) || friend == running.Identity)
            {
                continue;
            }

            if (Directory.Exists(Path.Combine(directory, "out")))
            {
                yield return new FeedTarget($"chats/{friend}/out", running.Identity, FeedName.ChatTo(friend), FeedRole.OwnRestoreOnly);
            }

            if (Directory.Exists(Path.Combine(directory, "in")))
            {
                yield return new FeedTarget($"chats/{friend}/in", friend, FeedName.ChatTo(running.Identity), FeedRole.Received);
            }
        }
    }

    private void Raise(FeedTarget target, string path, HandChangeKind kind, string detail)
    {
        LogHandled(_logger, target.Key, path, kind);
        Changed?.Invoke(this, new HandChange { Feed = target.Key, Path = path, Kind = kind, Detail = detail });
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hand change in {Feed}: {Path} → {Kind}.")]
    private static partial void LogHandled(ILogger logger, string feed, string path, HandChangeKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hand change in {Feed}: {Path} was set aside to {Aside}.")]
    private static partial void LogSetAside(ILogger logger, string feed, string path, string aside);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Feed}/{Path} is missing and no original is kept; it returns when fetched.")]
    private static partial void LogNoOriginal(ILogger logger, string feed, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No file-system events for {Directory}; changes there are found by the periodic check.")]
    private static partial void LogNoEvents(ILogger logger, string directory, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking {Feed} for hand changes failed.")]
    private static partial void LogCheckFailed(ILogger logger, string feed, Exception exception);

    /// <summary>What hand changes in a feed mean.</summary>
    private enum FeedRole
    {
        OwnIntents,
        OwnRestoreOnly,
        Received,
    }

    /// <summary>A watched feed directory.</summary>
    private sealed record FeedTarget(string Key, IdentityKey Owner, FeedName Feed, FeedRole Role);

    /// <summary>Everything that exists only while the device is unlocked.</summary>
    private sealed record Running(IdentityKey Identity, FolderLayout Layout, Ed25519KeyPair Signer, CancellationTokenSource Stop)
    {
        public List<FileSystemWatcher> Watchers { get; } = [];

        public ConcurrentDictionary<string, (DateTimeOffset At, bool Full)> Dirty { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, IReadOnlyList<FeedFile>> Baselines { get; } = new(StringComparer.Ordinal);

        public HashSet<string> GaveUp { get; } = new(StringComparer.Ordinal);

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? Loop { get; set; }
    }
}
