// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;

namespace BitBook.Index;

/// <summary>A verified file of a feed as it is in the folder: what reconciliation compares against.</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Hash">Its verified BLAKE3 hash.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">Its last-write time when it was indexed.</param>
public sealed record IndexedFile(string Path, HashValue Hash, long Size, DateTimeOffset Modified);

/// <summary>A file as it is on disk now (no hash: hashing is only needed when it changed).</summary>
/// <param name="Path">The feed path.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">Its last-write time.</param>
public sealed record FolderFile(string Path, long Size, DateTimeOffset Modified);

/// <summary>
/// One materialized feed, ready to index: the records view (edits and deletes applied), the resolved profile for
/// <c>main</c>, and every verified file. The daemon builds it from the folder; the index never reads the folder itself.
/// </summary>
/// <param name="Owner">The feed owner.</param>
/// <param name="Feed">The feed.</param>
/// <param name="Records">The records view.</param>
/// <param name="Files">Every file of the feed in the folder, verified.</param>
/// <param name="Profile">The current <c>profile.md</c> (main feeds only).</param>
public sealed record FeedSnapshot(IdentityKey Owner, FeedName Feed, FeedRecords Records, IReadOnlyList<IndexedFile> Files, ProfileRecord? Profile = null);

/// <summary>Where an attachment's file stands on this device.</summary>
public enum MediaState
{
    /// <summary>Not downloaded (by policy, or not yet).</summary>
    Missing,

    /// <summary>In the folder and verified.</summary>
    Present,

    /// <summary>Being downloaded.</summary>
    Downloading,

    /// <summary>The last download failed.</summary>
    Failed,

    /// <summary>Removed by local retention; never fetched again (SPEC §13).</summary>
    Pruned,
}

/// <summary>An attachment and its download state.</summary>
/// <param name="Attachment">The attachment as the record (or its latest edit) lists it.</param>
/// <param name="State">Its state on this device.</param>
public sealed record IndexedAttachment(Attachment Attachment, MediaState State);

/// <summary>A post, chat message or comment as the GUI lists it.</summary>
/// <param name="FeedOwner">The owner of the feed it's in.</param>
/// <param name="Feed">The feed it's in.</param>
/// <param name="Kind">Post, chat or comment.</param>
/// <param name="Key">Its author and ULID.</param>
/// <param name="Body">The current body (the latest edit applied).</param>
/// <param name="Edited">Whether an edit is in effect.</param>
/// <param name="AuthorName">The author's profile name, if known.</param>
/// <param name="Attachments">Its attachments.</param>
/// <param name="CommentCount">Live comments on it (posts).</param>
/// <param name="ReactionCount">Live reactions to it.</param>
public sealed record IndexedRecord(
    IdentityKey FeedOwner, FeedName Feed, RecordKind Kind, RecordTarget Key, string Body, bool Edited, string? AuthorName,
    IReadOnlyList<IndexedAttachment> Attachments, int CommentCount, int ReactionCount)
{
    /// <summary>The time from the ULID.</summary>
    public DateTimeOffset Created => Key.Id.Time;
}

/// <summary>How many people reacted with one reaction.</summary>
/// <param name="Reaction">The emoji or short string.</param>
/// <param name="Count">How many.</param>
/// <param name="Authors">Who, sorted.</param>
public sealed record ReactionCount(string Reaction, int Count, IReadOnlyList<IdentityKey> Authors);

/// <summary>What changed in one feed's folder since it was indexed.</summary>
/// <param name="Added">Files on disk that aren't indexed.</param>
/// <param name="Removed">Indexed files missing from disk.</param>
/// <param name="Changed">Files whose size or time changed: hash them before trusting them.</param>
public sealed record FeedDrift(IReadOnlyList<FolderFile> Added, IReadOnlyList<IndexedFile> Removed, IReadOnlyList<FolderFile> Changed)
{
    /// <summary>Whether the feed must be materialized again.</summary>
    public bool IsDirty => Added.Count + Removed.Count + Changed.Count != 0;
}

/// <summary>Writes the index. Only the daemon's single writer queue holds one (invariant 1, analysis §7.11).</summary>
public interface IIndexWriter
{
    /// <summary>Replaces everything indexed for one feed with a new snapshot, in one transaction.</summary>
    public Task ReplaceFeedAsync(FeedSnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>Removes a feed and everything indexed for it (a purge, or an unfriended feed).</summary>
    public Task RemoveFeedAsync(IdentityKey owner, FeedName feed, CancellationToken cancellationToken);

    /// <summary>Replaces the friends list and read markers from the folded self feed.</summary>
    public Task ReplaceSelfStateAsync(SelfState state, CancellationToken cancellationToken);

    /// <summary>Records how far one chain of a feed is synced.</summary>
    public Task SetChainAsync(IdentityKey owner, FeedName feed, SigningKey signer, long tipSeq, HashValue? head, DateTimeOffset syncedAt, CancellationToken cancellationToken);

    /// <summary>Sets the download state of an attachment file.</summary>
    public Task SetMediaStateAsync(IdentityKey owner, FeedName feed, string path, MediaState state, CancellationToken cancellationToken);
}

/// <summary>Reads the index. Readers may run in parallel with the writer (WAL).</summary>
public interface IIndexReader
{
    /// <summary>The posts of every feed, newest first, before an optional ULID cursor.</summary>
    public Task<IReadOnlyList<IndexedRecord>> TimelineAsync(int limit, Ulid? before, CancellationToken cancellationToken);

    /// <summary>The live comments on a record, oldest first, one per comment even when two feeds carry it.</summary>
    public Task<IReadOnlyList<IndexedRecord>> CommentsAsync(RecordTarget target, CancellationToken cancellationToken);

    /// <summary>The live reactions to a record, grouped.</summary>
    public Task<IReadOnlyList<ReactionCount>> ReactionsAsync(RecordTarget target, CancellationToken cancellationToken);

    /// <summary>A chat with a friend, both directions, newest first.</summary>
    public Task<IReadOnlyList<IndexedRecord>> ChatAsync(IdentityKey self, IdentityKey peer, int limit, Ulid? before, CancellationToken cancellationToken);

    /// <summary>Full-text search over posts, chats and comments. The query is plain words, never FTS syntax.</summary>
    public Task<IReadOnlyList<IndexedRecord>> SearchAsync(string words, int limit, CancellationToken cancellationToken);

    /// <summary>Unread posts and chat messages per feed ID (hex), after the self feed's read markers.</summary>
    public Task<IReadOnlyDictionary<string, int>> UnreadAsync(CancellationToken cancellationToken);

    /// <summary>The friends list.</summary>
    public Task<IReadOnlyList<FriendView>> FriendsAsync(CancellationToken cancellationToken);

    /// <summary>The files indexed for a feed, for reconciliation.</summary>
    public Task<IReadOnlyList<IndexedFile>> FilesAsync(IdentityKey owner, FeedName feed, CancellationToken cancellationToken);

    /// <summary>Every feed the index holds.</summary>
    public Task<IReadOnlyList<(IdentityKey Owner, FeedName Feed)>> FeedsAsync(CancellationToken cancellationToken);
}
