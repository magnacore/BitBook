// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Security.Cryptography;
using System.Text;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Core.State;
using BitBook.Daemon.Friends;
using BitBook.Net;
using DeviceRole = BitBook.Core.Devices.DeviceRole;

namespace BitBook.Daemon.Publishing;

/// <summary>A post that was published.</summary>
/// <param name="Id">The record ULID.</param>
/// <param name="Path">Its path in the feed.</param>
/// <param name="Seq">The batch that carries it.</param>
public sealed record PublishedPost(Ulid Id, string Path, long Seq);

/// <summary>
/// The publishing pipeline (TODO 2.7): create a record → sign it → stage its media → batch → head (through the
/// <see cref="FeedWriter"/>) → add every new file and the batch to the blob store under its feed → <c>HEAD_ANNOUNCE</c>
/// on the feed's gossip topic (SPEC §8, §9.4, §11.2). It observes every batch the writer appends, so friend events and
/// audience changes are seeded and announced the same way. While running it keeps own feeds' gossip topics joined,
/// and moves to a new topic when a feed's <c>topic_key</c> changes.
/// </summary>
public sealed partial class Publisher : IAsyncDisposable
{
    private readonly DaemonOptions _options;
    private readonly FeedWriter _writer;
    private readonly Devices.OwnDevices _own;
    private readonly ContactStore _contacts;
    private readonly TimeProvider _clock;
    private readonly Media.IThumbnails? _thumbnails;
    private readonly Media.IVideoDownscaler? _downscaler;
    private readonly ILogger<Publisher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Running? _running;

    /// <summary>Creates the publisher and subscribes it to the writer.</summary>
    public Publisher(
        DaemonOptions options, FeedWriter writer, ContactStore contacts, Devices.OwnDevices own, TimeProvider clock, ILogger<Publisher> logger, Media.IThumbnails? thumbnails = null,
        Media.IVideoDownscaler? downscaler = null)
    {
        _thumbnails = thumbnails;
        _downscaler = downscaler;
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writer.Subscribe(OnPublishedAsync);
    }

    /// <summary>A batch was published while running (after its blobs were added and its head announced).</summary>
    public event EventHandler<FeedPublished>? Published;

    /// <summary>
    /// Starts with an unlocked device: joins every own feed's gossip topic, and adds the files and batches of own feeds
    /// to the blob store in the background (they may predate this run: the store is a cache, SPEC §4.2).
    /// </summary>
    public async Task StartAsync(
        INetworkTransport network, DeviceSecrets secrets, IdentityKey identity, long maxAttachmentBytes, CancellationToken cancellationToken, bool downscaleVideos = false)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(secrets);
        FolderLayout layout = new(_options.Folder, identity);
        Running running = new(network, identity, layout, Ed25519KeyPair.FromSeed(secrets.SigningSeed), maxAttachmentBytes, new CancellationTokenSource()) { DownscaleVideos = downscaleVideos };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _running = running;
            foreach (FeedName feed in FolderFeeds.Own(layout))
            {
                await JoinAsync(running, feed, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        running.Seeding = Task.Run(() => SeedAsync(running, running.Stop.Token), CancellationToken.None);
    }

    /// <summary>Applies changed attachment settings while running (TODO 4.1): the size limit and 1080p copies.</summary>
    public void ConfigureLimits(long maxAttachmentBytes, bool downscaleVideos)
    {
        if (_running is { } running)
        {
            running.MaxAttachmentBytes = maxAttachmentBytes;
            running.DownscaleVideos = downscaleVideos;
        }
    }

    /// <summary>Stops: leaves the topics' state to the network (which is stopping), ends seeding, zeroes the key.</summary>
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

        await running.Stop.CancelAsync().ConfigureAwait(false);
        if (running.Seeding is not null)
        {
            await running.Seeding.ConfigureAwait(false);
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

    /// <summary>
    /// Publishes a post (SPEC §6.2) in <paramref name="audience"/> (<c>main</c> or an own <c>aud-*</c>): its
    /// attachments are copied (never moved) into <c>media/YYYY/MM/&lt;ULID&gt;/</c>, hashed as they're copied.
    /// </summary>
    /// <param name="audience">The feed.</param>
    /// <param name="body">The text.</param>
    /// <param name="attachmentFiles">Local files to attach.</param>
    /// <param name="cancellationToken">Cancels.</param>
    /// <param name="generator">The plugin that writes it (<c>&lt;plugin id&gt;/&lt;version&gt;</c>, SPEC §6.1), if one does.</param>
    public Task<PublishedPost> CreatePostAsync(string audience, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken, string? generator = null)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        string name = string.IsNullOrEmpty(audience) ? FeedName.Main.Name : audience;
        if (!FeedName.TryParse(name, out FeedName? feed) || feed.Kind is not (FeedKind.Main or FeedKind.Audience))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{name}' isn't one of your feeds.");
        }

        if (!File.Exists(running.Layout.FileInFeed(running.Identity, feed, "audience.json")))
        {
            // A device paired a moment ago gets its feeds' audiences from the user's other devices (SPEC §3.5 step 7).
            throw new DaemonRefusedException(
                feed.Kind == FeedKind.Main ? DaemonRefusal.WrongState : DaemonRefusal.InvalidArgument,
                feed.Kind == FeedKind.Main ? "This device hasn't received your main feed from your other devices yet. Try again once it has synced." : $"'{name}' isn't one of your feeds.");
        }

        return PublishRecordAsync(
            running, feed, RecordKind.Post, "post", body, attachmentFiles, [], (header, attachments) => RecordWriter.Post(header, feed.Name, attachments, body, running.Signer), cancellationToken, generator);
    }

    /// <summary>
    /// Sends a chat message to <paramref name="friend"/> (SPEC §6.3, §7.4): a record in the own outbox
    /// <c>chat-&lt;friend&gt;</c>. The first message creates the outbox with its <c>audience.json</c>: only the friend,
    /// no mesh, epoch 0 (SPEC §7.3).
    /// </summary>
    /// <param name="friend">The friend.</param>
    /// <param name="body">The text.</param>
    /// <param name="attachmentFiles">Local files to attach.</param>
    /// <param name="cancellationToken">Cancels.</param>
    /// <param name="generator">The plugin that writes it, if one does (SPEC §6.1).</param>
    public Task<PublishedPost> SendChatAsync(IdentityKey friend, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken, string? generator = null)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        FeedName outbox = FeedName.ChatTo(friend);
        return PublishRecordAsync(
            running, outbox, RecordKind.Chat, "chat", body, attachmentFiles, OutboxSetup(running, friend),
            (header, attachments) => RecordWriter.Chat(header, friend, attachments, body, running.Signer), cancellationToken, generator);
    }

    /// <summary>
    /// Comments on a post (SPEC §6.4). On an own post the comment goes straight into the post's feed; on a friend's post
    /// it goes into the outbox to that friend, whose daemon copies it into their feed for everyone who sees the post.
    /// </summary>
    public Task<PublishedPost> CommentAsync(RecordTarget post, string body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(post);
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        (FeedName feed, IReadOnlyList<FileWrite> extra) = Destination(running, post);
        return PublishRecordAsync(running, feed, RecordKind.Comment, "comment", body, [], extra, (header, _) => RecordWriter.Comment(header, post, body, running.Signer), cancellationToken);
    }

    /// <summary>Reacts to a post with an emoji or a short string (at most 32 bytes, SPEC §6.4), delivered like a comment.</summary>
    public Task<PublishedPost> ReactAsync(RecordTarget post, string reaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(post);
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        int bytes = Encoding.UTF8.GetByteCount(reaction ?? string.Empty);
        if (bytes is < 1 or > Limits.ReactionBytes)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A reaction is 1 to 32 bytes: an emoji or a short word.");
        }

        (FeedName feed, IReadOnlyList<FileWrite> extra) = Destination(running, post);
        return PublishRecordAsync(running, feed, RecordKind.Reaction, "reaction", reaction!, [], extra, (header, _) => RecordWriter.Reaction(header, post, reaction!, running.Signer), cancellationToken);
    }

    /// <summary>
    /// Takes back an own reaction (SPEC §6.4: un-reacting is a <c>delete</c> of it): every live copy of
    /// <paramref name="reaction"/> on <paramref name="post"/>, in one batch. The feed is read rather than the index, which
    /// follows a moment later, so a reaction just made is found too. Returns how many there were.
    /// </summary>
    public async Task<int> UnreactAsync(RecordTarget post, string reaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(post);
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        (FeedName feed, IReadOnlyList<FileWrite> missing) = Destination(running, post);
        if (missing.Count > 0)
        {
            return 0; // No outbox to them yet: nothing was ever written there.
        }

        LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, running.Identity, feed, _own.Current, null, cancellationToken).ConfigureAwait(false);
        List<Ulid> mine = [.. loaded.Records.ReactionsOn(post).Where(r => r.Author == running.Identity && r.Reaction == reaction).Select(r => r.Id)];
        if (mine.Count == 0)
        {
            return 0;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        List<FileWrite> deletes = [];
        foreach (Ulid id in mine)
        {
            Ulid deleteId = Ulid.New(now);
            byte[] delete = RecordWriter.Delete(new RecordHeader(deleteId, running.Identity, now, null), new RecordTarget(running.Identity, id), running.Signer);
            deletes.Add(new FileWrite(RecordValidator.ExpectedPath(RecordKind.Delete, deleteId)!, "delete", delete));
        }

        await _writer.PublishAsync(running.Identity, feed, running.Signer, deletes, cancellationToken, removals: [.. mine.Select(id => RecordValidator.ExpectedPath(RecordKind.Reaction, id)!)])
            .ConfigureAwait(false);
        return mine.Count;
    }

    /// <summary>
    /// Edits an own post, chat message or comment (SPEC §6.6): a new <c>edit</c> record in the feed that holds it, whose
    /// body replaces the record's, and whose attachments are its complete list after the edit (E5): the kept ones (by
    /// path) and new files. Attachments no longer listed leave the feed (to <c>.local/trash/</c>). An edit of a comment on
    /// a friend's post travels through the outbox like the comment did.
    /// </summary>
    public async Task<PublishedPost> EditAsync(Ulid id, string body, IReadOnlyList<string> keepAttachments, IReadOnlyList<string> addFiles, CancellationToken cancellationToken, string? generator = null)
    {
        ArgumentNullException.ThrowIfNull(keepAttachments);
        ArgumentNullException.ThrowIfNull(addFiles);
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        (FeedName feed, LoadedFeed loaded, RecordView? view, _) = await FindOwnAsync(running, id, cancellationToken).ConfigureAwait(false);
        if (view is null)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Reactions can't be edited; delete it and react again.");
        }

        List<string> unknown = [.. keepAttachments.Where(k => view.Attachments.All(a => a.Path != k))];
        if (unknown.Count > 0)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{unknown[0]}' isn't one of its attachments.");
        }

        body ??= string.Empty;
        if (Encoding.UTF8.GetByteCount(body) > Limits.PostBodyBytes)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A post or message is at most 64 KiB of text.");
        }

        List<Attachment> kept = [.. view.Attachments.Where(a => keepAttachments.Contains(a.Path))];
        if (kept.Count + addFiles.Count > Limits.AttachmentsPerRecord)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"At most {Limits.AttachmentsPerRecord} attachments.");
        }

        List<string> removals = [.. view.Attachments.Except(kept).SelectMany(a => a.Thumb is null ? [a.Path] : new[] { a.Path, a.Thumb })
            .Where(loaded.Merge.Files.ContainsKey)];
        DateTimeOffset now = _clock.GetUtcNow();
        Ulid editId = Ulid.New(now);
        List<StagedFile> staged = [];
        List<string> temporaries = [];
        try
        {
            IReadOnlyCollection<string> taken = [.. loaded.Merge.Files.Keys, .. loaded.Merge.Tombstones];
            List<Attachment> added = await StageAsync(running, view.Record.Id, addFiles, taken, staged, temporaries, cancellationToken).ConfigureAwait(false);
            byte[] edit = RecordWriter.Edit(new RecordHeader(editId, running.Identity, now, generator), view.Key, [.. kept, .. added], body, running.Signer);
            string path = RecordValidator.ExpectedPath(RecordKind.Edit, editId)!;
            PublishedBatch published = await _writer.PublishAsync(running.Identity, feed, running.Signer, [new FileWrite(path, "edit", edit)], cancellationToken, staged, removals)
                .ConfigureAwait(false);
            temporaries.Clear();
            return new PublishedPost(editId, path, published.Batch.Seq);
        }
        catch (IOException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"An attachment couldn't be read: {e.Message}");
        }
        finally
        {
            foreach (string temporary in temporaries)
            {
                PatientFile.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// Deletes an own post, chat message, comment or reaction (SPEC §6.6; un-reacting is deleting the reaction): a
    /// <c>delete</c> record in the feed that holds it, and the record and its media leave that feed (to
    /// <c>.local/trash/</c>). Friends who hold a copy remove it too.
    /// </summary>
    public async Task<PublishedPost> DeleteAsync(Ulid id, CancellationToken cancellationToken, string? generator = null)
    {
        Running running = _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        (FeedName feed, LoadedFeed loaded, _, string path) = await FindOwnAsync(running, id, cancellationToken).ConfigureAwait(false);
        string media = $"media/{FeedPaths.YearMonth(id)}/{id}/";
        List<string> removals = [path, .. loaded.Merge.Files.Keys.Where(p => p.StartsWith(media, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        DateTimeOffset now = _clock.GetUtcNow();
        Ulid deleteId = Ulid.New(now);
        byte[] delete = RecordWriter.Delete(new RecordHeader(deleteId, running.Identity, now, generator), new RecordTarget(running.Identity, id), running.Signer);
        string deletePath = RecordValidator.ExpectedPath(RecordKind.Delete, deleteId)!;
        PublishedBatch published = await _writer.PublishAsync(running.Identity, feed, running.Signer, [new FileWrite(deletePath, "delete", delete)], cancellationToken, removals: removals)
            .ConfigureAwait(false);
        return new PublishedPost(deleteId, deletePath, published.Batch.Seq);
    }

    /// <summary>
    /// Finds an own, live record by its ULID in the own feeds (from their batches, without hashing them), then loads that
    /// feed for its current text and attachments. The view is <see langword="null"/> for a reaction.
    /// </summary>
    private async Task<(FeedName Feed, LoadedFeed Loaded, RecordView? View, string Path)> FindOwnAsync(Running running, Ulid id, CancellationToken cancellationToken)
    {
        RecordKind[] kinds = [RecordKind.Post, RecordKind.Chat, RecordKind.Comment, RecordKind.Reaction];
        foreach (FeedName feed in FolderFeeds.Own(running.Layout).Where(f => f.Kind != FeedKind.Self))
        {
            FeedMergeResult merged = FeedChains.MergeOwn(running.Layout, feed);
            if (kinds.Any(k => merged.Tombstones.Contains(RecordValidator.ExpectedPath(k, id)!)))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "It's already deleted.");
            }

            string? path = kinds.Select(k => RecordValidator.ExpectedPath(k, id)!).FirstOrDefault(merged.Files.ContainsKey);
            if (path is null)
            {
                continue;
            }

            LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, running.Identity, feed, _own.Current, null, cancellationToken).ConfigureAwait(false);
            RecordTarget key = new(running.Identity, id);
            if (loaded.Records.Deleted.Contains(key))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "It's already deleted.");
            }

            RecordView? view = loaded.Records.Posts.Concat(loaded.Records.Chats).Concat(loaded.Records.Comments).FirstOrDefault(v => v.Key == key);
            if (view is null && !loaded.Records.Reactions.Any(r => r.Author == running.Identity && r.Id == id))
            {
                // Someone else's comment copied into an own feed, or a record that didn't verify: not this user's to change.
                break;
            }

            return (feed, loaded, view, path);
        }

        throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "There's no such post, message, comment or reaction of yours.");
    }

    /// <summary>Where a comment or reaction on <paramref name="post"/> is written, and what the first one there needs.</summary>
    private (FeedName Feed, IReadOnlyList<FileWrite> Extra) Destination(Running running, RecordTarget post)
    {
        if (post.Author != running.Identity)
        {
            return (FeedName.ChatTo(post.Author), OutboxSetup(running, post.Author));
        }

        string path = RecordValidator.ExpectedPath(RecordKind.Post, post.Id)!;
        FeedName feed = FolderFeeds.Own(running.Layout).FirstOrDefault(f => f.Kind is FeedKind.Main or FeedKind.Audience && File.Exists(running.Layout.FileInFeed(running.Identity, f, path)))
            ?? throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "There's no such post of yours.");
        return (feed, []);
    }

    /// <summary>The <c>audience.json</c> a new outbox to <paramref name="friend"/> starts with: the friend only, no mesh, epoch 0 (SPEC §7.3).</summary>
    private List<FileWrite> OutboxSetup(Running running, IdentityKey friend)
    {
        FeedName outbox = FeedName.ChatTo(friend);
        if (File.Exists(running.Layout.FileInFeed(running.Identity, outbox, "audience.json")))
        {
            return [];
        }

        FolderFeeds.RequireRoomForANewFeed(running.Layout);

        AudienceDocument audience = AudienceDocument.Create(
            outbox.Name, running.Identity, 1, _clock.GetUtcNow(), [friend], mesh: false, 0, new Key32(RandomNumberGenerator.GetBytes(Key32.Length)), running.Signer);
        return [new FileWrite("audience.json", "state", audience.State.StoredBytes)];
    }

    /// <summary>
    /// One record with attachments: checked against the limits, attachments copied while hashed into
    /// <c>media/YYYY/MM/&lt;ULID&gt;/</c>, then the record, the media and <paramref name="extra"/> files in one batch.
    /// </summary>
    private async Task<PublishedPost> PublishRecordAsync(
        Running running, FeedName feed, RecordKind kind, string kindName, string body, IReadOnlyList<string> attachmentFiles, IReadOnlyList<FileWrite> extra,
        Func<RecordHeader, IReadOnlyList<Attachment>, byte[]> write, CancellationToken cancellationToken, string? generator = null)
    {
        ArgumentNullException.ThrowIfNull(attachmentFiles);
        body ??= string.Empty;
        if (Encoding.UTF8.GetByteCount(body) > Limits.PostBodyBytes)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A post or message is at most 64 KiB of text.");
        }

        if (attachmentFiles.Count > Limits.AttachmentsPerRecord)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"At most {Limits.AttachmentsPerRecord} attachments.");
        }

        if (body.Trim().Length == 0 && attachmentFiles.Count == 0)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "It needs text or an attachment.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        Ulid id = Ulid.New(now);
        List<StagedFile> staged = [];
        List<string> temporaries = [];
        try
        {
            List<Attachment> attachments = await StageAsync(running, id, attachmentFiles, [], staged, temporaries, cancellationToken).ConfigureAwait(false);
            byte[] record = write(new RecordHeader(id, running.Identity, now, generator), attachments);
            string recordPath = RecordValidator.ExpectedPath(kind, id)!;
            PublishedBatch published = await _writer.PublishAsync(running.Identity, feed, running.Signer, [.. extra, new FileWrite(recordPath, kindName, record)], cancellationToken, staged)
                .ConfigureAwait(false);
            temporaries.Clear();
            LogPosted(_logger, feed.Name, id);
            return new PublishedPost(id, recordPath, published.Batch.Seq);
        }
        catch (IOException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"An attachment couldn't be read: {e.Message}");
        }
        finally
        {
            // Copies that never made it into a batch are removed; the user's own files were never touched.
            foreach (string temporary in temporaries)
            {
                PatientFile.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// Prepares a profile photo (TODO 5.18, SPEC §6.5): <paramref name="source"/>, a picture on this computer, re-encoded
    /// by the thumbnail tool into <paramref name="temporary"/> as a WebP of at most 512 px and 256 KiB, which also drops
    /// its metadata (location included), staged as <c>avatar.webp</c> in the media folder of the profile record
    /// <paramref name="owner"/>. The user's file is never changed. Without the tool, or for a file it can't read, the
    /// photo is refused rather than posted as it is (it could carry where it was taken).
    /// </summary>
    internal async Task<StagedFile> StageAvatarAsync(Ulid owner, string source, string temporary, CancellationToken cancellationToken)
    {
        if (!File.Exists(source))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{source}' isn't a file.");
        }

        string mime = MediaTypes.FromFileName(source);
        if (!mime.StartsWith("image/", StringComparison.Ordinal))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A profile photo is a picture: JPEG, PNG, WebP or GIF.");
        }

        if (_thumbnails is not { } thumbnails || !await thumbnails.MakeAsync(source, mime, temporary, cancellationToken).ConfigureAwait(false))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "BitBook couldn't prepare that picture: it needs FFmpeg for photos, and a picture FFmpeg can read.");
        }

        BlobHashes hashes = await BlobHasher.HashFileAsync(temporary, cancellationToken).ConfigureAwait(false);
        return new StagedFile(FeedPaths.MediaPath(owner, "avatar.webp"), "media", temporary, hashes);
    }

    /// <summary>
    /// Copies attachments (never moving them) into <c>.local/tmp/</c>, hashed as they're copied, for the media folder of
    /// record <paramref name="owner"/>: <c>media/YYYY/MM/&lt;ULID&gt;/&lt;name&gt;</c>, numbered when a name is taken
    /// (by this call or by <paramref name="taken"/>, the paths the feed already has or had).
    /// </summary>
    private async Task<List<Attachment>> StageAsync(
        Running running, Ulid owner, IReadOnlyList<string> files, IReadOnlyCollection<string> taken, List<StagedFile> staged, List<string> temporaries, CancellationToken cancellationToken)
    {
        List<Attachment> attachments = [];
        List<string> copies = [];
        HashSet<string> used = [.. taken.Select(FeedPaths.UniquenessKey)];
        for (int i = 0; i < files.Count; i++)
        {
            string source = files[i];
            if (!File.Exists(source))
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{source}' isn't a file.");
            }

            string name = Path.GetFileName(source);
            string mime = MediaTypes.FromFileName(source);
            string temporary = _writer.NewTemporaryPath();
            temporaries.Add(temporary);

            // With media.downscale_video_1080p, a larger video is posted as a 1080p copy; the user's file stays as it is.
            bool downscaled = running.DownscaleVideos && _downscaler is { } downscaler && mime.StartsWith("video/", StringComparison.Ordinal)
                && await downscaler.DownscaleAsync(source, temporary, cancellationToken).ConfigureAwait(false);
            if (downscaled)
            {
                name = Path.ChangeExtension(name, ".mp4");
                mime = "video/mp4";
            }

            if (new FileInfo(downscaled ? temporary : source).Length > running.MaxAttachmentBytes)
            {
                // The author-side limit (SPEC §14, media.max_attachment_mb, 2 GiB by default), on what's posted.
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{Path.GetFileName(source)}' is larger than {running.MaxAttachmentBytes / 1024 / 1024} MiB.");
            }

            string path = FeedPaths.MediaPath(owner, name);
            for (int n = i + 1; !used.Add(FeedPaths.UniquenessKey(path)); n++)
            {
                // A name already taken: number this one.
                path = FeedPaths.MediaPath(owner, $"{n}-{name}");
            }

            BlobHashes hashes = downscaled
                ? await BlobHasher.HashFileAsync(temporary, cancellationToken).ConfigureAwait(false)
                : await BlobHasher.CopyAsync(source, temporary, cancellationToken).ConfigureAwait(false);
            staged.Add(new StagedFile(path, "media", temporary, hashes));
            copies.Add(temporary);
            attachments.Add(new Attachment(path, null, mime, hashes.Size, hashes.FileHash, hashes.IsSequence ? BlobKind.HashSeq : BlobKind.Raw, hashes.Hash, hashes.PartSize));
        }

        await AddThumbnailsAsync(owner, attachments, copies, used, staged, temporaries, cancellationToken).ConfigureAwait(false);
        return attachments;
    }

    /// <summary>
    /// Thumbnails of the images and videos among <paramref name="attachments"/> (SPEC §6.8: WebP, at most 256 KiB), made
    /// from the staged copies in parallel (the tool is CPU-bound), staged as <c>thumb</c> files beside them and named in
    /// each attachment's <c>thumb</c>. An attachment without one is posted all the same.
    /// </summary>
    private async Task AddThumbnailsAsync(
        Ulid owner, List<Attachment> attachments, List<string> copies, HashSet<string> used, List<StagedFile> staged, List<string> temporaries, CancellationToken cancellationToken)
    {
        if (_thumbnails is not { } thumbnails)
        {
            return;
        }

        string[] targets = [.. attachments.Select(_ => _writer.NewTemporaryPath())];
        temporaries.AddRange(targets);
        bool[] made = new bool[attachments.Count];
        ParallelOptions parallel = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        await Parallel.ForEachAsync(Enumerable.Range(0, attachments.Count), parallel, async (i, ct) =>
            made[i] = await thumbnails.MakeAsync(copies[i], attachments[i].Mime, targets[i], ct).ConfigureAwait(false)).ConfigureAwait(false);

        for (int i = 0; i < attachments.Count; i++)
        {
            if (!made[i])
            {
                continue;
            }

            string name = $"thumb-{Path.GetFileNameWithoutExtension(attachments[i].Path)}.webp";
            string path = FeedPaths.MediaPath(owner, name);
            for (int n = 2; !used.Add(FeedPaths.UniquenessKey(path)); n++)
            {
                path = FeedPaths.MediaPath(owner, $"{n}-{name}");
            }

            BlobHashes hashes = await BlobHasher.HashFileAsync(targets[i], cancellationToken).ConfigureAwait(false);
            staged.Add(new StagedFile(path, "thumb", targets[i], hashes));
            attachments[i] = attachments[i] with { Thumb = path };
        }
    }

    /// <summary>
    /// After every batch: its files, a snapshot's manifest and the batch itself go into the blob store under the feed (so
    /// the feed's readers can fetch them), a new <c>topic_key</c> moves the feed to its new topic, and the head is announced.
    /// </summary>
    private async Task OnPublishedAsync(PublishedBatch published, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running? running = _running;
            if (running is null || published.Owner != running.Identity)
            {
                // Not running (Init): seeding at the next unlock picks these up.
                return;
            }

            Key32 feedId = published.Feed.FeedId(published.Owner);
            foreach (PublishedFile file in published.Files)
            {
                await AddBlobAsync(running, feedId, file.FullPath, file.Hash, file.IsSequence, cancellationToken, FeedPaths.IsReplaceable(file.Path, published.Feed)).ConfigureAwait(false);
            }

            if (published.ManifestPath is string manifest)
            {
                // A snapshot's manifest before its batch: a reader that has the batch fetches the manifest next.
                await AddBlobAsync(running, feedId, manifest, published.Batch.Snapshot?.Manifest, false, cancellationToken).ConfigureAwait(false);
            }

            await AddBlobAsync(running, feedId, published.BatchPath, published.Batch.Hash, false, cancellationToken).ConfigureAwait(false);
            if (published.Files.Any(f => f.Path == "audience.json"))
            {
                await JoinAsync(running, published.Feed, cancellationToken).ConfigureAwait(false);
            }

            if (published.Released.Count > 0)
            {
                // Files that left the feed: the store lets their blobs go, so a deleted video's parts free their space (TODO 5.19).
                await running.Network.DropAsync(published.Released, cancellationToken).ConfigureAwait(false);
            }

            if (running.Topics.TryGetValue(published.Feed.Name, out Key32 topic))
            {
                await running.Network.BroadcastAsync(topic, new HeadAnnounce(published.Head).ToBytes(), cancellationToken).ConfigureAwait(false);
            }

        }
        catch (Exception e) when (e is NetworkException or IOException)
        {
            // The batch is in the folder either way: seeding and anti-entropy (TODO 2.9) catch up.
            LogAnnounceFailed(_logger, published.Feed.Name, published.Batch.Seq, e);
        }
        finally
        {
            _gate.Release();
        }

        if (!published.FromOtherDevice)
        {
            Published?.Invoke(this, new FeedPublished { Feed = published.Feed.Name, Seq = (ulong)published.Batch.Seq });
        }
    }

    /// <summary>Joins the feed's current topic (leaving its previous one), bootstrapping from its readers' devices.</summary>
    private async Task JoinAsync(Running running, FeedName feed, CancellationToken cancellationToken)
    {
        string path = running.Layout.FileInFeed(running.Identity, feed, "audience.json");
        if (!File.Exists(path) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _))
        {
            return;
        }

        Key32 topic = GossipTopic.Id(feed.FeedId(running.Identity), audience.TopicKey);
        if (running.Topics.TryGetValue(feed.Name, out Key32 previous))
        {
            if (previous == topic)
            {
                return;
            }

            await running.Network.LeaveTopicAsync(previous, cancellationToken).ConfigureAwait(false);
        }

        // Own full and node devices, plus the devices of every member who may read the feed (SPEC §9.4).
        EndpointKey self = running.Network.LocalEndpoint;
        List<EndpointKey> bootstrap = [.. _own.Current.Devices.Where(d => !d.IsRevoked && d.Endpoint != self && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)];
        foreach (IdentityKey member in audience.Members)
        {
            bootstrap.AddRange(_contacts.Get(member)?.Endpoints ?? []);
        }

        await running.Network.JoinTopicAsync(topic, bootstrap, cancellationToken).ConfigureAwait(false);
        running.Topics[feed.Name] = topic;
    }

    /// <summary>
    /// Adds every verified file, batch and snapshot manifest of the own feeds to the blob store, so readers can fetch
    /// what was published before this run (Init's first batches, or a store that was cleared).
    /// </summary>
    private async Task SeedAsync(Running running, CancellationToken cancellationToken)
    {
        try
        {
            // Mirror feeds too: the owner's storage devices fetch them from here (SPEC §12.4).
            foreach (FeedName feed in FolderFeeds.Own(running.Layout).Concat(FolderFeeds.Mirrors(running.Layout)))
            {
                LoadedFeed loaded = await FeedLoader.LoadAsync(running.Layout, running.Identity, feed, _own.Current, null, cancellationToken).ConfigureAwait(false);
                Key32 feedId = feed.FeedId(running.Identity);
                foreach (FeedFile file in loaded.Files)
                {
                    bool sequence = loaded.Merge.Files.TryGetValue(file.Path, out MergedFile? merged) && merged.Version.PartSize is not null;
                    HashValue hash = merged?.Version.Hash ?? file.Hash;
                    string path = running.Layout.FileInFeed(running.Identity, feed, file.Path);
                    try
                    {
                        await AddBlobAsync(running, feedId, path, hash, sequence, cancellationToken, FeedPaths.IsReplaceable(file.Path, feed)).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is NetworkException or IOException && !File.Exists(path))
                    {
                        // Removed since the feed was read (a prune, a delete, retention): nothing to serve, the rest goes on.
                    }
                }

                string manifests = Path.Combine(running.Layout.FeedDirectory(running.Identity, feed), ".manifest");
                foreach (string batch in Directory.Exists(manifests) ? Directory.EnumerateFiles(manifests, "*.json", SearchOption.AllDirectories).Where(f => Path.GetFileName(Path.GetDirectoryName(f)) is "batches" or "snapshots") : [])
                {
                    await AddBlobAsync(running, feedId, batch, null, false, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Locked meanwhile.
        }
        catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
        {
            LogSeedFailed(_logger, e);
        }
    }

    private async Task AddBlobAsync(Running running, Key32 feedId, string path, HashValue? expected, bool sequence, CancellationToken cancellationToken, bool replaceable = false)
    {
        AddedBlob added = sequence
            ? await running.Network.AddChunkedAsync(path, feedId, cancellationToken).ConfigureAwait(false)
            : await running.Network.AddFileAsync(path, feedId, cancellationToken).ConfigureAwait(false);
        if (expected is HashValue hash && added.Hash != hash && !replaceable)
        {
            // The store and the batch disagree: readers would be refused this file. Never expected for content, which is
            // never replaced; logged loudly. A state document replaced meanwhile (two presences at a start) is seeded with
            // the batch that replaced it.
            LogHashMismatch(_logger, path, hash, added.Hash);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Posted {Id} in {Feed}.")]
    private static partial void LogPosted(ILogger logger, string feed, Ulid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Batch {Seq} of {Feed} is written, but seeding or announcing it failed.")]
    private static partial void LogAnnounceFailed(ILogger logger, string feed, long seq, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Seeding own feeds failed.")]
    private static partial void LogSeedFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The blob store hashed {Path} as {Actual}, but the batch carries {Expected}.")]
    private static partial void LogHashMismatch(ILogger logger, string path, HashValue expected, HashValue actual);

    /// <summary>Everything that exists only while the device is unlocked.</summary>
    private sealed record Running(
        INetworkTransport Network, IdentityKey Identity, FolderLayout Layout, Ed25519KeyPair Signer, long InitialMaxAttachmentBytes, CancellationTokenSource Stop)
    {
        /// <summary>The largest attachment (<c>media.max_attachment_mb</c>), replaced when the settings change.</summary>
        public long MaxAttachmentBytes { get; set; } = InitialMaxAttachmentBytes;

        /// <summary>Whether larger videos are posted as 1080p copies (<c>media.downscale_video_1080p</c>, TODO 3.2).</summary>
        public bool DownscaleVideos { get; set; }

        public Dictionary<string, Key32> Topics { get; } = new(StringComparer.Ordinal);

        public Task? Seeding { get; set; }
    }
}
