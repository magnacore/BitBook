// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;
using BitBook.Core.Tests;
using Microsoft.Data.Sqlite;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Index.Tests;

/// <summary>The SQLite index: a rebuildable cache of the folder (analysis §7.11).</summary>
public sealed class SqliteIndexTests : IAsyncLifetime
{
    private static readonly JsonElement Users = TestVectors.Json("keys.json").GetProperty("users");
    private static readonly IdentityKey Alice = IdentityKey.Parse(Users[0].GetProperty("identity").Str("bech32m"));
    private static readonly IdentityKey Bob = IdentityKey.Parse(Users[1].GetProperty("identity").Str("bech32m"));
    private static readonly DateTimeOffset Time = Rfc3339.Parse("2026-09-25T12:00:00Z");

    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "index-tests", Guid.NewGuid().ToString("N"));
    private readonly Ed25519KeyPair _alice = Ed25519KeyPair.FromSeed(Users[0].GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
    private readonly Ed25519KeyPair _bob = Ed25519KeyPair.FromSeed(Users[1].GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
    private SqliteIndex _index = null!;

    private string DbPath => Path.Combine(_directory, "index.db");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _index = await SqliteIndex.OpenAsync(DbPath, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _index.DisposeAsync();
        _alice.Dispose();
        _bob.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task AnIndexSurvivesReopeningAndAWrongVersionOrCorruptFileIsRebuilt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.True(_index.WasRebuilt);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, Post(0, "hello")), ct);
        await _index.DisposeAsync();

        _index = await SqliteIndex.OpenAsync(DbPath, ct);
        Assert.False(_index.WasRebuilt);
        Assert.Single(await _index.TimelineAsync(10, null, ct));
        await _index.DisposeAsync();

        await using (SqliteConnection raw = new($"Data Source={DbPath};Pooling=False"))
        {
            await raw.OpenAsync(ct);
            await using SqliteCommand bump = raw.CreateCommand();
            bump.CommandText = "PRAGMA user_version = 99";
            await bump.ExecuteNonQueryAsync(ct);
        }

        _index = await SqliteIndex.OpenAsync(DbPath, ct);
        Assert.True(_index.WasRebuilt);
        Assert.Empty(await _index.TimelineAsync(10, null, ct));
        await _index.DisposeAsync();

        await File.WriteAllBytesAsync(DbPath, [.. Enumerable.Repeat((byte)0x42, 8192)], ct);
        _index = await SqliteIndex.OpenAsync(DbPath, ct);
        Assert.True(_index.WasRebuilt);

        await Assert.ThrowsAsync<ArgumentException>(() => SqliteIndex.OpenAsync(Path.Combine(_directory, "friends.json"), ct));
    }

    [Fact]
    public async Task TheTimelineIsNewestFirstWithCountsAndPagesByUlid()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record p1 = Post(0, "first");
        Record p2 = Post(10, "second");
        Record comment = Comment(20, p1, "nice");
        Record like = Reaction(30, p1, "👍");
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, p1, p2, comment, like), ct);
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.Main, Read(RecordWriter.Post(Header(Bob, 5), "main", [], "bob's", _bob))), ct);

        IReadOnlyList<IndexedRecord> timeline = await _index.TimelineAsync(10, null, ct);
        Assert.Equal(["second", "bob's", "first"], timeline.Select(r => r.Body));
        IndexedRecord first = timeline[2];
        Assert.Equal((1, 1), (first.CommentCount, first.ReactionCount));
        Assert.Equal(["first"], (await _index.TimelineAsync(10, timeline[1].Key.Id, ct)).Select(r => r.Body));
        Assert.Equal(2, (await _index.TimelineAsync(2, null, ct)).Count);

        ReactionCount reactions = Assert.Single(await _index.ReactionsAsync(Key(p1), ct));
        Assert.Equal(("👍", 1), (reactions.Reaction, reactions.Count));
    }

    [Fact]
    public async Task ACommentInTwoFeedsIsOneCommentWithTheLatestEditAndAnyDeleteHidesIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record post = Post(0, "post");
        Record comment = Comment(10, post, "typo");
        Record edit = Read(RecordWriter.Edit(Header(Bob, 20), Key(comment), [], "fixed", _bob));

        // Alice copied the comment into main; Bob's outbox to Alice also has his later edit.
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, comment), ct);
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), comment, edit), ct);
        IndexedRecord shown = Assert.Single(await _index.CommentsAsync(Key(post), ct));
        Assert.Equal("fixed", shown.Body);
        Assert.True(shown.Edited);
        Assert.Equal(1, Assert.Single(await _index.TimelineAsync(10, null, ct)).CommentCount);

        // Bob deletes it in his outbox; Alice's copy hasn't caught up, but the author's delete wins everywhere.
        Record delete = Read(RecordWriter.Delete(Header(Bob, 30), Key(comment), _bob));
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), comment, edit, delete), ct);
        Assert.Empty(await _index.CommentsAsync(Key(post), ct));
        Assert.Equal(0, Assert.Single(await _index.TimelineAsync(10, null, ct)).CommentCount);
        Assert.Empty(await _index.SearchAsync("typo", 10, ct));
    }

    [Fact]
    public async Task ACommentRemovedFromThePostsFeedIsHiddenEvenWhereAnotherCopySits()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record post = Post(0, "opinions?");
        Record rude = Comment(10, post, "rude");
        Record kind = Comment(20, post, "kind");
        Record shrug = Reaction(30, post, "meh");

        // Bob's outbox still carries the rude comment and the reaction; Alice's feed removed both (her moderation).
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), rude, kind, shrug), ct);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, kind) with { Removed = [PathOf(rude), $"reactions/2026/09/{shrug.Id}.md"] }, ct);

        Assert.Equal(["kind"], (await _index.CommentsAsync(Key(post), ct)).Select(c => c.Body.TrimEnd('\n')));
        Assert.Empty(await _index.ReactionsAsync(Key(post), ct));
        IndexedRecord shown = Assert.Single(await _index.TimelineAsync(10, null, ct));
        Assert.Equal((1, 0), (shown.CommentCount, shown.ReactionCount));

        // The removal belongs to the post's feed: the same IDs removed from another feed hide nothing.
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, kind), ct);
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), rude, kind, shrug) with { Removed = [PathOf(rude)] }, ct);
        Assert.Equal(2, (await _index.CommentsAsync(Key(post), ct)).Count);
    }

    [Fact]
    public async Task APersonCountsOncePerReactionAndTheirOwnAreKnownPerPost()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record post = Post(0, "the lake");
        Record other = Post(1, "the hills");
        Record heart = Reaction(10, post, "❤");
        Record again = Reaction(20, post, "❤"); // Older builds wrote one with every tap after a restart.
        Record laugh = Reaction(30, post, "😂");
        Record elsewhere = Reaction(40, other, "👍");
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, other, heart, again), ct);
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), heart, again, laugh, elsewhere), ct);

        Assert.Equal([1, 2], (await _index.TimelineAsync(10, null, ct)).Select(p => p.ReactionCount));
        Assert.Equal([("❤", 1), ("😂", 1)], (await _index.ReactionsAsync(Key(post), ct)).Select(r => (r.Reaction, r.Count)).OrderBy(r => r.Reaction, StringComparer.Ordinal));

        IReadOnlyList<PersonReaction> own = await _index.ReactionsByAsync(Bob, [Key(post), Key(other)], ct);
        Assert.Equal([(post.Id, heart.Id, "❤"), (post.Id, again.Id, "❤"), (post.Id, laugh.Id, "😂"), (other.Id, elsewhere.Id, "👍")], own.Select(r => (r.Target.Id, r.Id, r.Reaction)));
        Assert.Equal([elsewhere.Id], (await _index.ReactionsByAsync(Bob, [Key(other)], ct)).Select(r => r.Id));
        Assert.Empty(await _index.ReactionsByAsync(Alice, [Key(post), Key(other)], ct));
        Assert.Empty(await _index.ReactionsByAsync(Bob, [], ct));

        // Taken back: his delete hides them here at once, whatever Alice's copy still carries.
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), laugh, elsewhere,
            Read(RecordWriter.Delete(Header(Bob, 50), Key(heart), _bob)), Read(RecordWriter.Delete(Header(Bob, 51), Key(again), _bob))), ct);
        Assert.Equal(["😂"], (await _index.ReactionsByAsync(Bob, [Key(post)], ct)).Select(r => r.Reaction));
    }

    [Fact]
    public async Task SearchIsPlainWordsOverPostsChatsAndComments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record post = Post(0, "Meet at the café tomorrow");
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, Comment(10, post, "see you at the cafe"), Reaction(20, post, "cafe")), ct);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.ChatTo(Bob), Read(RecordWriter.Chat(Header(Alice, 30), Bob, [], "bring the café map", _alice))), ct);

        Assert.Equal(3, (await _index.SearchAsync("CAFE", 10, ct)).Count); // diacritics and case folded; reactions aren't searched
        Assert.Equal(["Meet at the café tomorrow"], (await _index.SearchAsync("cafe tomorrow", 10, ct)).Select(r => r.Body));
        Assert.Empty(await _index.SearchAsync("   ", 10, ct));

        // Operators, quotes and column filters in user input are just words, never FTS syntax or errors.
        foreach (string hostile in new[] { "cafe OR tomorrow", "\"cafe", "body:cafe", "cafe*", "NEAR(cafe tomorrow)", "-cafe", "cafe AND", "(" })
        {
            await _index.SearchAsync(hostile, 10, ct);
        }

        Assert.Equal("\"a\"\"b\" \"OR\"", SqliteIndex.ToFtsQuery(" a\"b  OR "));
        await _index.RemoveFeedAsync(Alice, FeedName.Main, ct);
        Assert.Equal(["bring the café map"], (await _index.SearchAsync("cafe", 10, ct)).Select(r => r.Body));
    }

    [Fact]
    public async Task MediaStateFollowsTheFolderAndKeepsWhatTheFolderCantTell()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid id = Ulid.FromParts(Time.ToUnixTimeMilliseconds(), new byte[10]);
        Attachment photo = new($"media/2026/09/{id}/a.jpg", null, "image/jpeg", 3, Hashing.Blake3("jpg"u8), BlobKind.Raw, Hashing.Blake3("jpg"u8), null);
        Attachment video = new($"media/2026/09/{id}/b.mp4", null, "video/mp4", 5, Hashing.Blake3("mp4"u8), BlobKind.Raw, Hashing.Blake3("mp4"u8), null);
        Record post = Read(RecordWriter.Post(new RecordHeader(id, Alice, Time), "main", [photo, video], "trip", _alice));
        FeedFile photoFile = new(photo.Path, photo.FileHash, 3, Time);

        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, [photoFile], post), ct);
        Assert.Equal([MediaState.Present, MediaState.Missing], (await States()).ToArray());

        await _index.SetMediaStateAsync(Alice, FeedName.Main, video.Path, MediaState.Downloading, ct);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, [photoFile], post), ct);
        Assert.Equal([MediaState.Present, MediaState.Downloading], (await States()).ToArray());

        FeedFile wrongHash = new(video.Path, Hashing.Blake3("other"u8), 5, Time);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, [photoFile, wrongHash], post), ct);
        Assert.Equal(MediaState.Downloading, (await States())[1]); // a file with another hash isn't this attachment

        FeedFile videoFile = new(video.Path, video.FileHash, 5, Time);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, [photoFile, videoFile], post), ct);
        Assert.Equal([MediaState.Present, MediaState.Present], (await States()).ToArray());
        Assert.Equal(2, (await _index.FilesAsync(Alice, FeedName.Main, ct)).Count);

        async Task<List<MediaState>> States()
        {
            return [.. Assert.Single(await _index.TimelineAsync(10, null, ct)).Attachments.Select(a => a.State)];
        }
    }

    [Fact]
    public async Task UnreadCountsFollowTheReadMarkersAndFriendsRoundTrip()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record p1 = Post(0, "one");
        Record p2 = Post(10, "two");
        Record p3 = Post(20, "three");
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, p1, p2, p3), ct);
        string mainId = FeedName.Main.FeedId(Alice).ToHex();
        Assert.Equal(3, (await _index.UnreadAsync(ct))[mainId]);

        FriendView bob = new(Bob, FriendStatus.Accepted, "Bob", null, Time, ["main", "aud-close"]);
        SelfState state = new(
            new Dictionary<IdentityKey, FriendView> { [Bob] = bob }, new Dictionary<IdentityKey, SelfEvent>(), new Dictionary<IdentityKey, SelfEvent>(),
            new Dictionary<string, IReadOnlyList<IdentityKey>>(), new Dictionary<string, Ulid> { [mainId] = p2.Id }, new Dictionary<string, JsonValue>(), []);
        await _index.ReplaceSelfStateAsync(state, ct);
        Assert.Equal(1, (await _index.UnreadAsync(ct))[mainId]);

        FriendView read = Assert.Single(await _index.FriendsAsync(ct));
        Assert.Equal(bob.Identity, read.Identity);
        Assert.Equal(bob.Audiences, read.Audiences);
        Assert.Equal((bob.Status, bob.Name, bob.Since), (read.Status, read.Name, read.Since));
    }

    [Fact]
    public async Task ARecordIsFoundByItsKeyAProfileByItsOwnerAndSyncTimesPerOwner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record post = Post(0, "find me");
        Record comment = Comment(10, post, "and me");
        ProfileRecord profile = (ProfileRecord)Read(RecordWriter.Profile(Header(Alice, 20), 2, "Alice", null, "Hello, I'm Alice.", _alice));
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post, comment) with { Profile = profile }, ct);

        IndexedRecord? found = await _index.RecordAsync(Key(post), ct);
        Assert.Equal(("find me", RecordKind.Post, 1), (found?.Body, found?.Kind, found?.CommentCount));
        Assert.Equal(RecordKind.Comment, (await _index.RecordAsync(Key(comment), ct))?.Kind);
        Assert.Null(await _index.RecordAsync(new RecordTarget(Bob, post.Id), ct));

        IndexedProfile? alice = await _index.ProfileAsync(Alice, ct);
        Assert.Equal(("Alice", "Hello, I'm Alice."), (alice?.Name, alice?.Bio));
        Assert.Null(await _index.ProfileAsync(Bob, ct));

        // The latest sync of any chain of any of an owner's feeds.
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        await _index.SetChainAsync(Bob, FeedName.Main, new SigningKey(_bob.PublicKey), 3, null, Time, ct);
        await _index.SetChainAsync(Bob, FeedName.AudienceOf("close"), new SigningKey(other.PublicKey), 1, null, Time.AddMinutes(5), ct);
        await _index.SetChainAsync(Bob, FeedName.Main, new SigningKey(_bob.PublicKey), 4, null, Time.AddMinutes(1), ct);
        IReadOnlyDictionary<IdentityKey, DateTimeOffset> synced = await _index.LastSyncedAsync(ct);
        Assert.Equal(Time.AddMinutes(5), Assert.Single(synced).Value);
        Assert.Equal(Bob, synced.Keys.Single());
    }

    [Fact]
    public async Task ChatsShowBothOutboxesAndRemovingAFeedRemovesEverything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _index.SetChainAsync(Bob, FeedName.ChatTo(Alice), SigningKey.Parse(Users[1].GetProperty("devices")[0].GetProperty("signing").Str("bech32m")), 3, Hashing.Blake3("h"u8), Time, ct);
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.ChatTo(Bob), Read(RecordWriter.Chat(Header(Alice, 0), Bob, [], "hi Bob", _alice))), ct);
        await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.ChatTo(Alice), Read(RecordWriter.Chat(Header(Bob, 10), Alice, [], "hi Alice", _bob))), ct);
        Assert.Equal(["hi Alice", "hi Bob"], (await _index.ChatAsync(Alice, Bob, 10, null, ct)).Select(r => r.Body));
        Assert.Equal(2, (await _index.FeedsAsync(ct)).Count);

        await _index.RemoveFeedAsync(Bob, FeedName.ChatTo(Alice), ct);
        Assert.Equal(["hi Bob"], (await _index.ChatAsync(Alice, Bob, 10, null, ct)).Select(r => r.Body));
        Assert.Empty(await _index.SearchAsync("Alice", 10, ct));
        Assert.Single(await _index.FeedsAsync(ct));
    }

    [Fact]
    public async Task ReadsRunInParallelWithWrites()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Record[] posts = [.. Enumerable.Range(0, 50).Select(i => Post(i, $"post {i}"))];
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, posts), ct);

        Task writes = Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, posts), ct);
            }
        }, ct);
        IReadOnlyList<IndexedRecord>[] reads = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => _index.TimelineAsync(100, null, ct)));
        await writes;
        Assert.All(reads, r => Assert.Equal(50, r.Count)); // every read sees a whole feed, never half a replacement
    }

    /// <summary>
    /// A record and its attachments are one reading (TODO 5.28): a feed replaced in between must not show a post without its
    /// photo, not even for a moment, because an edit saved in that moment would drop the photo from the post.
    /// </summary>
    [Fact]
    public async Task APostIsNeverReadWithoutItsPhotoWhileItsFeedIsReplaced()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Ulid id = Ulid.FromParts(Time.ToUnixTimeMilliseconds(), new byte[10]);
        Attachment photo = new($"media/2026/09/{id}/a.jpg", null, "image/jpeg", 3, Hashing.Blake3("jpg"u8), BlobKind.Raw, Hashing.Blake3("jpg"u8), null);
        Record post = Read(RecordWriter.Post(new RecordHeader(id, Alice, Time), "main", [photo], "trip", _alice));
        await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post), ct);
        Record other = Read(RecordWriter.Post(Header(Bob, 5), "main", [], "bob's", _bob));

        using CancellationTokenSource enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task writes = Task.Run(async () =>
        {
            // Two feeds in turn: a single one gets the same row numbers back each time, which hides the gap between two readings.
            while (!enough.IsCancellationRequested)
            {
                await _index.ReplaceFeedAsync(Snapshot(Bob, FeedName.Main, other), ct);
                await _index.ReplaceFeedAsync(Snapshot(Alice, FeedName.Main, post), ct);
            }
        }, ct);
        int without = 0;
        await Parallel.ForAsync(0, 2000, ct, async (_, token) =>
        {
            IndexedRecord? read = await _index.RecordAsync(new RecordTarget(Alice, id), token);
            if (read?.Attachments.Count != 1)
            {
                Interlocked.Increment(ref without);
            }
        });
        await enough.CancelAsync();
        await writes;
        Assert.Equal(0, without);
    }

    [Fact]
    public void ReconciliationFindsAddedRemovedAndChangedFilesAndSkipsTheManifest()
    {
        string feed = Path.Combine(_directory, "feed");
        Directory.CreateDirectory(Path.Combine(feed, "posts", "2026", "09"));
        Directory.CreateDirectory(Path.Combine(feed, ".manifest", "bbs1x"));
        File.WriteAllText(Path.Combine(feed, "profile.md"), "p");
        File.WriteAllText(Path.Combine(feed, "posts", "2026", "09", "a.md"), "aaaa");
        File.WriteAllText(Path.Combine(feed, ".manifest", "bbs1x", "head.json"), "{}");
        File.CreateSymbolicLink(Path.Combine(feed, "escape.md"), "/etc/hostname");

        IReadOnlyList<FolderFile> disk = FolderReconciler.Scan(feed);
        Assert.Equal(["posts/2026/09/a.md", "profile.md"], disk.Select(f => f.Path));
        Assert.Empty(FolderReconciler.Scan(Path.Combine(_directory, "missing")));

        FolderFile post = disk[0];
        List<FeedFile> indexed =
        [
            new(post.Path, Hashing.Blake3("aaaa"u8), post.Size, post.Modified),
            new("posts/2026/09/gone.md", Hashing.Blake3("g"u8), 1, Time),
        ];
        Assert.False(FolderReconciler.Compare([new(post.Path, Hashing.Blake3("aaaa"u8), post.Size, post.Modified), new("profile.md", Hashing.Blake3("p"u8), 1, disk[1].Modified)], disk).IsDirty);

        FeedDrift drift = FolderReconciler.Compare(indexed, [.. disk.Select(f => f.Path == post.Path ? f with { Size = 5 } : f)]);
        Assert.Equal(["profile.md"], drift.Added.Select(f => f.Path));
        Assert.Equal(["posts/2026/09/gone.md"], drift.Removed.Select(f => f.Path));
        Assert.Equal([post.Path], drift.Changed.Select(f => f.Path));
        Assert.True(drift.IsDirty);
    }

    private static FeedSnapshot Snapshot(IdentityKey owner, FeedName feed, params Record[] records)
    {
        return Snapshot(owner, feed, [], records);
    }

    private static FeedSnapshot Snapshot(IdentityKey owner, FeedName feed, IReadOnlyList<FeedFile> files, params Record[] records)
    {
        return new FeedSnapshot(owner, feed, FeedRecords.Build(records), files);
    }

    private Record Post(int offsetMs, string body)
    {
        return Read(RecordWriter.Post(Header(Alice, offsetMs), "main", [], body, _alice));
    }

    private Record Comment(int offsetMs, Record target, string body)
    {
        return Read(RecordWriter.Comment(Header(Bob, offsetMs), Key(target), body, _bob));
    }

    private Record Reaction(int offsetMs, Record target, string reaction)
    {
        return Read(RecordWriter.Reaction(Header(Bob, offsetMs), Key(target), reaction, _bob));
    }

    private static string PathOf(Record comment)
    {
        return RecordValidator.ExpectedPath(comment.Kind, comment.Id)!;
    }

    private static RecordTarget Key(Record record)
    {
        return new RecordTarget(record.Author, record.Id);
    }

    private static RecordHeader Header(IdentityKey author, int offsetMs)
    {
        return new RecordHeader(Ulid.FromParts(Time.ToUnixTimeMilliseconds() + offsetMs, new byte[10]), author, Time);
    }

    private static Record Read(byte[] file)
    {
        Assert.True(RecordReader.TryRead(file, out Record? record, out string? error), error);
        return record;
    }
}
