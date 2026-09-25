// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.Tests;

namespace BitBook.Index.Tests;

/// <summary>The Stage 1 exit criterion: the index rebuilds from a folder (analysis §7.11, invariant 3).</summary>
public sealed class RebuildFromFolderTests : IDisposable
{
    private readonly VectorFolder _folder = new();

    public void Dispose()
    {
        _folder.Dispose();
    }

    [Fact]
    public async Task ADeletedIndexIsRebuiltFromTheFolderToTheSameContent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string db = _folder.Layout.IndexFile; // .local/ doesn't exist yet: opening creates it

        string before;
        await using (SqliteIndex index = await SqliteIndex.OpenAsync(db, ct))
        {
            await IndexFolderAsync(index, ct);
            before = await DescribeAsync(index, ct);
        }

        // The cache is lost: nothing but the folder is left.
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(db)!, "index.db*"))
        {
            File.Delete(file);
        }

        await using (SqliteIndex rebuilt = await SqliteIndex.OpenAsync(db, ct))
        {
            Assert.True(rebuilt.WasRebuilt);
            Assert.Empty(await rebuilt.FeedsAsync(ct));
            await IndexFolderAsync(rebuilt, ct);
            Assert.Equal(before, await DescribeAsync(rebuilt, ct));
        }

        Assert.Contains("chat 01M3C0ZA50V63QC2FH9BBJK9EA", before, StringComparison.Ordinal);
        Assert.Contains("comment 01M3C0P560RDW49FSJTWHC2GS0", before, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconciliationFindsTheStraysAndIsCleanOnceTheyreQuarantined()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using SqliteIndex index = await SqliteIndex.OpenAsync(Path.Combine(_folder.Root, ".local", "index.db"), ct);
        LoadedFeed main = (await IndexFolderAsync(index, ct))[0];
        string directory = _folder.Layout.FeedDirectory(_folder.Owner, FeedName.Main);

        FeedDrift drift = FolderReconciler.Compare(await index.FilesAsync(_folder.Owner, FeedName.Main, ct), FolderReconciler.Scan(directory));
        Assert.Equal(main.Problems.Select(p => p.Path), drift.Added.Select(f => f.Path));
        Assert.Empty(drift.Removed);
        Assert.Empty(drift.Changed);

        foreach (LoadProblem stray in main.Problems)
        {
            File.Delete(_folder.PathOf(FeedName.Main, stray.Path)); // what quarantining does to the feed directory
        }

        Assert.False(FolderReconciler.Compare(await index.FilesAsync(_folder.Owner, FeedName.Main, ct), FolderReconciler.Scan(directory)).IsDirty);

        // A hand edit shows up as a change, and the feed must be loaded again.
        string comment = _folder.PathOf(FeedName.Main, "comments/2026/09/01M3C0P560RDW49FSJTWHC2GS0.md");
        await File.AppendAllTextAsync(comment, "edited by hand", ct);
        Assert.Equal(["comments/2026/09/01M3C0P560RDW49FSJTWHC2GS0.md"], FolderReconciler.Compare(await index.FilesAsync(_folder.Owner, FeedName.Main, ct), FolderReconciler.Scan(directory)).Changed.Select(f => f.Path));
    }

    /// <summary>What the daemon does after a rebuild: load every feed from the folder, verified, and index it.</summary>
    private async Task<List<LoadedFeed>> IndexFolderAsync(SqliteIndex index, CancellationToken ct)
    {
        Assert.True(FeedLoader.TryLoadDevices(_folder.Layout, _folder.Owner, out DeviceList? devices, out string? error), error);
        LoadedFeed main = await FeedLoader.LoadAsync(_folder.Layout, _folder.Owner, FeedName.Main, devices, null, ct);
        List<LoadedFeed> loaded = [main];
        foreach (FeedName feed in new[] { FeedName.ChatTo(_folder.Bob), FeedName.Self })
        {
            loaded.Add(await FeedLoader.LoadAsync(_folder.Layout, _folder.Owner, feed, devices, main.AuthorDevices, ct));
        }

        foreach (LoadedFeed feed in loaded)
        {
            await index.ReplaceFeedAsync(FeedSnapshot.From(feed), ct);
        }

        return loaded;
    }

    private async Task<string> DescribeAsync(SqliteIndex index, CancellationToken ct)
    {
        List<string> lines = [];
        foreach ((IdentityKey owner, FeedName feed) in await index.FeedsAsync(ct))
        {
            lines.AddRange((await index.FilesAsync(owner, feed, ct)).Select(f => $"{feed} file {f.Path} {f.Hash} {f.Size}"));
        }

        lines.AddRange((await index.TimelineAsync(100, null, ct)).Select(r => $"post {r.Key.Id} {r.Body}"));
        lines.AddRange((await index.ChatAsync(_folder.Owner, _folder.Bob, 100, null, ct)).Select(r => $"chat {r.Key.Id} {r.Body}"));
        lines.AddRange((await index.CommentsAsync(new RecordTarget(_folder.Owner, Ulid.Parse("01M3C0D070GDC03V0XYDPW9HEA")), ct)).Select(r => $"comment {r.Key.Id} {r.Body}"));
        lines.AddRange((await index.UnreadAsync(ct)).OrderBy(u => u.Key, StringComparer.Ordinal).Select(u => $"unread {u.Key} {u.Value}"));
        return string.Join('\n', lines);
    }
}
