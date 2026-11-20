// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Index;

/// <summary>
/// The schema of <c>.local/index.db</c>. It's a cache (analysis §7.11): a different <see cref="Version"/> is never
/// migrated, the file is rebuilt from the folder instead.
/// </summary>
internal static class IndexSchema
{
    /// <summary>Stored in <c>PRAGMA user_version</c>. Bump it with every change below.</summary>
    public const int Version = 3;

    /// <summary>
    /// One <c>records</c> table for posts, chats, comments and reactions (by <c>kind</c>), so full-text search and
    /// deletes have one path. A comment may be in two feeds (the commenter's outbox and the post author's copy), so
    /// readers pick one copy per (author, id) and honour a delete found in any feed.
    /// </summary>
    public const string Create = """
        CREATE TABLE feeds (
            feed_key TEXT PRIMARY KEY,
            owner TEXT NOT NULL,
            name TEXT NOT NULL,
            feed_id TEXT NOT NULL UNIQUE,
            materialized_ms INTEGER
        ) WITHOUT ROWID;

        CREATE TABLE files (
            feed_key TEXT NOT NULL REFERENCES feeds(feed_key) ON DELETE CASCADE,
            path TEXT NOT NULL,
            hash TEXT NOT NULL,
            size INTEGER NOT NULL,
            modified_ms INTEGER NOT NULL,
            PRIMARY KEY (feed_key, path)
        ) WITHOUT ROWID;

        CREATE TABLE records (
            rec INTEGER PRIMARY KEY,
            feed_key TEXT NOT NULL REFERENCES feeds(feed_key) ON DELETE CASCADE,
            kind TEXT NOT NULL CHECK (kind IN ('post', 'chat', 'comment', 'reaction')),
            author TEXT NOT NULL,
            id TEXT NOT NULL,
            target_author TEXT,
            target_id TEXT,
            reaction TEXT,
            body TEXT NOT NULL,
            edit_id TEXT,
            generator TEXT,
            UNIQUE (feed_key, author, id)
        );
        CREATE INDEX records_by_kind ON records (kind, id DESC);
        CREATE INDEX records_by_target ON records (target_author, target_id, kind);
        CREATE INDEX records_by_key ON records (author, id);
        CREATE INDEX records_by_feed ON records (feed_key, kind, id);

        CREATE TABLE attachments (
            rec INTEGER NOT NULL REFERENCES records(rec) ON DELETE CASCADE,
            ordinal INTEGER NOT NULL,
            path TEXT NOT NULL,
            thumb TEXT,
            mime TEXT NOT NULL,
            size INTEGER NOT NULL,
            file_hash TEXT NOT NULL,
            blob TEXT NOT NULL,
            hash TEXT NOT NULL,
            part_size INTEGER,
            state TEXT NOT NULL,
            PRIMARY KEY (rec, ordinal)
        ) WITHOUT ROWID;

        CREATE TABLE deletions (
            feed_key TEXT NOT NULL REFERENCES feeds(feed_key) ON DELETE CASCADE,
            author TEXT NOT NULL,
            id TEXT NOT NULL,
            PRIMARY KEY (feed_key, author, id)
        ) WITHOUT ROWID;
        CREATE INDEX deletions_by_key ON deletions (author, id);
        CREATE TABLE removals (
            feed_key TEXT NOT NULL REFERENCES feeds(feed_key) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            id TEXT NOT NULL,
            PRIMARY KEY (feed_key, kind, id)
        ) WITHOUT ROWID;

        CREATE TABLE profiles (
            owner TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            avatar TEXT,
            bio TEXT NOT NULL,
            seq INTEGER NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE friends (
            identity TEXT PRIMARY KEY,
            status TEXT NOT NULL,
            name TEXT,
            relay TEXT,
            since_ms INTEGER NOT NULL,
            audiences TEXT NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE read_markers (
            feed_id TEXT PRIMARY KEY,
            upto TEXT NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE chains (
            feed_key TEXT NOT NULL REFERENCES feeds(feed_key) ON DELETE CASCADE,
            signer TEXT NOT NULL,
            tip_seq INTEGER NOT NULL,
            head TEXT,
            synced_ms INTEGER NOT NULL,
            PRIMARY KEY (feed_key, signer)
        ) WITHOUT ROWID;

        CREATE VIRTUAL TABLE search USING fts5(body, content = 'records', content_rowid = 'rec', tokenize = 'unicode61 remove_diacritics 2');
        CREATE TRIGGER records_search_insert AFTER INSERT ON records WHEN new.kind <> 'reaction' BEGIN
            INSERT INTO search (rowid, body) VALUES (new.rec, new.body);
        END;
        CREATE TRIGGER records_search_delete AFTER DELETE ON records WHEN old.kind <> 'reaction' BEGIN
            INSERT INTO search (search, rowid, body) VALUES ('delete', old.rec, old.body);
        END;
        """;
}
