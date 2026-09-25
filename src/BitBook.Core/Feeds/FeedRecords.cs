// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Records;

namespace BitBook.Core.Feeds;

/// <summary>A post, chat message or comment as it should be shown: the latest edit applied.</summary>
/// <param name="Record">The original record (never modified, SPEC §6.6).</param>
/// <param name="Body">The current body: the latest edit's, or the original.</param>
/// <param name="Attachments">The current attachments: the latest edit's, or the original's (SPEC §6.6, E5).</param>
/// <param name="LatestEdit">The edit in effect, if any.</param>
public sealed record RecordView(Record Record, string Body, IReadOnlyList<Attachment> Attachments, EditRecord? LatestEdit)
{
    /// <summary>The record's key: its author and ULID.</summary>
    public RecordTarget Key => new(Record.Author, Record.Id);
}

/// <summary>
/// The records of one feed with edits and deletes applied (SPEC §6.4, §6.6). Build it from records that already
/// passed <see cref="RecordValidator"/> in this feed. The result depends only on the set, never on arrival order,
/// and an edit or delete that arrives before its target is applied once the target arrives.
/// </summary>
public sealed class FeedRecords
{
    private readonly Dictionary<RecordTarget, RecordView> _views;
    private readonly Dictionary<RecordTarget, List<RecordView>> _comments;
    private readonly Dictionary<RecordTarget, List<ReactionRecord>> _reactions;

    private FeedRecords(
        Dictionary<RecordTarget, RecordView> views,
        Dictionary<RecordTarget, List<RecordView>> comments,
        Dictionary<RecordTarget, List<ReactionRecord>> reactions,
        HashSet<RecordTarget> deleted,
        IReadOnlyList<Record> pending,
        IReadOnlyList<Record> duplicates,
        IReadOnlyList<Record> other)
    {
        _views = views;
        _comments = comments;
        _reactions = reactions;
        Deleted = deleted;
        Pending = pending;
        Duplicates = duplicates;
        Other = other;
        Posts = [.. views.Values.Where(v => v.Record is PostRecord).OrderBy(v => v.Record.Id)];
        Chats = [.. views.Values.Where(v => v.Record is ChatRecord).OrderBy(v => v.Record.Id)];
        Comments = [.. views.Values.Where(v => v.Record is CommentRecord).OrderBy(v => v.Record.Id)];
        Reactions = [.. reactions.Values.SelectMany(r => r).OrderBy(r => r.Id)];
    }

    /// <summary>The live posts, oldest first.</summary>
    public IReadOnlyList<RecordView> Posts { get; }

    /// <summary>The live chat messages, oldest first.</summary>
    public IReadOnlyList<RecordView> Chats { get; }

    /// <summary>Every live comment in the feed, oldest first.</summary>
    public IReadOnlyList<RecordView> Comments { get; }

    /// <summary>Every live reaction in the feed, oldest first.</summary>
    public IReadOnlyList<ReactionRecord> Reactions { get; }

    /// <summary>Every record a delete targets, whether or not it's here (SPEC §6.6).</summary>
    public IReadOnlySet<RecordTarget> Deleted { get; }

    /// <summary>Edits and deletes whose target isn't in this feed (yet).</summary>
    public IReadOnlyList<Record> Pending { get; }

    /// <summary>Records sharing an author and ULID with another record: none of them is shown. Quarantine them.</summary>
    public IReadOnlyList<Record> Duplicates { get; }

    /// <summary>Records of unknown kinds, and profiles (resolved as state, SPEC §6.5): stored, not shown.</summary>
    public IReadOnlyList<Record> Other { get; }

    /// <summary>Builds the view.</summary>
    public static FeedRecords Build(IEnumerable<Record> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        List<Record> all = [.. records];
        List<Record> duplicates = [.. all.GroupBy(r => new RecordTarget(r.Author, r.Id)).Where(g => g.Count() > 1).SelectMany(g => g)];
        HashSet<Record> excluded = [.. duplicates];
        List<Record> unique = [.. all.Where(r => !excluded.Contains(r))];

        // An edit or delete only ever applies to its own author's record (SPEC §6.6): the validator checked that
        // target.author is the author, and targets are keyed by (author, id).
        HashSet<RecordTarget> deleted = [.. unique.OfType<DeleteRecord>().Select(d => d.Target)];
        Dictionary<RecordTarget, EditRecord> latestEdit = unique.OfType<EditRecord>()
            .GroupBy(e => e.Target)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Id)!);

        Dictionary<RecordTarget, RecordView> views = [];
        Dictionary<RecordTarget, List<ReactionRecord>> reactions = [];
        List<Record> other = [];
        HashSet<RecordTarget> present = [];
        foreach (Record record in unique)
        {
            RecordTarget key = new(record.Author, record.Id);
            present.Add(key);
            switch (record)
            {
                case PostRecord or ChatRecord or CommentRecord when !deleted.Contains(key):
                    // The latest edit's attachments are the record's attachments (E5); comments have none.
                    EditRecord? edit = latestEdit.GetValueOrDefault(key);
                    IReadOnlyList<Attachment> attachments = record switch
                    {
                        PostRecord p => edit?.Attachments ?? p.Attachments,
                        ChatRecord c => edit?.Attachments ?? c.Attachments,
                        _ => [],
                    };
                    views[key] = new RecordView(record, edit?.Body ?? record.Body, attachments, edit);
                    break;
                case ReactionRecord reaction when !deleted.Contains(key):
                    Bucket(reactions, reaction.Target).Add(reaction);
                    break;
                case ProfileRecord or UnknownRecord:
                    other.Add(record);
                    break;
            }
        }

        Dictionary<RecordTarget, List<RecordView>> comments = [];
        foreach (RecordView view in views.Values.Where(v => v.Record is CommentRecord).OrderBy(v => v.Record.Id))
        {
            Bucket(comments, ((CommentRecord)view.Record).Target).Add(view);
        }

        foreach (List<ReactionRecord> list in reactions.Values)
        {
            list.Sort((a, b) => a.Id.CompareTo(b.Id));
        }

        List<Record> pending = [.. unique
            .Where(r => r is EditRecord or DeleteRecord)
            .Where(r => !present.Contains(r is EditRecord e ? e.Target : ((DeleteRecord)r).Target))
            .OrderBy(r => r.Id)];
        other.Sort((a, b) => a.Id.CompareTo(b.Id));
        return new FeedRecords(views, comments, reactions, deleted, pending, duplicates, other);
    }

    /// <summary>A live post, chat message or comment by its key, or <see langword="null"/>.</summary>
    public RecordView? Find(RecordTarget key)
    {
        return _views.GetValueOrDefault(key);
    }

    /// <summary>The live comments on a record, oldest first.</summary>
    public IReadOnlyList<RecordView> CommentsOn(RecordTarget target)
    {
        return _comments.TryGetValue(target, out List<RecordView>? list) ? list : [];
    }

    /// <summary>The live reactions to a record, oldest first.</summary>
    public IReadOnlyList<ReactionRecord> ReactionsOn(RecordTarget target)
    {
        return _reactions.TryGetValue(target, out List<ReactionRecord>? list) ? list : [];
    }

    private static List<TValue> Bucket<TValue>(Dictionary<RecordTarget, List<TValue>> map, RecordTarget key)
    {
        if (!map.TryGetValue(key, out List<TValue>? list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }
}
