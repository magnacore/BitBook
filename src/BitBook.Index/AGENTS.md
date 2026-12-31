# src/BitBook.Index/AGENTS.md

## Purpose

The SQLite index at `.local/index.db` (analysis §7.11): timeline, comments, reactions, chats, search, unread counts, friends, media and chain sync state. It's a disposable cache of the folder (invariant 3).

## Ownership

Everything under `src/BitBook.Index/`. Repo-wide and `src/` rules stay in the parent docs.

## Local Contracts

- **Never the truth.** Every row derives from the folder through Core (`FeedRecords`, `SelfState`). The index never reads the folder itself: the daemon loads a feed with Core's `FeedLoader` and passes `FeedSnapshot.From(loaded)`. The only local-only state is what the folder can't tell (a download in progress or failed, a local prune), and losing it is harmless.
- **Never migrated.** A schema change bumps `IndexSchema.Version`; an index at another version, or one failing `PRAGMA quick_check`, is deleted and recreated, and `WasRebuilt` makes the daemon index every feed again. `OpenAsync` only deletes files named `*.db`, and recreates `.local/` if it was deleted (SPEC §4.2).
- **One writer.** `IIndexWriter` belongs to the daemon's single writer queue (invariant 1). A feed is replaced in one transaction, so readers (their own read-only connections, WAL) see a whole feed or the previous one, never half. **A read of more than one query runs in one transaction** (TODO 5.28): row numbers change with every replacement, so records and attachments read apart gave posts without their photos, and an edit saved from such a post would have dropped them.
- **One copy per record.** A comment or reaction may sit in two feeds (the commenter's outbox and the post author's copy). Readers pick one row per (author, id), the copy with the latest edit, and hide a record that any feed deletes (the delete is the author's own, SPEC §6.6). A comment or reaction that the **post's own feed removed** (`removals`, from the feed's tombstones: the post author's moderation) is hidden too, wherever another copy sits.
- **A page costs a page, not the whole index.** Queries that return a page (timeline, chats, search) choose the page's keys first, ordered and limited on an index, and only then pick copies and count comments and reactions for those (`SelectRecords`'s `page`). Working anything out per match before the `LIMIT` makes every page as slow as all records held (TODO 5.4: 270 ms a page at 25,000 posts, 7 ms after). Orders stay functions of `id` and `author`, so choosing keys first returns the same rows.
- **Search input is words, not syntax.** `ToFtsQuery` quotes every term, so user input can't use FTS5 operators or cause syntax errors. SQL fragments in queries are constants; values are always parameters.

## Work Guidance

- Package: Microsoft.Data.Sqlite (D9) with SQLitePCLRaw's bundled `e_sqlite3`, which includes FTS5.
- Tests use real files under the test output folder (`bin/…/index-tests/`), never `/tmp`, and cover rebuild, dedupe, deletes, hostile search input, media state and parallel reads during writes.

## Verification

- `./build.sh dotnet` (`tests/BitBook.Index.Tests`)
- `./build.sh scale` after changes to queries or the schema: timeline latency, indexing time and index size at 150 friends and six months ([docs/validation/stage-5-scale.md](../../docs/validation/stage-5-scale.md)).

## Child DOX Index

None.
