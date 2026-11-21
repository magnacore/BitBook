// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Records;
using BitBook.Core.SelfFeed;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Tests;
using Microsoft.Data.Sqlite;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The scale test (TODO 5.4): one account with many friends and six months of their posts, made by the daemon's own
/// code (each friend's identity and device list from <see cref="Genesis"/>, each post a signed record in its own batch
/// through <see cref="FeedWriter"/>, at the time it was "written") and placed where sync would have stored it. Measures
/// how long the daemon takes to index it all, the timeline's latency, the index's size, memory, and starting again with
/// the index kept and with it lost. Runs only with <c>BITBOOK_SCALE_FRIENDS</c> set (<c>./build.sh scale</c>);
/// <c>BITBOOK_SCALE_REPORT</c> names a file for the report.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ScaleTests : IAsyncLifetime
{
    /// <summary>Six months.</summary>
    private const int Days = 182;

    private static readonly KdfSettings FastKdf = new(2, 65536);
    private readonly World _world = new();

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task ManyFriendsAndSixMonthsOfPostsStayFast()
    {
        int friends = 0;
        Assert.SkipUnless(
            int.TryParse(Environment.GetEnvironmentVariable("BITBOOK_SCALE_FRIENDS"), NumberStyles.None, CultureInfo.InvariantCulture, out friends) && friends >= 1,
            "The scale test runs with BITBOOK_SCALE_FRIENDS set (./build.sh scale).");
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> report = [$"Scale test (TODO 5.4): {friends} friends, {Days} days, {DateTimeOffset.UtcNow:yyyy-MM-dd}, {Environment.ProcessorCount} cores"];

        // Me: an ordinary account, made through the API; then the friends' feeds and my decisions go into its folder.
        (RunningDaemon me, Status meStatus) = await _world.PersonAsync("me", "Me");
        IdentityKey self = IdentityKey.Parse(meStatus.Identity);
        string folder = me.Options.Folder;
        await _world.StopAsync(me);

        DateTimeOffset end = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);
        DateTimeOffset start = end - TimeSpan.FromDays(Days);
        Stopwatch made = Stopwatch.StartNew();
        ConcurrentBag<Friend> all = [];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, friends),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (i, token) => all.Add(await MakeFriendAsync(i, Path.Combine(_world.Root, "scale", i.ToString(CultureInfo.InvariantCulture)), self, folder, start, token)));
        await AcceptAsync(folder, self, all, ct);
        int posts = all.Sum(f => f.Posts);
        report.Add($"Made {posts} posts ({posts / (double)friends:F0} per friend, {posts / (double)friends / Days:F1} a day) in {made.Elapsed.TotalSeconds:F0} s; folder {Megabytes(Bytes(Path.Combine(folder, "feeds"))):F0} MB");

        // First start: everything is new to the index.
        long heapBefore = Heap();
        long workingBefore = WorkingSet();
        Stopwatch first = Stopwatch.StartNew();
        me = await _world.StartAgainAsync("me");
        double running = first.Elapsed.TotalSeconds;
        await IndexedAsync(folder, posts, ct);
        report.Add($"First start (index everything): running after {running:F1} s, all posts indexed after {first.Elapsed.TotalSeconds:F1} s");

        // The timeline: the newest page, many times, then paging back.
        string newest = (await me.Client.TimelineAsync(new TimelineRequest { Limit = 50 }, cancellationToken: ct)).Posts[0].Id;
        List<double> page = [];
        for (int n = 0; n < 50; n++)
        {
            Stopwatch one = Stopwatch.StartNew();
            TimelineResponse response = await me.Client.TimelineAsync(new TimelineRequest { Limit = 50 }, cancellationToken: ct);
            page.Add(one.Elapsed.TotalMilliseconds);
            Assert.Equal(50, response.Posts.Count);
        }

        List<double> back = [];
        string before = string.Empty;
        for (int n = 0; n < 40; n++)
        {
            Stopwatch one = Stopwatch.StartNew();
            TimelineResponse response = await me.Client.TimelineAsync(new TimelineRequest { Limit = 50, Before = before }, cancellationToken: ct);
            back.Add(one.Elapsed.TotalMilliseconds);
            if (response.Posts.Count < 50)
            {
                break; // the oldest post: a small run has fewer than 40 pages
            }

            before = response.Posts[^1].Id;
        }

        report.Add($"Timeline, newest 50: p50 {Percentile(page, 50):F1} ms, p95 {Percentile(page, 95):F1} ms, max {page.Max():F1} ms");
        report.Add($"Timeline, paging back {back.Count} pages of 50: p50 {Percentile(back, 50):F1} ms, p95 {Percentile(back, 95):F1} ms, max {back.Max():F1} ms");
        report.Add($"Index: {Megabytes(IndexBytes(folder)):F1} MB (index.db with its WAL)");
        report.Add($"Memory (the test process, daemon running, after a full GC): managed heap +{Megabytes(Heap() - heapBefore):F0} MB, working set +{Megabytes(WorkingSet() - workingBefore):F0} MB, peak working set {Megabytes(Process.GetCurrentProcess().PeakWorkingSet64):F0} MB");

        // Starting again with the index kept: the newest post shows at once.
        await _world.StopAsync(me);
        Stopwatch warm = Stopwatch.StartNew();
        me = await _world.StartAgainAsync("me");
        double warmRunning = warm.Elapsed.TotalSeconds;
        await World.EventuallyAsync(async () => (await me.Client.TimelineAsync(new TimelineRequest { Limit = 1 }, cancellationToken: ct)).Posts is [{ } top] && top.Id == newest, ct, TimeSpan.FromMinutes(5));
        report.Add($"Start again (index kept): running after {warmRunning:F1} s, newest post shown after {warm.Elapsed.TotalSeconds:F1} s");

        // Starting with the index lost (invariant 3: it's a cache, rebuilt from the folder).
        await _world.StopAsync(me);
        foreach (string file in Directory.GetFiles(Path.Combine(folder, ".local"), "index.db*"))
        {
            File.Delete(file);
        }

        Stopwatch cold = Stopwatch.StartNew();
        me = await _world.StartAgainAsync("me");
        double coldRunning = cold.Elapsed.TotalSeconds;
        await IndexedAsync(folder, posts, ct);
        report.Add($"Start with the index deleted: running after {coldRunning:F1} s, all posts indexed after {cold.Elapsed.TotalSeconds:F1} s");
        Assert.Equal(newest, (await me.Client.TimelineAsync(new TimelineRequest { Limit = 1 }, cancellationToken: ct)).Posts[0].Id);

        string text = string.Join('\n', report);
        TestContext.Current.SendDiagnosticMessage(text);
        if (Environment.GetEnvironmentVariable("BITBOOK_SCALE_REPORT") is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path, text + "\n", ct);
        }
    }

    private sealed record Friend(IdentityKey Identity, string Name, int Posts);

    /// <summary>
    /// One friend: an identity and a device list from <see cref="Genesis"/> in a folder of their own, <c>main</c>'s
    /// audience listing me, and six months of posts, each in its own batch at its own time; then their <c>main</c> is
    /// copied into my folder (<c>feeds/peers/&lt;friend&gt;/main</c>), as sync stores it.
    /// </summary>
    private static async Task<Friend> MakeFriendAsync(int i, string folder, IdentityKey me, string myFolder, DateTimeOffset start, CancellationToken ct)
    {
        ManualClock clock = new(start);
        KeyStore keys = new(new DaemonOptions(folder, folder, string.Empty, Path.Combine(folder, "installation.id"), FastKdf));
        using PendingIdentity pending = keys.Prepare(World.Passphrase, identityOffline: false);
        IdentityKey identity = pending.Identity;
        string name = $"Friend {i.ToString(CultureInfo.InvariantCulture)}";
        using FeedWriter writer = new(folder, clock);
        await Genesis.PublishAsync(writer, pending, "Phone", name, start, ct);
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(pending.Device.SigningSeed);

        FolderLayout layout = new(folder, identity);
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Main, "audience.json"), ct), out AudienceDocument? audience, out string? error), error);
        AudienceDocument withMe = AudienceDocument.Create("main", identity, audience.State.Seq + 1, start, [me], mesh: true, audience.Epoch, audience.TopicKey, signer);
        await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("audience.json", "state", withMe.State.StoredBytes)], ct);

        int posts = 0;
        for (int day = 0; day < Days; day++)
        {
            for (int n = 0; n < PostsOn(i, day); n++)
            {
                DateTimeOffset at = start + TimeSpan.FromDays(day) + TimeSpan.FromMinutes(420 + (97 * n) + (7 * (i % 60)));
                clock.Now = at;
                Ulid id = Ulid.New(at);
                byte[] record = RecordWriter.Post(new RecordHeader(id, identity, at, null), "main", [], Body(i, day, n), signer);
                await writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite(RecordValidator.ExpectedPath(RecordKind.Post, id)!, "post", record)], ct);
                posts++;
            }
        }

        Copy(layout.FeedDirectory(identity, FeedName.Main), new FolderLayout(myFolder, me).FeedDirectory(identity, FeedName.Main));
        return new Friend(identity, name, posts);
    }

    /// <summary>My decisions, as the friend flow writes them: each friend accepted, in my self feed.</summary>
    private async Task AcceptAsync(string folder, IdentityKey self, IEnumerable<Friend> friends, CancellationToken ct)
    {
        KeyStore keys = new(new DaemonOptions(folder, Path.Combine(_world.Root, "r"), string.Empty, Path.Combine(_world.Root, "me.id"), FastKdf));
        Assert.True(keys.TryUnlock(World.Passphrase, out DeviceSecrets? secrets, out UnlockFailure failure), failure.ToString());
        using (secrets)
        {
            using FeedWriter writer = new(folder, TimeProvider.System);
            SelfFeedLog log = new(folder, self, writer, TimeProvider.System);
            Assert.True(FeedLoader.TryLoadDevices(new FolderLayout(folder, self), self, out DeviceList? own, out string? error), error);
            await log.LoadAsync(own, ct);
            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets!.SigningSeed);
            foreach (Friend friend in friends)
            {
                await log.AppendAsync(
                    SelfEventNames.Accepted,
                    new JsonObject([new("identity", new JsonString(friend.Identity.ToString())), new("name", new JsonString(friend.Name)), new("relay", JsonNull.Instance), new("audiences", new JsonArray([]))]),
                    signer,
                    ct);
            }
        }
    }

    /// <summary>0 to 3 posts a day, about one on average, the same on every run.</summary>
    private static int PostsOn(int friend, int day) => (int)((((uint)friend * 2654435761u) ^ ((uint)day * 40503u)) % 1000) switch
    {
        < 400 => 0,
        < 750 => 1,
        < 920 => 2,
        _ => 3,
    };

    private static string Body(int friend, int day, int n) =>
        $"Day {day.ToString(CultureInfo.InvariantCulture)} with friend {friend.ToString(CultureInfo.InvariantCulture)}, post {n.ToString(CultureInfo.InvariantCulture)}. "
        + "We walked down to the lake after lunch, the water was cold but the light was beautiful, and somebody brought a thermos of tea. "
        + new string('.', (friend * 31 + day * 17 + n * 7) % 200);

    /// <summary>Waits until the index holds <paramref name="posts"/> posts (read-only: the daemon writes it).</summary>
    private static async Task IndexedAsync(string folder, int posts, CancellationToken ct)
    {
        string db = Path.Combine(folder, ".local", "index.db");
        await World.EventuallyAsync(
            async () =>
            {
                if (!File.Exists(db))
                {
                    return false;
                }

                await using SqliteConnection connection = new($"Data Source={db};Mode=ReadOnly;Pooling=False");
                await connection.OpenAsync(ct);
                await using SqliteCommand count = connection.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM records WHERE kind = 'post'";
                return (long)(await count.ExecuteScalarAsync(ct))! >= posts;
            },
            ct,
            TimeSpan.FromMinutes(30));
    }

    private static void Copy(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static long Bytes(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    private static long IndexBytes(string folder) => Directory.GetFiles(Path.Combine(folder, ".local"), "index.db*").Sum(f => new FileInfo(f).Length);

    private static double Megabytes(long bytes) => bytes / 1024d / 1024d;

    private static long Heap()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static long WorkingSet()
    {
        using Process process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    private static double Percentile(List<double> values, int percent)
    {
        List<double> sorted = [.. values.Order()];
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(percent / 100d * sorted.Count) - 1)];
    }

    /// <summary>A clock the generator moves to each post's time.</summary>
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
