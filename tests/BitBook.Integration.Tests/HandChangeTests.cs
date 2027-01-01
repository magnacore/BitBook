// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Hand changes in the folder (SPEC §4.2, TODO 2.8): what a person does to the files with an editor or a file manager
/// becomes properly signed edits and deletes in their own feeds, local purges in friends' feeds, and everything else is
/// put back. After each change the folder must verify again with no problems.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HandChangeTests : IAsyncLifetime
{
    private readonly World _world = new();

    public ValueTask InitializeAsync()
    {
        return _world.InitializeAsync();
    }

    public ValueTask DisposeAsync()
    {
        return _world.DisposeAsync();
    }

    [Fact]
    public async Task EditingAPostByHandPublishesAnEditAndPutsTheOriginalBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = alice.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        Assert.True(await events.ResponseStream.MoveNext(ct)); // the current status: from here on, nothing is missed
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Hello\n" }, cancellationToken: ct);
        string file = PathOf(alice, status, post.Path);
        byte[] original = await File.ReadAllBytesAsync(file, ct);

        // An editor saving the usual way: a new file renamed over the old one.
        string text = Encoding.UTF8.GetString(original).Replace("Hello\n", "Hello again\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(file + ".swp", text, ct);
        PatientFile.Move(file + ".swp", file, overwrite: true);

        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Records.Posts.SingleOrDefault()?.Body == "Hello again\n", ct);
        LoadedFeed main = await LoadAsync(alice, status, ct);
        Assert.Empty(main.Problems);
        Assert.NotNull(main.Records.Posts.Single().LatestEdit);
        Assert.Equal(original, await File.ReadAllBytesAsync(file, ct)); // the signed original is back
        Assert.Equal(HandChangeKind.Edited, (await NextHandChangeAsync(events, watching.Token)).Kind);
        await watching.CancelAsync();

        // Editing the edit file edits the post again; an unreadable edit is set aside, never lost.
        string editFile = PathOf(alice, status, main.Merge.Files.Keys.Single(p => p.StartsWith("edits/", StringComparison.Ordinal)));
        await SaveAsync(editFile, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(editFile, ct)).Replace("Hello again", "Third time", StringComparison.Ordinal), ct);
        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Records.Posts.Single().Body == "Third time\n", ct);
        await SaveAsync(file, "---\nkind: post\nThis front matter never ends", ct);
        await EventuallyAsync(async () => File.ReadAllBytes(file).SequenceEqual(original) && (await LoadAsync(alice, status, ct)).Problems.Count == 0, ct);
        Assert.Contains(Directory.GetFiles(Quarantine(alice), "*.md", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("never ends", StringComparison.Ordinal));
        Assert.Equal("Third time\n", (await LoadAsync(alice, status, ct)).Records.Posts.Single().Body);
    }

    [Fact]
    public async Task DeletingAPostPublishesADeleteAndMovesItsMediaToTrash()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Gone soon", AttachmentFiles = { await PhotoAsync("photo.jpg", 1, ct) } }, cancellationToken: ct);
        string media = (await LoadAsync(alice, status, ct)).Records.Posts.Single().Attachments.Single().Path;

        PatientFile.Delete(PathOf(alice, status, post.Path));
        await EventuallyAsync(async () => await LoadAsync(alice, status, ct) is { Problems.Count: 0 } settled && settled.Records.Deleted.Any(d => d.Id.ToString() == post.Id), ct);
        LoadedFeed main = await LoadAsync(alice, status, ct);
        Assert.Empty(main.Problems);
        Assert.Empty(main.Missing);
        Assert.Empty(main.Records.Posts);
        Assert.Contains(post.Path, main.Merge.Tombstones);
        Assert.False(File.Exists(PathOf(alice, status, media)));
        Assert.Single(Directory.GetFiles(Path.Combine(alice.Options.Folder, ".local", "trash"), "photo.jpg", SearchOption.AllDirectories)); // removed, not lost
    }

    [Fact]
    public async Task RemovingOrChangingAnAttachmentEditsItsPost()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Two photos", AttachmentFiles = { await PhotoAsync("one.jpg", 1, ct), await PhotoAsync("two.jpg", 2, ct) } }, cancellationToken: ct);
        IReadOnlyList<Attachment> before = (await LoadAsync(alice, status, ct)).Records.Posts.Single().Attachments;

        PatientFile.Delete(PathOf(alice, status, before[0].Path));
        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Records.Posts.Single().Attachments.Count == 1, ct);

        // A photo cropped in place: the post now carries the cropped file, under a new name.
        byte[] cropped = [.. Enumerable.Range(0, 5_000).Select(i => (byte)(i % 7))];
        await SaveAsync(PathOf(alice, status, before[1].Path), cropped, ct);
        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Records.Posts.Single().Attachments.Single().Path.EndsWith("edited-two.jpg", StringComparison.Ordinal), ct);
        LoadedFeed main = await LoadAsync(alice, status, ct);
        Assert.Empty(main.Problems);
        Attachment now = main.Records.Posts.Single().Attachments.Single();
        Assert.Equal((5_000L, "Two photos"), (now.Size, main.Records.Posts.Single().Body));
        Assert.Equal(cropped, await File.ReadAllBytesAsync(PathOf(alice, status, now.Path), ct));
        Assert.False(File.Exists(PathOf(alice, status, before[1].Path)));
    }

    [Fact]
    public async Task EditingTheProfileByHandPublishesTheNextVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        string file = PathOf(alice, status, "profile.md");
        string text = (await File.ReadAllTextAsync(file, ct)).Replace("name: Alice", "name: Alicia", StringComparison.Ordinal) + "I like boats.\n";
        await SaveAsync(file, text, ct);

        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Profile?.Name == "Alicia", ct);
        LoadedFeed main = await LoadAsync(alice, status, ct);
        Assert.Empty(main.Problems);
        Assert.Equal((2L, "I like boats.\n"), (main.Profile!.Seq, main.Profile.Common.Body));
    }

    /// <summary>
    /// Programs save by emptying a file and then writing it. On a busy computer the two can lie apart, and what's between
    /// them isn't what the person meant.
    /// </summary>
    [Theory]
    [InlineData("profile.md")]
    [InlineData("posts")]
    public async Task AFileThatWasEmptiedToBeSavedIsWaitedFor(string which)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "The first text\n" }, cancellationToken: ct);
        string file = which == "posts"
            ? Directory.EnumerateFiles(PathOf(alice, status, "posts"), $"{post.Id}.md", SearchOption.AllDirectories).Single()
            : PathOf(alice, status, which);
        byte[] text = Encoding.UTF8.GetBytes(await File.ReadAllTextAsync(file, ct) + "Written slowly.\n");
        await using (FileStream saving = new(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            // Five times as long as a file must be quiet before it's looked at.
            await Task.Delay(World.Fast.WatchQuiet * 5, ct);
            await saving.WriteAsync(text, ct);
        }

        await EventuallyAsync(
            async () =>
            {
                LoadedFeed main = await LoadAsync(alice, status, ct);
                return main.Problems.Count == 0
                    && (which == "posts" ? main.Records.Posts.Single(p => p.Record.Id.ToString() == post.Id).Body : main.Profile?.Common.Body)?.EndsWith("Written slowly.\n", StringComparison.Ordinal) == true;
            },
            ct);
    }

    [Fact]
    public async Task AFileLeftEmptyIsAnEditInTheEnd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Not any more\n" }, cancellationToken: ct);
        string file = Directory.EnumerateFiles(PathOf(alice, status, "posts"), $"{post.Id}.md", SearchOption.AllDirectories).Single();
        await SaveAsync(file, string.Empty, ct);

        await EventuallyAsync(
            async () =>
            {
                LoadedFeed main = await LoadAsync(alice, status, ct);
                return main.Problems.Count == 0 && main.Records.Posts.Single(p => p.Record.Id.ToString() == post.Id).Body.Length == 0;
            },
            ct);
    }

    [Fact]
    public async Task StateFilesArePutBackAndTheChangedCopySetAside()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        string audience = PathOf(alice, status, "audience.json");
        string devices = PathOf(alice, status, "devices.json");
        byte[] audienceBytes = await File.ReadAllBytesAsync(audience, ct);
        byte[] devicesBytes = await File.ReadAllBytesAsync(devices, ct);

        // Saved the way editors do (a new file moved over the old), so the watcher never sees it half-written.
        string edited = Path.Combine(_world.Root, "audience.edited");
        await File.WriteAllTextAsync(edited, "{\"members\":[\"everyone\"]}", ct);
        PatientFile.Move(edited, audience, overwrite: true);
        PatientFile.Delete(devices);
        await EventuallyAsync(() => Task.FromResult(File.Exists(devices) && File.ReadAllBytes(audience).SequenceEqual(audienceBytes)), ct);
        Assert.Equal(devicesBytes, await File.ReadAllBytesAsync(devices, ct));
        Assert.Empty((await LoadAsync(alice, status, ct)).Problems);
        Assert.Contains(Directory.GetFiles(Quarantine(alice), "audience.json", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("everyone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangesMadeWhileLockedAreHandledAtUnlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        CreatePostResponse kept = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Keep me\n" }, cancellationToken: ct);
        CreatePostResponse dropped = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Drop me" }, cancellationToken: ct);
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);

        string file = PathOf(alice, status, kept.Path);
        await SaveAsync(file, (await File.ReadAllTextAsync(file, ct)).Replace("Keep me", "Kept, and changed", StringComparison.Ordinal), ct);
        PatientFile.Delete(PathOf(alice, status, dropped.Path));
        await alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct);

        await EventuallyAsync(async () => await LoadAsync(alice, status, ct) is { Problems.Count: 0, Missing.Count: 0 } main
            && main.Records.Posts.SingleOrDefault()?.Body == "Kept, and changed\n", ct);
    }

    /// <summary>
    /// A program is saving a file while the daemon unlocks (TODO 5.29): the half that's there isn't what the person meant,
    /// and replacing the file under the save would lose the rest of it.
    /// </summary>
    [Fact]
    public async Task AFileBeingSavedDuringTheUnlockIsWaitedFor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status status) = await _world.PersonAsync("alice", "Alice");
        await alice.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        string file = PathOf(alice, status, "profile.md");
        string bio = string.Concat(Enumerable.Repeat("I like boats. ", 30)) + "\n";
        byte[] text = Encoding.UTF8.GetBytes((await File.ReadAllTextAsync(file, ct)).Replace("name: Alice", "name: Alicia", StringComparison.Ordinal) + bio);

        await using (FileStream save = new(file, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
        {
            Task unlock = alice.Client.UnlockAsync(new UnlockRequest { Passphrase = World.Passphrase }, cancellationToken: ct).ResponseAsync;
            int half = text.Length / 2;
            for (int written = 0; !unlock.IsCompleted || !alice.Core.Watcher.InitialCheck.IsCompleted; written++)
            {
                if (written < half)
                {
                    await save.WriteAsync(text.AsMemory(written, 1), ct);
                }
                else
                {
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                }

                await Task.Delay(10, ct);
            }

            await unlock;
            await save.WriteAsync(text.AsMemory((int)save.Position), ct);
        }

        await EventuallyAsync(async () => (await LoadAsync(alice, status, ct)).Profile?.Name == "Alicia", ct);
        LoadedFeed main = await LoadAsync(alice, status, ct);
        Assert.Empty(main.Problems);
        Assert.Equal((2L, bio), (main.Profile!.Seq, main.Profile.Common.Body));
    }

    [Fact]
    public async Task FilesRemovedFromAFriendsFeedArePurgedLocallyAndNeverFetchedAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        CreatePostResponse one = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "One" }, cancellationToken: ct);
        CreatePostResponse two = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Two" }, cancellationToken: ct);

        // Bob's device receives Alice's posts (TODO 2.9) and indexes them.
        await EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Count(p => p.FeedOwner == aliceStatus.Identity) == 2, ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        FolderLayout bobLayout = new(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity));
        long bobBatches = Directory.GetFiles(Path.Combine(bob.Options.Folder, "feeds", "main", ".manifest"), "*.json", SearchOption.AllDirectories).Length;

        PatientFile.Delete(bobLayout.FileInFeed(aliceId, FeedName.Main, one.Path));
        await SaveAsync(bobLayout.FileInFeed(aliceId, FeedName.Main, two.Path), "my own notes", ct);
        await EventuallyAsync(() => Task.FromResult(
            bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, one.Path) && bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, two.Path)), ct);
        Assert.Contains(Directory.GetFiles(Quarantine(bob), "*.md", SearchOption.AllDirectories), f => File.ReadAllText(f) == "my own notes");
        Assert.True(File.Exists(Path.Combine(bob.Options.Folder, ".local", "purged.json")));

        // Local only: Bob published nothing, and syncing again never brings the purged posts back.
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await EventuallyAsync(async () => !(await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.FeedOwner == aliceStatus.Identity), ct);
        Assert.False(File.Exists(bobLayout.FileInFeed(aliceId, FeedName.Main, one.Path)));
        Assert.False(File.Exists(bobLayout.FileInFeed(aliceId, FeedName.Main, two.Path)));
        Assert.Equal(bobBatches, Directory.GetFiles(Path.Combine(bob.Options.Folder, "feeds", "main", ".manifest"), "*.json", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AFriendsFileRemovedByHandIsPurgedEvenIfTheIndexIsRebuiltFirst()
    {
        // The index may be rebuilt from the folder before the watcher looks (a sync, unlock); it must still remember the
        // removed file, or the watcher wouldn't count it as removed and the next sync would fetch it back (a race found
        // under load, TODO 2.16a). Bob's watcher waits 10 s here, so the rebuild comes first on a busy
        // machine too (a full check starts that wait again, so it comes less often than the wait is long).
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await _world.PersonAsync("bob", "Bob", timings: World.Fast with { WatchQuiet = TimeSpan.FromSeconds(10), FullCheck = TimeSpan.FromSeconds(30) });
        await World.MakeFriendsAsync(alice, bob, bobStatus, ct);
        CreatePostResponse post = await alice.Client.CreatePostAsync(new CreatePostRequest { Body = "Mine to forget" }, cancellationToken: ct);
        await EventuallyAsync(async () => (await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);

        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        string file = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, FeedName.Main, post.Path);
        PatientFile.Delete(file);
        bob.Core.Indexer.Queue(aliceId, FeedName.Main);
        await EventuallyAsync(async () => !(await bob.Client.TimelineAsync(new TimelineRequest(), cancellationToken: ct)).Posts.Any(p => p.Id == post.Id), ct);
        Assert.False(bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, post.Path)); // the watcher hasn't looked yet

        await EventuallyAsync(() => Task.FromResult(bob.Core.Watcher.Purged.IsPurged(aliceId, FeedName.Main, post.Path)), ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task AttachmentsOverTheConfiguredLimitAreRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, _) = await _world.PersonAsync("alice", "Alice");
        string settings = Path.Combine(alice.Options.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("max_attachment_mb = 2048", "max_attachment_mb = 1", StringComparison.Ordinal), ct);
        alice = await _world.RestartAsync(alice, "alice");

        string big = Path.Combine(_world.Root, "big.bin");
        await using (FileStream file = new(big, FileMode.CreateNew))
        {
            file.SetLength((1024 * 1024) + 1);
        }

        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.CreatePostAsync(new CreatePostRequest { AttachmentFiles = { big } }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("1 MiB", refused.Status.Detail, StringComparison.Ordinal);
    }

    private async Task<string> PhotoAsync(string name, int seed, CancellationToken ct)
    {
        string directory = Path.Combine(_world.Root, "photos", seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(path, [.. Enumerable.Range(0, 20_000).Select(i => (byte)((i * seed) % 251))], ct);
        return path;
    }

    /// <summary>
    /// Waits as <see cref="World.EventuallyAsync"/> does, longer: when many daemons run at once the user's inotify instances
    /// run out (128), and hand changes are then found only by the periodic full check, which load slows down.
    /// </summary>
    private static Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        return World.EventuallyAsync(condition, ct, TimeSpan.FromSeconds(60));
    }

    private static string PathOf(RunningDaemon daemon, Status status, string feedPath)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        return new FolderLayout(daemon.Options.Folder, identity).FileInFeed(identity, FeedName.Main, feedPath);
    }

    private static string Quarantine(RunningDaemon daemon)
    {
        return Path.Combine(daemon.Options.Folder, ".local", "quarantine");
    }

    private static async Task<LoadedFeed> LoadAsync(RunningDaemon daemon, Status status, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        return FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error)
            ? await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct)
            : throw new InvalidOperationException(error);
    }

    /// <summary>Saves a file the way a person does who's told it's in use (Windows, while BitBook reads it): once more.</summary>
    private static async Task SaveAsync(string path, byte[] bytes, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await File.WriteAllBytesAsync(path, bytes, ct);
                return;
            }
            catch (IOException) when (OperatingSystem.IsWindows() && attempt < 50)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    private static Task SaveAsync(string path, string text, CancellationToken ct) => SaveAsync(path, Encoding.UTF8.GetBytes(text), ct);

    private static async Task<HandChange> NextHandChangeAsync(AsyncServerStreamingCall<DaemonEvent> events, CancellationToken ct)
    {
        await foreach (DaemonEvent item in events.ResponseStream.ReadAllAsync(ct))
        {
            if (item.HandChange is not null)
            {
                return item.HandChange;
            }
        }

        throw new InvalidOperationException("The event stream ended.");
    }
}
