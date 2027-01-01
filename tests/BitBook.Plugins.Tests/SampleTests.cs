// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using BitBook.Plugins.Host;
using BitBook.Plugins.Testing;
using MastodonImporter;
using Reminders;
using UiExample;

namespace BitBook.Plugins.Tests;

/// <summary>The sample plugins (TODO 4.18), each run in process against the real host over a fake BitBook.</summary>
public sealed class SampleTests
{
    private const string Anna = "bb1anna";

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task TheImporterPostsPublicAndFollowersOnlyPostsOnceWithTheirMedia()
    {
        PluginManifest manifest = PluginFixtures.Manifest("samples/MastodonImporter");
        await using PluginTestHost host = await PluginTestHost.StartAsync(new ImporterPlugin(), manifest, ["posts.write:main", "media.write", "ui.contribute", "commands"], cancellationToken: TestContext.Current.CancellationToken);
        string archive = Path.Combine(host.DataDirectory, "import");
        Directory.CreateDirectory(Path.Combine(archive, "media_attachments", "files"));
        await File.WriteAllBytesAsync(Path.Combine(archive, "media_attachments", "files", "beach photo.jpg"), [0xFF, 0xD8, 0xFF, 1, 2, 3], TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(host.DataDirectory, "secret.txt"), "not in the archive", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(archive, "outbox.json"), Outbox(), TestContext.Current.CancellationToken);

        InvokeResult first = await host.InvokeAsync("import", fields: new Dictionary<string, string> { ["media"] = "true" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.Ok, first.Message);
        Assert.Equal("Imported 3 posts.", first.Message);

        IReadOnlyList<Post> posts = host.Backend.Posts;
        Assert.Equal(3, posts.Count);
        Assert.All(posts, p => Assert.Equal("org.bitbook.samples.mastodon-import/1.0.0", p.Generator));
        Assert.All(posts, p => Assert.Equal("main", p.Audience));
        Post beach = Assert.Single(posts, p => p.Body.Contains("At the beach", StringComparison.Ordinal));
        Assert.Equal("At the beach & happy\n\nSecond line\n\n*First posted on Mastodon on 2023-04-05.*", beach.Body);

        // The photo came along under a name BitBook takes; the path pointing out of the archive didn't.
        AttachedFile photo = Assert.Single(host.Backend.Attachments);
        Assert.Equal(beach.Id, photo.RecordId);
        Assert.Equal("beach_photo.jpg", photo.Name);
        Assert.Equal<byte>([0xFF, 0xD8, 0xFF, 1, 2, 3], photo.Bytes);
        Assert.Single(posts, p => p.Body.StartsWith("Leaky", StringComparison.Ordinal));
        Assert.DoesNotContain(posts, p => p.Body.Contains("Only for you", StringComparison.Ordinal));

        // A second run imports nothing again.
        InvokeResult second = await host.InvokeAsync("import", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Imported 0 posts (3 were imported before).", second.Message);
        Assert.Equal(3, host.Backend.Posts.Count);

        // Its settings page is a valid tree and says what happened.
        Assert.True(UiTree.TryParse(host.Contribution("importer")!, out UiNode? page, out string? error), error);
        Assert.Equal("settings-page", page.Kind);
        Assert.Contains("Imported 0 posts", host.Contribution("importer"), StringComparison.Ordinal);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task TheImporterStopsAtTheHourlyLimitAndContinuesNextTime()
    {
        PluginManifest manifest = PluginFixtures.Manifest("samples/MastodonImporter");
        ManualClock clock = new(DateTimeOffset.Parse("2026-11-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        await using PluginTestHost host = await PluginTestHost.StartAsync(new ImporterPlugin(), manifest, ["posts.write:main", "ui.contribute", "commands"], clock: clock, cancellationToken: TestContext.Current.CancellationToken);
        string archive = Path.Combine(host.DataDirectory, "import");
        Directory.CreateDirectory(archive);
        await File.WriteAllTextAsync(Path.Combine(archive, "outbox.json"), Outbox(count: 70), TestContext.Current.CancellationToken);

        InvokeResult first = await host.InvokeAsync("import", fields: new Dictionary<string, string> { ["media"] = "false" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.StartsWith($"Imported {PluginLimits.PostsPerHour}; 10 wait.", first.Message, StringComparison.Ordinal);
        Assert.Equal(PluginLimits.PostsPerHour, host.Backend.Posts.Count);

        clock.Advance(TimeSpan.FromMinutes(61));
        InvokeResult second = await host.InvokeAsync("import", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal($"Imported 10 posts ({PluginLimits.PostsPerHour} were imported before).", second.Message);
        Assert.Equal(70, host.Backend.Posts.Select(p => p.Body).Distinct().Count());
    }

    [Theory]
    [InlineData("<p>Hello <a href=\"x\">@anna</a></p>", "Hello @anna")]
    [InlineData("<p>a<br>b<br />c</p><p>d</p>", "a\nb\nc\n\nd")]
    [InlineData("&lt;script&gt; &amp; more", "<script> & more")]
    public void TheImporterTurnsStatusHtmlIntoText(string html, string text)
    {
        Assert.Equal(text, MastodonArchive.Text(html));
    }

    [Fact]
    public void TheImporterCutsLongPostsAndCleansFileNames()
    {
        string body = ImporterPlugin.Body(new ArchivedPost("x", DateTimeOffset.UnixEpoch, new string('é', 40_000), []));
        Assert.True(Encoding.UTF8.GetByteCount(body) < 64 * 1024);
        Assert.EndsWith("*First posted on Mastodon on 1970-01-01.*", body, StringComparison.Ordinal);
        Assert.Equal("evil_name.jpg", ImporterPlugin.SafeName("..evil name.jpg"));
        Assert.Equal("file", ImporterPlugin.SafeName("..."));
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task RemindersAnswerFriendsInChatsAndRemindThemWhenDue()
    {
        PluginManifest manifest = PluginFixtures.Manifest("samples/Reminders");
        ManualClock clock = new(DateTimeOffset.UtcNow);
        FakeBitBook bitbook = new FakeBitBook(clock: clock).WithFriend(Anna, "Anna");
        string work = PluginFixtures.NewScratch();
        try
        {
            await using (PluginTestHost host = await PluginTestHost.StartAsync(
                new RemindersPlugin(clock, TimeSpan.FromMilliseconds(20)), manifest, ["chats.read", "chats.write", "notifications", "ui.contribute", "commands"], bitbook, work, clock, TestContext.Current.CancellationToken))
            {
                await PluginFixtures.EventuallyAsync(() => bitbook.HasSubscribers, what: "the event subscription");
                bitbook.Receive(Anna, "!remind 10m call Bob");
                await PluginFixtures.EventuallyAsync(() => bitbook.Chat(Anna).Any(m => m.Body == "OK, I'll remind you in 10 minutes."), what: "the bot's answer");
                ChatMessage answer = bitbook.Chat(Anna)[0];
                Assert.Equal(bitbook.Identity, answer.Author);
                Assert.Equal("org.bitbook.samples.reminders/1.0.0", answer.Generator);

                // Its own answer raises no second one, and other messages are left alone.
                bitbook.Receive(Anna, "how are you?");
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.Equal(3, bitbook.Chat(Anna).Count);

                clock.Advance(TimeSpan.FromMinutes(11));
                await PluginFixtures.EventuallyAsync(() => bitbook.Chat(Anna).Any(m => m.Body == "⏰ Reminder: call Bob"), what: "the reminder");

                // The panel adds one for the user, kept across a restart.
                InvokeResult added = await host.InvokeAsync("add", fields: new Dictionary<string, string> { ["what"] = "water the plants", ["when"] = "in 1 hour" }, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal("I'll remind you in 1 hour.", added.Message);
                Assert.Contains("water the plants", host.Contribution("reminders"), StringComparison.Ordinal);
            }

            await using PluginTestHost again = await PluginTestHost.StartAsync(
                new RemindersPlugin(clock, TimeSpan.FromMilliseconds(20)), manifest, ["chats.read", "chats.write", "notifications", "ui.contribute", "commands"], bitbook, work, clock, TestContext.Current.CancellationToken);
            Assert.StartsWith("You have 1 reminder;", (await again.InvokeAsync("list", cancellationToken: TestContext.Current.CancellationToken)).Message, StringComparison.Ordinal);
            clock.Advance(TimeSpan.FromMinutes(61));
            await PluginFixtures.EventuallyAsync(() => bitbook.Notifications.Any(), what: "the notification");
            Assert.Equal(new ShownNotification("org.bitbook.samples.reminders", "Reminder", "water the plants", "Reminders"), Assert.Single(bitbook.Notifications));
            await PluginFixtures.EventuallyAsync(() => (again.Contribution("reminders") ?? string.Empty).Contains("No reminders.", StringComparison.Ordinal), what: "the empty panel");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Theory]
    [InlineData("!remind 10m call Bob", 600, "call Bob")]
    [InlineData("!REMIND 2h  stretch ", 7200, "stretch")]
    [InlineData("!remind 1d pay rent", 86400, "pay rent")]
    [InlineData("!remind 0m nothing", -1, "")]
    [InlineData("!remind 400d too far", -1, "")]
    [InlineData("!remind soon", -1, "")]
    public void RemindersReadTheChatCommand(string body, int seconds, string text)
    {
        (TimeSpan After, string Text)? parsed = RemindersPlugin.ParseRemind(body);
        if (seconds < 0)
        {
            Assert.Null(parsed);
        }
        else
        {
            Assert.Equal((TimeSpan.FromSeconds(seconds), text), parsed);
        }
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task TheUiExampleCountsWordsOnlyInPostsItMayRead()
    {
        PluginManifest manifest = PluginFixtures.Manifest("samples/UiExample");
        FakeBitBook bitbook = new();
        Post friends = bitbook.AddPost(Anna, "One two, three!");
        bitbook.AddPost(bitbook.Identity, "Mine is short");
        Post family = bitbook.AddPost(Anna, "Only for family members here", "aud-family");
        await using PluginTestHost host = await PluginTestHost.StartAsync(new StatsPlugin(), manifest, ["posts.read:main", "notifications", "ui.contribute", "commands"], bitbook, cancellationToken: TestContext.Current.CancellationToken);

        await PluginFixtures.EventuallyAsync(() => (host.Contribution("stats") ?? string.Empty).Contains("**2** posts", StringComparison.Ordinal), what: "the stats panel");
        foreach (string id in new[] { "stats", "settings" })
        {
            Assert.True(UiTree.TryParse(host.Contribution(id)!, out _, out string? error), error);
        }

        Assert.Equal("3 words, about 1 min to read.", (await host.InvokeAsync("count", post: friends, cancellationToken: TestContext.Current.CancellationToken)).Message);
        InvokeResult refused = await host.InvokeAsync("count", post: family, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(refused.Ok);
        Assert.Equal("Writing stats can count only posts shared with Friends.", refused.Message);
        Assert.Empty(bitbook.Notifications);

        Assert.True((await host.InvokeAsync("save", fields: new Dictionary<string, string> { ["notify"] = "true", ["speed"] = "fast (300 words a minute)" }, cancellationToken: TestContext.Current.CancellationToken)).Ok);
        await host.InvokeAsync("count", post: friends, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new ShownNotification("org.bitbook.samples.ui-example", "Word count", "3 words, about 1 min to read.", "Writing stats"), Assert.Single(bitbook.Notifications));
        Assert.Contains("fast (300 words a minute)", host.Contribution("settings"), StringComparison.Ordinal);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginRefusedWhileStartingRunsOnAndSaysWhatItNeeds()
    {
        // Without posts.read:main the UI example's first count is refused: it must not crash at every start.
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBitBook bitbook = new();
        Post post = bitbook.AddPost(Anna, "One two three");
        await using PluginTestHost host = await PluginTestHost.StartAsync(new StatsPlugin(), PluginFixtures.Manifest("samples/UiExample"), ["ui.contribute", "commands"], bitbook, cancellationToken: ct);
        await PluginFixtures.EventuallyAsync(() => (host.Contribution("stats") ?? string.Empty).Contains("needs to read posts shared with Friends", StringComparison.Ordinal), what: "the panel");
        InvokeResult count = await host.InvokeAsync("count", post: post, cancellationToken: ct);
        Assert.Equal((false, "Writing stats can count only posts shared with Friends."), (count.Ok, count.Message));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("one", 1)]
    [InlineData("  it's a dog-eat-dog world ", 7)]
    [InlineData("Grüße aus Köln 2026", 4)]
    public void TheUiExampleCountsWords(string text, int words)
    {
        Assert.Equal(words, StatsPlugin.Words(text));
    }

    [Fact]
    public void EverySamplePackageIsValidAndUnsigned()
    {
        foreach (string project in new[] { "samples/MastodonImporter", "samples/Reminders", "samples/UiExample", "test/Misbehaving", "template/MyPlugin" })
        {
            using FileStream stream = File.OpenRead(PluginFixtures.Package(project));
            Assert.True(PluginPackage.TryRead(stream, out PluginPackage? package, out IReadOnlyList<string> errors), $"{project}: {string.Join("; ", errors)}");
            Assert.Equal(File.ReadAllBytes(Path.Combine(PluginFixtures.RepoRoot(), "plugins", project, "plugin.toml")), package.Files["plugin.toml"]);
            Assert.Equal(PluginFixtures.Manifest(project).Id, package.Manifest.Id);
            Assert.Null(package.Signature);
            Assert.Contains(package.Manifest.Entry, package.Files.Keys);
            Assert.Contains(Path.ChangeExtension(package.Manifest.Entry, ".runtimeconfig.json"), package.Files.Keys);
            Assert.DoesNotContain(package.Files.Keys, f => f.EndsWith(".bbplugin", StringComparison.Ordinal));
        }
    }

    /// <summary>A Mastodon outbox: a public post with a photo, a followers-only one, a direct message, a boost, and a post whose media points outside the archive.</summary>
    private static string Outbox(int count = 0)
    {
        List<object> items = [];
        if (count > 0)
        {
            for (int i = 0; i < count; i++)
            {
                items.Add(Create($"https://m.example/statuses/{i}", $"2023-01-01T00:{i / 60:00}:{i % 60:00}Z", $"<p>Post {i}</p>", ["https://www.w3.org/ns/activitystreams#Public"], []));
            }
        }
        else
        {
            items.Add(Create("https://m.example/statuses/1", "2023-04-05T10:00:00Z", "<p>At the beach &amp; happy</p><p>Second line</p>", ["https://www.w3.org/ns/activitystreams#Public"], ["/media_attachments/files/beach photo.jpg"]));
            items.Add(Create("https://m.example/statuses/2", "2023-04-06T10:00:00Z", "<p>For followers</p>", ["https://m.example/users/me/followers"], []));
            items.Add(Create("https://m.example/statuses/3", "2023-04-07T10:00:00Z", "<p>Only for you</p>", ["https://m.example/users/anna"], []));
            items.Add(new { type = "Announce", published = "2023-04-08T10:00:00Z", @object = "https://other.example/statuses/9" });
            items.Add(Create("https://m.example/statuses/4", "2023-04-09T10:00:00Z", "<p>Leaky</p>", ["https://www.w3.org/ns/activitystreams#Public"], ["/../secret.txt"]));
        }

        return JsonSerializer.Serialize(new Dictionary<string, object> { ["@context"] = "https://www.w3.org/ns/activitystreams", ["type"] = "OrderedCollection", ["orderedItems"] = items });
    }

    private static object Create(string id, string published, string content, string[] to, string[] media)
    {
        return new
        {
            type = "Create",
            published,
            @object = new { id, published, content, to, cc = Array.Empty<string>(), attachment = media.Select(m => new { type = "Document", mediaType = "image/jpeg", url = m }).ToArray() },
        };
    }
}
