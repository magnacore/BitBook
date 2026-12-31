// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.Json;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;
using Microsoft.Data.Sqlite;

namespace BitBook.Index;

/// <summary>
/// The SQLite index at <c>.local/index.db</c> (analysis §7.11): a disposable cache of the folder. One write connection
/// serves the daemon's single writer queue; every read opens its own read-only connection, so reads run in parallel
/// with writes (WAL). If the file is from another schema version or fails its integrity check, it's deleted and
/// recreated empty, and <see cref="WasRebuilt"/> tells the daemon to index every feed again.
/// </summary>
public sealed class SqliteIndex : IIndexWriter, IIndexReader, IAsyncDisposable
{
    private const string LiveFilter = "NOT EXISTS (SELECT 1 FROM deletions d WHERE d.author = r.author AND d.id = r.id) AND " + NotRemoved;

    /// <summary>
    /// A comment or reaction (row <c>r</c>) that the feed holding its post removed is hidden, wherever else it's held
    /// (SPEC §6.4: the post author decides what their feed carries).
    /// </summary>
    private const string NotRemoved = "NOT EXISTS (SELECT 1 FROM removals x JOIN records p ON p.feed_key = x.feed_key AND p.kind = 'post' "
        + "WHERE p.author = r.target_author AND p.id = r.target_id AND x.kind = r.kind AND x.id = r.id)";

    /// <summary>
    /// One row per (author, id): the copy with the latest edit, then the lowest feed key. {0} is the filter and {1}
    /// the order (always of <c>id</c> and <c>author</c> only), both constant SQL; values are always parameters. The page's
    /// keys are chosen first (<c>page</c>, ordered and limited on the index), and copies and counts are worked out for
    /// those alone: choosing a copy and counting comments for every match before the limit made each timeline page cost
    /// as much as all posts held (TODO 5.4: 270 ms a page at 25,000 posts).
    /// </summary>
    private const string SelectRecords = """
        WITH page AS (
            SELECT DISTINCT r.author, r.id FROM records r
            WHERE {0} AND NOT EXISTS (SELECT 1 FROM deletions d WHERE d.author = r.author AND d.id = r.id)
                AND NOT EXISTS (SELECT 1 FROM removals x JOIN records rp ON rp.feed_key = x.feed_key AND rp.kind = 'post'
                    WHERE rp.author = r.target_author AND rp.id = r.target_id AND x.kind = r.kind AND x.id = r.id)
            ORDER BY {1} LIMIT $limit
        )
        SELECT rec, owner, name, kind, author, id, body, edit_id, author_name, comments, reactions, generator FROM (
            SELECT r.rec, f.owner, f.name, r.kind, r.author, r.id, r.body, r.edit_id, p.name AS author_name, r.generator,
                (SELECT COUNT(DISTINCT c.author || ' ' || c.id) FROM records c WHERE c.kind = 'comment' AND c.target_author = r.author AND c.target_id = r.id
                    AND NOT EXISTS (SELECT 1 FROM deletions d WHERE d.author = c.author AND d.id = c.id)
                    AND NOT EXISTS (SELECT 1 FROM removals x WHERE x.feed_key = r.feed_key AND x.kind = 'comment' AND x.id = c.id)) AS comments,
                (SELECT COUNT(DISTINCT c.author || ' ' || c.reaction) FROM records c WHERE c.kind = 'reaction' AND c.target_author = r.author AND c.target_id = r.id
                    AND NOT EXISTS (SELECT 1 FROM deletions d WHERE d.author = c.author AND d.id = c.id)
                    AND NOT EXISTS (SELECT 1 FROM removals x WHERE x.feed_key = r.feed_key AND x.kind = 'reaction' AND x.id = c.id)) AS reactions,
                ROW_NUMBER() OVER (PARTITION BY r.author, r.id ORDER BY COALESCE(r.edit_id, '') DESC, r.feed_key) AS copy
            FROM records r
            JOIN page k ON k.author = r.author AND k.id = r.id
            JOIN feeds f ON f.feed_key = r.feed_key
            LEFT JOIN profiles p ON p.owner = r.author
            WHERE {0} AND NOT EXISTS (SELECT 1 FROM deletions d WHERE d.author = r.author AND d.id = r.id)
                AND NOT EXISTS (SELECT 1 FROM removals x JOIN records rp ON rp.feed_key = x.feed_key AND rp.kind = 'post'
                    WHERE rp.author = r.target_author AND rp.id = r.target_id AND x.kind = r.kind AND x.id = r.id)
        ) WHERE copy = 1 ORDER BY {1} LIMIT $limit
        """;

    private static readonly CompositeFormat SelectRecordsFormat = CompositeFormat.Parse(SelectRecords);

    private readonly string _readConnectionString;
    private readonly SqliteConnection _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private SqliteIndex(string path, SqliteConnection writer, bool wasRebuilt)
    {
        Path = path;
        _writer = writer;
        WasRebuilt = wasRebuilt;
        _readConnectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
    }

    /// <summary>The database file.</summary>
    public string Path { get; }

    /// <summary>Whether the index was (re)created empty on open: every feed must be indexed again.</summary>
    public bool WasRebuilt { get; }

    /// <summary>
    /// Opens the index, creating it if needed. An index from another schema version, or one that fails SQLite's quick
    /// check, is deleted and recreated: it's only a cache, and the folder is the truth (invariant 3).
    /// </summary>
    /// <exception cref="ArgumentException">The file name isn't <c>*.db</c> (a guard against deleting the wrong file).</exception>
    public static async Task<SqliteIndex> OpenAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full = System.IO.Path.GetFullPath(path);
        if (!full.EndsWith(".db", StringComparison.Ordinal))
        {
            throw new ArgumentException("The index file must be named *.db.", nameof(path));
        }

        // .local/ is safe to delete (SPEC §4.2), so it may have to be recreated.
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        bool rebuilt = !File.Exists(full);
        if (!rebuilt && !await IsUsableAsync(full, cancellationToken).ConfigureAwait(false))
        {
            foreach (string file in new[] { full, full + "-wal", full + "-shm" })
            {
                File.Delete(file);
            }

            rebuilt = true;
        }

        SqliteConnection writer = new(new SqliteConnectionStringBuilder { DataSource = full, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        await writer.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(writer, null, "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;", cancellationToken).ConfigureAwait(false);
        if (rebuilt)
        {
            await using SqliteTransaction tx = (SqliteTransaction)await writer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(writer, tx, IndexSchema.Create + $"\nPRAGMA user_version = {IndexSchema.Version};", cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new SqliteIndex(full, writer, rebuilt);
    }

    /// <inheritdoc />
    public async Task ReplaceFeedAsync(FeedSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string key = FeedKey(snapshot.Owner, snapshot.Feed);
        await WriteAsync(async tx =>
        {
            // Download states that the folder can't tell (a download in progress, a failure, a local prune) survive.
            Dictionary<(string, string), string> kept = [];
            await using (SqliteCommand select = Command(tx, """
                SELECT a.path, a.file_hash, a.state FROM attachments a JOIN records r ON r.rec = a.rec
                WHERE r.feed_key = $key AND a.state IN ('Downloading', 'Failed', 'Pruned')
                """, ("$key", key)))
            await using (SqliteDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    kept[(reader.GetString(0), reader.GetString(1))] = reader.GetString(2);
                }
            }

            await ExecuteAsync(
                tx, "DELETE FROM records WHERE feed_key = $key; DELETE FROM files WHERE feed_key = $key; DELETE FROM deletions WHERE feed_key = $key; DELETE FROM removals WHERE feed_key = $key;",
                cancellationToken, ("$key", key)).ConfigureAwait(false);
            await UpsertFeedAsync(tx, snapshot.Owner, snapshot.Feed, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);

            Dictionary<string, FeedFile> files = snapshot.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (FeedFile file in snapshot.Files)
            {
                await ExecuteAsync(tx, "INSERT INTO files (feed_key, path, hash, size, modified_ms) VALUES ($key, $path, $hash, $size, $modified)", cancellationToken,
                    ("$key", key), ("$path", file.Path), ("$hash", file.Hash.ToString()), ("$size", file.Size), ("$modified", file.Modified.ToUnixTimeMilliseconds())).ConfigureAwait(false);
            }

            FeedRecords records = snapshot.Records;
            foreach ((RecordView view, string kind) in records.Posts.Select(v => (v, "post")).Concat(records.Chats.Select(v => (v, "chat"))).Concat(records.Comments.Select(v => (v, "comment"))))
            {
                RecordTarget? target = (view.Record as CommentRecord)?.Target;
                long rec = await InsertRecordAsync(tx, key, kind, view.Key, target, null, view.Body, view.LatestEdit?.Id, cancellationToken, view.Record.Generator).ConfigureAwait(false);
                for (int i = 0; i < view.Attachments.Count; i++)
                {
                    Attachment a = view.Attachments[i];
                    string state = files.TryGetValue(a.Path, out FeedFile? onDisk) && onDisk.Hash == a.FileHash
                        ? nameof(MediaState.Present)
                        : kept.GetValueOrDefault((a.Path, a.FileHash.ToString()), nameof(MediaState.Missing));
                    await ExecuteAsync(tx, """
                        INSERT INTO attachments (rec, ordinal, path, thumb, mime, size, file_hash, blob, hash, part_size, state)
                        VALUES ($rec, $ordinal, $path, $thumb, $mime, $size, $fileHash, $blob, $hash, $partSize, $state)
                        """, cancellationToken, ("$rec", rec), ("$ordinal", i), ("$path", a.Path), ("$thumb", a.Thumb), ("$mime", a.Mime), ("$size", a.Size),
                        ("$fileHash", a.FileHash.ToString()), ("$blob", a.Blob.ToString()), ("$hash", a.Hash.ToString()), ("$partSize", a.PartSize), ("$state", state)).ConfigureAwait(false);
                }
            }

            foreach (ReactionRecord reaction in records.Reactions)
            {
                await InsertRecordAsync(tx, key, "reaction", new RecordTarget(reaction.Author, reaction.Id), reaction.Target, reaction.Reaction, string.Empty, null, cancellationToken).ConfigureAwait(false);
            }

            foreach (string removed in snapshot.Removed ?? [])
            {
                // Removed comments and reactions, by their ULID (the file name): comments/YYYY/MM/<ULID>.md.
                string? kind = removed.StartsWith("comments/", StringComparison.Ordinal) ? "comment" : removed.StartsWith("reactions/", StringComparison.Ordinal) ? "reaction" : null;
                if (kind is not null && Ulid.TryParse(System.IO.Path.GetFileNameWithoutExtension(removed), out Ulid id))
                {
                    await ExecuteAsync(tx, "INSERT OR IGNORE INTO removals (feed_key, kind, id) VALUES ($key, $kind, $id)", cancellationToken,
                        ("$key", key), ("$kind", kind), ("$id", id.ToString())).ConfigureAwait(false);
                }
            }

            foreach (RecordTarget deleted in records.Deleted)
            {
                await ExecuteAsync(tx, "INSERT INTO deletions (feed_key, author, id) VALUES ($key, $author, $id)", cancellationToken,
                    ("$key", key), ("$author", deleted.Author.ToString()), ("$id", deleted.Id.ToString())).ConfigureAwait(false);
            }

            if (snapshot.Feed.Kind == FeedKind.Main)
            {
                await ExecuteAsync(tx, "DELETE FROM profiles WHERE owner = $owner", cancellationToken, ("$owner", snapshot.Owner.ToString())).ConfigureAwait(false);
                if (snapshot.Profile is ProfileRecord profile)
                {
                    await ExecuteAsync(tx, "INSERT INTO profiles (owner, name, avatar, bio, seq) VALUES ($owner, $name, $avatar, $bio, $seq)", cancellationToken,
                        ("$owner", snapshot.Owner.ToString()), ("$name", profile.Name), ("$avatar", profile.Avatar), ("$bio", profile.Body), ("$seq", profile.Seq)).ConfigureAwait(false);
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task RemoveFeedAsync(IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return WriteAsync(async tx =>
        {
            await ExecuteAsync(tx, "DELETE FROM feeds WHERE feed_key = $key", cancellationToken, ("$key", FeedKey(owner, feed))).ConfigureAwait(false);
            if (feed.Kind == FeedKind.Main)
            {
                await ExecuteAsync(tx, "DELETE FROM profiles WHERE owner = $owner", cancellationToken, ("$owner", owner.ToString())).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task ReplaceSelfStateAsync(SelfState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return WriteAsync(async tx =>
        {
            await ExecuteAsync(tx, "DELETE FROM friends; DELETE FROM read_markers;", cancellationToken).ConfigureAwait(false);
            foreach (FriendView friend in state.Friends.Values)
            {
                await ExecuteAsync(tx, "INSERT INTO friends (identity, status, name, relay, since_ms, audiences) VALUES ($identity, $status, $name, $relay, $since, $audiences)", cancellationToken,
                    ("$identity", friend.Identity.ToString()), ("$status", friend.Status.ToString()), ("$name", friend.Name), ("$relay", friend.Relay),
                    ("$since", friend.Since.ToUnixTimeMilliseconds()), ("$audiences", string.Join('\n', friend.Audiences))).ConfigureAwait(false);
            }

            foreach ((string feedId, Ulid upto) in state.ReadMarkers)
            {
                await ExecuteAsync(tx, "INSERT INTO read_markers (feed_id, upto) VALUES ($feed, $upto)", cancellationToken, ("$feed", feedId), ("$upto", upto.ToString())).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task SetChainAsync(IdentityKey owner, FeedName feed, SigningKey signer, long tipSeq, HashValue? head, DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return WriteAsync(async tx =>
        {
            await UpsertFeedAsync(tx, owner, feed, null, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(tx, """
                INSERT INTO chains (feed_key, signer, tip_seq, head, synced_ms) VALUES ($key, $signer, $tip, $head, $synced)
                ON CONFLICT (feed_key, signer) DO UPDATE SET tip_seq = excluded.tip_seq, head = excluded.head, synced_ms = excluded.synced_ms
                """, cancellationToken, ("$key", FeedKey(owner, feed)), ("$signer", signer.ToString()), ("$tip", tipSeq), ("$head", head?.ToString()),
                ("$synced", syncedAt.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task SetMediaStateAsync(IdentityKey owner, FeedName feed, string path, MediaState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(path);
        return WriteAsync(tx => ExecuteAsync(tx, "UPDATE attachments SET state = $state WHERE path = $path AND rec IN (SELECT rec FROM records WHERE feed_key = $key)", cancellationToken,
            ("$state", state.ToString()), ("$path", path), ("$key", FeedKey(owner, feed))), cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IndexedRecord>> TimelineAsync(int limit, Ulid? before, CancellationToken cancellationToken)
    {
        return QueryRecordsAsync("r.kind = 'post' AND ($before IS NULL OR r.id < $before)", "id DESC, author DESC", limit, cancellationToken, ("$before", before?.ToString()));
    }

    /// <inheritdoc />
    public async Task<IndexedRecord?> RecordAsync(RecordTarget key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        IReadOnlyList<IndexedRecord> found = await QueryRecordsAsync("r.kind IN ('post', 'chat', 'comment') AND r.author = $author AND r.id = $id", "id", 1, cancellationToken,
            ("$author", key.Author.ToString()), ("$id", key.Id.ToString())).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    /// <inheritdoc />
    public async Task<IndexedProfile?> ProfileAsync(IdentityKey owner, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, "SELECT name, bio, avatar FROM profiles WHERE owner = $owner", ("$owner", owner.ToString()));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? new IndexedProfile(owner, reader.GetString(0), reader.GetString(1), NullableString(reader, 2)) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<IdentityKey, DateTimeOffset>> LastSyncedAsync(CancellationToken cancellationToken)
    {
        Dictionary<IdentityKey, DateTimeOffset> synced = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, "SELECT f.owner, MAX(c.synced_ms) FROM chains c JOIN feeds f ON f.feed_key = c.feed_key GROUP BY f.owner");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            synced[IdentityKey.Parse(reader.GetString(0))] = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        }

        return synced;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IndexedRecord>> CommentsAsync(RecordTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return QueryRecordsAsync("r.kind = 'comment' AND r.target_author = $author AND r.target_id = $id", "id, author", int.MaxValue, cancellationToken,
            ("$author", target.Author.ToString()), ("$id", target.Id.ToString()));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReactionCount>> ReactionsAsync(RecordTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        List<(string Reaction, string Author)> rows = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, $"""
            SELECT reaction, author FROM (
                SELECT r.reaction, r.author, ROW_NUMBER() OVER (PARTITION BY r.author, r.id ORDER BY r.feed_key) AS copy
                FROM records r WHERE r.kind = 'reaction' AND r.target_author = $author AND r.target_id = $id AND {LiveFilter}
            ) WHERE copy = 1
            """, ("$author", target.Author.ToString()), ("$id", target.Id.ToString()));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        return [.. rows.GroupBy(r => r.Reaction, StringComparer.Ordinal)
            .Select(g => new ReactionCount(g.Key, g.Select(r => r.Author).Distinct(StringComparer.Ordinal).Count(), [.. g.Select(r => r.Author).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(IdentityKey.Parse)]))
            .OrderByDescending(r => r.Count).ThenBy(r => r.Reaction, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PersonReaction>> ReactionsByAsync(IdentityKey person, IReadOnlyCollection<RecordTarget> targets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return [];
        }

        // One query for a whole page: the targets as a JSON array of [author, id] pairs, looked up in records_by_target.
        string pairs = JsonSerializer.Serialize(targets.Select(t => new[] { t.Author.ToString(), t.Id.ToString() }));
        List<PersonReaction> reactions = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, $"""
            SELECT DISTINCT r.target_author, r.target_id, r.id, r.reaction FROM json_each($targets) t
            JOIN records r ON r.target_author = json_extract(t.value, '$[0]') AND r.target_id = json_extract(t.value, '$[1]') AND r.kind = 'reaction'
            WHERE r.author = $person AND {LiveFilter}
            ORDER BY r.id
            """, ("$targets", pairs), ("$person", person.ToString()));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            reactions.Add(new PersonReaction(new RecordTarget(IdentityKey.Parse(reader.GetString(0)), Ulid.Parse(reader.GetString(1))), Ulid.Parse(reader.GetString(2)), reader.GetString(3)));
        }

        return reactions;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IndexedRecord>> ChatAsync(IdentityKey self, IdentityKey peer, int limit, Ulid? before, CancellationToken cancellationToken)
    {
        return QueryRecordsAsync("r.kind = 'chat' AND r.feed_key IN ($mine, $theirs) AND ($before IS NULL OR r.id < $before)", "id DESC, author DESC", limit, cancellationToken,
            ("$mine", FeedKey(self, FeedName.ChatTo(peer))), ("$theirs", FeedKey(peer, FeedName.ChatTo(self))), ("$before", before?.ToString()));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<IndexedRecord>> SearchAsync(string words, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(words);
        string? match = ToFtsQuery(words);
        return match is null
            ? Task.FromResult<IReadOnlyList<IndexedRecord>>([])
            : QueryRecordsAsync("r.rec IN (SELECT rowid FROM search WHERE search MATCH $match)", "id DESC, author DESC", limit, cancellationToken, ("$match", match));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, int>> UnreadAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, int> unread = new(StringComparer.Ordinal);
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, $"""
            SELECT f.feed_id, COUNT(DISTINCT r.author || ' ' || r.id) FROM records r
            JOIN feeds f ON f.feed_key = r.feed_key
            LEFT JOIN read_markers m ON m.feed_id = f.feed_id
            WHERE r.kind IN ('post', 'chat') AND (m.upto IS NULL OR r.id > m.upto) AND {LiveFilter}
            GROUP BY f.feed_id
            """);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            unread[reader.GetString(0)] = reader.GetInt32(1);
        }

        return unread;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FriendView>> FriendsAsync(CancellationToken cancellationToken)
    {
        List<FriendView> friends = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, "SELECT identity, status, name, relay, since_ms, audiences FROM friends ORDER BY identity");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string audiences = reader.GetString(5);
            friends.Add(new FriendView(
                IdentityKey.Parse(reader.GetString(0)), Enum.Parse<FriendStatus>(reader.GetString(1)), NullableString(reader, 2), NullableString(reader, 3),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)), audiences.Length == 0 ? [] : audiences.Split('\n')));
        }

        return friends;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FeedFile>> FilesAsync(IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        List<FeedFile> files = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, "SELECT path, hash, size, modified_ms FROM files WHERE feed_key = $key ORDER BY path", ("$key", FeedKey(owner, feed)));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            files.Add(new FeedFile(reader.GetString(0), HashValue.Parse(reader.GetString(1)), reader.GetInt64(2), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3))));
        }

        return files;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(IdentityKey Owner, FeedName Feed)>> FeedsAsync(CancellationToken cancellationToken)
    {
        List<(IdentityKey, FeedName)> feeds = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = Command(connection, "SELECT owner, name FROM feeds ORDER BY feed_key");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (FeedName.TryParse(reader.GetString(1), out FeedName? feed))
            {
                feeds.Add((IdentityKey.Parse(reader.GetString(0)), feed));
            }
        }

        return feeds;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _writer.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }

    /// <summary>
    /// Turns user input into an FTS5 query that can only mean "all of these words": each word becomes a quoted
    /// string, so operators, columns and syntax errors can't come from the user. Returns null for no words.
    /// </summary>
    internal static string? ToFtsQuery(string words)
    {
        string[] terms = [.. words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(16)];
        return terms.Length == 0 ? null : string.Join(' ', terms.Select(t => "\"" + t.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
    }

    private static string FeedKey(IdentityKey owner, FeedName feed)
    {
        return $"{owner}/{feed.Name}";
    }

    private static async Task<bool> IsUsableAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteConnection probe = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            await probe.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand version = Command(probe, "PRAGMA user_version");
            if (Convert.ToInt64(await version.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != IndexSchema.Version)
            {
                return false;
            }

            await using SqliteCommand check = Command(probe, "PRAGMA quick_check");
            return (string?)await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) == "ok";
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private async Task<SqliteConnection> OpenReaderAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_readConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private async Task<IReadOnlyList<IndexedRecord>> QueryRecordsAsync(string filter, string order, int limit, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        List<(long Rec, IndexedRecord Record)> rows = [];
        await using SqliteConnection connection = await OpenReaderAsync(cancellationToken).ConfigureAwait(false);

        // One reading: without it, a feed replaced between the two queries gives records without their attachments (5.28).
        await using SqliteTransaction reading = connection.BeginTransaction(deferred: true);
        await using (SqliteCommand command = Command(connection, string.Format(CultureInfo.InvariantCulture, SelectRecordsFormat, filter, order), [.. parameters, ("$limit", (long)limit)]))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!FeedName.TryParse(reader.GetString(2), out FeedName? feed))
                {
                    continue;
                }

                RecordKind kind = Enum.Parse<RecordKind>(reader.GetString(3), ignoreCase: true);
                RecordTarget key = new(IdentityKey.Parse(reader.GetString(4)), Ulid.Parse(reader.GetString(5)));
                rows.Add((reader.GetInt64(0), new IndexedRecord(IdentityKey.Parse(reader.GetString(1)), feed, kind, key, reader.GetString(6), !reader.IsDBNull(7),
                    NullableString(reader, 8), [], reader.GetInt32(9), reader.GetInt32(10))
                { Generator = NullableString(reader, 11) }));
            }
        }

        if (rows.Count == 0)
        {
            return [];
        }

        Dictionary<long, List<IndexedAttachment>> attachments = [];
        string ids = string.Join(',', rows.Select(r => r.Rec.ToString(CultureInfo.InvariantCulture)));
        await using (SqliteCommand command = Command(connection, $"SELECT rec, path, thumb, mime, size, file_hash, blob, hash, part_size, state FROM attachments WHERE rec IN ({ids}) ORDER BY rec, ordinal"))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                Attachment a = new(reader.GetString(1), NullableString(reader, 2), reader.GetString(3), reader.GetInt64(4), HashValue.Parse(reader.GetString(5)),
                    Enum.Parse<BlobKind>(reader.GetString(6)), HashValue.Parse(reader.GetString(7)), reader.IsDBNull(8) ? null : reader.GetInt64(8));
                if (!attachments.TryGetValue(reader.GetInt64(0), out List<IndexedAttachment>? list))
                {
                    list = [];
                    attachments[reader.GetInt64(0)] = list;
                }

                list.Add(new IndexedAttachment(a, Enum.Parse<MediaState>(reader.GetString(9))));
            }
        }

        return [.. rows.Select(r => attachments.TryGetValue(r.Rec, out List<IndexedAttachment>? list) ? r.Record with { Attachments = list } : r.Record)];
    }

    private async Task WriteAsync(Func<SqliteTransaction, Task> write, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteTransaction tx = (SqliteTransaction)await _writer.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await write(tx).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task UpsertFeedAsync(SqliteTransaction tx, IdentityKey owner, FeedName feed, DateTimeOffset? materialized, CancellationToken cancellationToken)
    {
        await ExecuteAsync(tx, """
            INSERT INTO feeds (feed_key, owner, name, feed_id, materialized_ms) VALUES ($key, $owner, $name, $feedId, $materialized)
            ON CONFLICT (feed_key) DO UPDATE SET materialized_ms = COALESCE(excluded.materialized_ms, feeds.materialized_ms)
            """, cancellationToken, ("$key", FeedKey(owner, feed)), ("$owner", owner.ToString()), ("$name", feed.Name), ("$feedId", feed.FeedId(owner).ToHex()),
            ("$materialized", materialized?.ToUnixTimeMilliseconds())).ConfigureAwait(false);
    }

    private static async Task<long> InsertRecordAsync(
        SqliteTransaction tx, string key, string kind, RecordTarget record, RecordTarget? target, string? reaction, string body, Ulid? editId, CancellationToken cancellationToken, string? generator = null)
    {
        await using SqliteCommand command = Command(tx, """
            INSERT INTO records (feed_key, kind, author, id, target_author, target_id, reaction, body, edit_id, generator)
            VALUES ($key, $kind, $author, $id, $targetAuthor, $targetId, $reaction, $body, $editId, $generator) RETURNING rec
            """, ("$key", key), ("$kind", kind), ("$author", record.Author.ToString()), ("$id", record.Id.ToString()), ("$targetAuthor", target?.Author.ToString()),
            ("$targetId", target?.Id.ToString()), ("$reaction", reaction), ("$body", body), ("$editId", editId?.ToString()), ("$generator", generator));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static Task ExecuteAsync(SqliteTransaction tx, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        return ExecuteAsync(tx.Connection!, tx, sql, cancellationToken, parameters);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction? tx, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = Command(connection, sql, parameters);
        command.Transaction = tx;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = Command(tx.Connection!, sql, parameters);
        command.Transaction = tx;
        return command;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
