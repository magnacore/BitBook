// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Abstractions;
using BitBook.Plugins.Host;
using BitBook.Plugins.Sdk;
using BitBook.Plugins.Testing;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;

namespace BitBook.Plugins.Tests;

/// <summary>
/// The malicious-plugin suite (TODO 4.19): a plugin's own socket, called the way a hostile plugin (or another program)
/// would, around every check the host makes. Each refusal is the host's, before the daemon sees anything.
/// </summary>
public sealed class HostSecurityTests
{
    private const string Id = "org.example.probe";
    private const string Anna = "bb1anna";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task EveryCallNeedsThisPluginsToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["timeline.read"]);
        await using PluginTestHost other = await StartAsync(["timeline.read"], id: "org.example.other");
        foreach (string? token in new[] { null, string.Empty, "x", host.Session.Token[..^1] + "A", other.Session.Token })
        {
            RpcException e = await Assert.ThrowsAsync<RpcException>(async () => await new Timeline.TimelineClient(host.Connect(token)).ListPostsAsync(new ListPostsRequest(), cancellationToken: ct));
            Assert.Equal(StatusCode.Unauthenticated, e.StatusCode);
        }

        Assert.Empty((await new Timeline.TimelineClient(host.Connect(host.Session.Token)).ListPostsAsync(new ListPostsRequest(), cancellationToken: ct)).Posts);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task NothingButHelloComesFirstAndHelloMustNameThisPlugin()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PluginManifest manifest = Manifest(["timeline.read"]);
        string work = PluginFixtures.NewScratch();
        PluginSession session = new(manifest, [new PluginScope(PluginScopeKind.TimelineRead)], new FakeBitBook(), Path.Combine(work, "staging"), new PluginLog(Path.Combine(work, "log"), TimeProvider.System), TimeProvider.System);
        WebApplication server = await PluginServer.StartAsync(session, Path.Combine(work, "p.sock"), identity: null, ct);
        try
        {
            using GrpcChannel channel = DaemonChannel.Create(Path.Combine(work, "p.sock"));
            CallInvoker invoker = channel.Intercept(m =>
            {
                m.Add(PluginTokenInterceptor.Header, session.Token);
                return m;
            });
            RpcException early = await Assert.ThrowsAsync<RpcException>(async () => await new Timeline.TimelineClient(invoker).ListPostsAsync(new ListPostsRequest(), cancellationToken: ct));
            Assert.Equal(StatusCode.FailedPrecondition, early.StatusCode);

            Session.SessionClient hello = new(invoker);
            foreach (HelloRequest wrong in new[] { new HelloRequest { PluginId = "org.example.other", Api = PluginApi.Version }, new HelloRequest { PluginId = Id, Api = "bitbook.plugin.v9" } })
            {
                RpcException e = await Assert.ThrowsAsync<RpcException>(async () => await hello.HelloAsync(wrong, cancellationToken: ct));
                Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
            }

            HelloReply reply = await hello.HelloAsync(new HelloRequest { PluginId = Id, Api = PluginApi.Version }, cancellationToken: ct);
            Assert.Equal(["timeline.read"], reply.Granted);
            Assert.Empty((await new Timeline.TimelineClient(invoker).ListPostsAsync(new ListPostsRequest(), cancellationToken: ct)).Posts);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(work, "p.sock")));
            }
        }
        finally
        {
            await server.StopAsync(ct);
            await server.DisposeAsync();
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task EveryServiceRefusesWithoutItsPermission()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Granted: reading and writing Friends posts only. Everything else must be refused.
        FakeBitBook bitbook = new FakeBitBook().WithFriend(Anna, "Anna");
        Post family = bitbook.AddPost(Anna, "family only", "aud-family");
        await using PluginTestHost host = await StartAsync(["posts.read:main", "posts.write:main"], bitbook);
        CallInvoker api = host.Connect(host.Session.Token);

        (string Call, Func<Task> Run, StatusCode Expected)[] calls =
        [
            ("ListPosts of another audience", () => new Timeline.TimelineClient(api).ListPostsAsync(new ListPostsRequest { Audience = "aud-family" }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("GetPost of another audience", () => new Timeline.TimelineClient(api).GetPostAsync(new GetPostRequest { Author = Anna, Id = family.Id }, cancellationToken: ct).ResponseAsync, StatusCode.NotFound),
            ("CreatePost to another audience", () => new Publishing.PublishingClient(api).CreatePostAsync(new CreatePostRequest { Audience = "aud-family", Body = "x" }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("UploadMedia", () => UploadAsync(api, "a.jpg", [1]), StatusCode.PermissionDenied),
            ("CreatePost with media", () => new Publishing.PublishingClient(api).CreatePostAsync(new CreatePostRequest { Body = "x", Media = { "00000000000000000000000000000000" } }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("ListConversations", () => new Chats.ChatsClient(api).ListConversationsAsync(new ListConversationsRequest(), cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("ListMessages", () => new Chats.ChatsClient(api).ListMessagesAsync(new ListMessagesRequest { Friend = Anna }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("SendMessage", () => new Chats.ChatsClient(api).SendMessageAsync(new SendMessageRequest { Friend = Anna, Body = "x" }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("ListFriends", () => new Friends.FriendsClient(api).ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("Notify", () => new Notifications.NotificationsClient(api).NotifyAsync(new NotifyRequest { Title = "x" }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
            ("SetContribution", () => new Ui.UiClient(api).SetContributionAsync(new Contribution { Id = "panel", Tree = "{\"type\":\"text\",\"markdown\":\"x\"}" }, cancellationToken: ct).ResponseAsync, StatusCode.PermissionDenied),
        ];
        foreach ((string call, Func<Task> run, StatusCode expected) in calls)
        {
            RpcException e = await Assert.ThrowsAsync<RpcException>(run);
            Assert.True(e.StatusCode == expected, $"{call}: {e.StatusCode}, expected {expected}");
        }

        // Nothing reached the daemon: no post, no message, no notification.
        Assert.Equal([family.Id], bitbook.Posts.Select(p => p.Id));
        Assert.Empty(bitbook.Chat(Anna));
        Assert.Empty(bitbook.Notifications);

        // What it was granted works.
        await new Publishing.PublishingClient(api).CreatePostAsync(new CreatePostRequest { Body = "allowed" }, cancellationToken: ct);
        Assert.Equal(2, bitbook.Posts.Count);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginEditsAndDeletesOnlyThePostsItWrote()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBitBook bitbook = new();
        Post users = bitbook.AddPost(bitbook.Identity, "the user's own");
        Post others = bitbook.AddPost(bitbook.Identity, "another plugin's", generator: "org.example.other/1.0.0");
        Post lookalike = bitbook.AddPost(bitbook.Identity, "a longer id's", generator: Id + "x/1.0.0");
        Post friends = bitbook.AddPost(Anna, "Anna's", generator: Id + "/1.0.0");
        await using PluginTestHost host = await StartAsync(["posts.write:main"], bitbook);
        Publishing.PublishingClient publishing = new(host.Connect(host.Session.Token));
        foreach (Post post in new[] { users, others, lookalike, friends })
        {
            RpcException edit = await Assert.ThrowsAsync<RpcException>(async () => await publishing.EditPostAsync(new EditPostRequest { Id = post.Id, Body = "changed" }, cancellationToken: ct));
            Assert.Equal(StatusCode.PermissionDenied, edit.StatusCode);
            RpcException delete = await Assert.ThrowsAsync<RpcException>(async () => await publishing.DeletePostAsync(new DeletePostRequest { Id = post.Id }, cancellationToken: ct));
            Assert.Equal(StatusCode.PermissionDenied, delete.StatusCode);
        }

        Assert.Equal(4, bitbook.Posts.Count);
        Assert.DoesNotContain(bitbook.Posts, p => p.Edited);

        string mine = (await publishing.CreatePostAsync(new CreatePostRequest { Body = "mine" }, cancellationToken: ct)).Id;
        await publishing.EditPostAsync(new EditPostRequest { Id = mine, Body = "mine, edited" }, cancellationToken: ct);
        Assert.Equal("mine, edited", bitbook.Posts.Single(p => p.Id == mine).Body);
        await publishing.DeletePostAsync(new DeletePostRequest { Id = mine }, cancellationToken: ct);
        Assert.DoesNotContain(bitbook.Posts, p => p.Id == mine);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task AttachmentsAreHiddenWithoutMediaRead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBitBook bitbook = new();
        Post post = bitbook.AddPost(Anna, "a photo");
        post.Attachments.Add(new Attachment { Path = "media/2026/11/x/a.jpg", Mime = "image/jpeg", Size = 3 });
        await using PluginTestHost host = await StartAsync(["timeline.read"], bitbook);
        Timeline.TimelineClient timeline = new(host.Connect(host.Session.Token));
        Assert.Empty((await timeline.ListPostsAsync(new ListPostsRequest(), cancellationToken: ct)).Posts.Single().Attachments);
        Assert.Empty((await timeline.GetPostAsync(new GetPostRequest { Author = Anna, Id = post.Id }, cancellationToken: ct)).Attachments);
    }

    [Theory(Timeout = PluginFixtures.TestTimeout)]
    [InlineData("../escape.jpg")]
    [InlineData(".hidden")]
    [InlineData("dir/file.jpg")]
    [InlineData("")]
    [InlineData("con:stream")]
    [InlineData("name\nnewline")]
    public async Task UploadNamesCantLeaveTheStagingFolder(string name)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["media.write", "posts.write:main"]);
        RpcException e = await Assert.ThrowsAsync<RpcException>(() => UploadAsync(host.Connect(host.Session.Token), name, [1, 2, 3]));
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Session.StagingDirectory));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(host.Session.StagingDirectory)!, "escape.jpg", SearchOption.AllDirectories));
    }

    [Theory(Timeout = PluginFixtures.TestTimeout)]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("../../staging")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    public async Task OnlyThePluginsOwnUploadsCanBeAttached(string handle)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["media.write", "posts.write:main"]);
        RpcException e = await Assert.ThrowsAsync<RpcException>(async () =>
            await new Publishing.PublishingClient(host.Connect(host.Session.Token)).CreatePostAsync(new CreatePostRequest { Body = "x", Media = { handle } }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        Assert.Empty(host.Backend.Posts);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task AnUploadIsAttachedOnceThenGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["media.write", "posts.write:main"]);
        CallInvoker api = host.Connect(host.Session.Token);
        string handle = await UploadAsync(api, "photo.jpg", [9, 8, 7]);
        Publishing.PublishingClient publishing = new(api);
        await publishing.CreatePostAsync(new CreatePostRequest { Body = "x", Media = { handle } }, cancellationToken: ct);
        Assert.Equal<byte>([9, 8, 7], Assert.Single(host.Backend.Attachments).Bytes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Session.StagingDirectory));
        RpcException again = await Assert.ThrowsAsync<RpcException>(async () => await publishing.CreatePostAsync(new CreatePostRequest { Body = "y", Media = { handle } }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, again.StatusCode);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task AnOversizedMessageIsRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["media.write"]);

        // The server refuses the message (RESOURCE_EXHAUSTED) before reading it. What the sending client sees is
        // timing: the refusal, a reset, or (HttpClient waiting on HTTP/2 flow control after the server answered) nothing,
        // with its write stuck. That only ever stalls the misbehaving plugin's own call, so this checks the host: the
        // message is never accepted, nothing is staged, and the plugin's socket still answers.
        CallInvoker api = host.Connect(host.Session.Token);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<RpcException?> attempt = Task.Run(
            async () =>
            {
                try
                {
                    using AsyncClientStreamingCall<MediaChunk, MediaHandle> upload = new Publishing.PublishingClient(api).UploadMedia(cancellationToken: limit.Token);
                    await upload.RequestStream.WriteAsync(new MediaChunk { Name = "big.bin", Data = ByteString.CopyFrom(new byte[PluginServer.MaxMessageBytes + 1]) }, limit.Token);
                    await upload.RequestStream.CompleteAsync();
                    await upload.ResponseAsync;
                    return null;
                }
                catch (RpcException e)
                {
                    return e;
                }
            },
            CancellationToken.None);
        if (await Task.WhenAny(attempt, Task.Delay(TimeSpan.FromSeconds(20), ct)) == attempt)
        {
            RpcException refused = Assert.IsType<RpcException>(await attempt);
            Assert.Contains(refused.StatusCode, new[] { StatusCode.ResourceExhausted, StatusCode.Cancelled });
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Session.StagingDirectory));
        string handle = await UploadAsync(host.Connect(host.Session.Token), "small.jpg", [1, 2, 3]).WaitAsync(TimeSpan.FromSeconds(60), ct);
        Assert.Equal([handle], Directory.EnumerateDirectories(host.Session.StagingDirectory).Select(Path.GetFileName));
        await limit.CancelAsync();
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task RateLimitsStopFloods()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ManualClock clock = new(DateTimeOffset.UtcNow);
        FakeBitBook bitbook = new FakeBitBook(clock: clock).WithFriend(Anna, "Anna");
        await using PluginTestHost host = await StartAsync(["posts.write:main", "chats.write", "ui.contribute"], bitbook, clock);
        CallInvoker api = host.Connect(host.Session.Token);
        Publishing.PublishingClient publishing = new(api);
        for (int i = 0; i < PluginLimits.PostsPerHour; i++)
        {
            await publishing.CreatePostAsync(new CreatePostRequest { Body = $"{i}" }, cancellationToken: ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(async () => await publishing.CreatePostAsync(new CreatePostRequest { Body = "one more" }, cancellationToken: ct))).StatusCode);
        Assert.Equal(PluginLimits.PostsPerHour, bitbook.Posts.Count);

        Chats.ChatsClient chats = new(api);
        for (int i = 0; i < PluginLimits.ChatsPerHour; i++)
        {
            await chats.SendMessageAsync(new SendMessageRequest { Friend = Anna, Body = $"{i}" }, cancellationToken: ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(async () => await chats.SendMessageAsync(new SendMessageRequest { Friend = Anna, Body = "one more" }, cancellationToken: ct))).StatusCode);

        Ui.UiClient ui = new(api);
        Contribution tree = new() { Id = "panel", Tree = "{\"type\":\"text\",\"markdown\":\"x\"}" };
        for (int i = 0; i < PluginSession.ContributionUpdatesPerSecond; i++)
        {
            await ui.SetContributionAsync(tree, cancellationToken: ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(async () => await ui.SetContributionAsync(tree, cancellationToken: ct))).StatusCode);

        // An hour later it may post again.
        clock.Advance(TimeSpan.FromMinutes(61));
        await publishing.CreatePostAsync(new CreatePostRequest { Body = "later" }, cancellationToken: ct);
        await ui.SetContributionAsync(tree, cancellationToken: ct);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task UploadsNobodyAttachesDontPileUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["media.write", "posts.write:main"]);
        CallInvoker api = host.Connect(host.Session.Token);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => UploadAsync(api, "empty.jpg", []))).StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.Session.StagingDirectory));

        string first = await UploadAsync(api, "a.jpg", [1]);
        for (int i = 1; i < PublishingService.MaxWaiting; i++)
        {
            await UploadAsync(api, "a.jpg", [1]);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(() => UploadAsync(api, "a.jpg", [1]))).StatusCode);

        // One attached makes room for one more; one forgotten for an hour goes away.
        await new Publishing.PublishingClient(api).CreatePostAsync(new CreatePostRequest { Body = "x", Media = { first } }, cancellationToken: ct);
        string forgotten = await UploadAsync(api, "a.jpg", [1]);
        Directory.SetLastWriteTimeUtc(Path.Combine(host.Session.StagingDirectory, forgotten), DateTime.UtcNow - TimeSpan.FromMinutes(61));
        await UploadAsync(api, "a.jpg", [1]);
        Assert.False(Directory.Exists(Path.Combine(host.Session.StagingDirectory, forgotten)));
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task NotificationsAreLimitedAndNameThePlugin()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBitBook bitbook = new();
        await using PluginTestHost host = await StartAsync(["notifications"], bitbook);
        Notifications.NotificationsClient notifications = new(host.Connect(host.Session.Token));
        for (int i = 0; i < PluginLimits.NotificationsPerHour; i++)
        {
            await notifications.NotifyAsync(new NotifyRequest { Title = "Look" }, cancellationToken: ct);
        }

        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(async () => await notifications.NotifyAsync(new NotifyRequest { Title = "Look" }, cancellationToken: ct))).StatusCode);
        Assert.Equal(PluginLimits.NotificationsPerHour, bitbook.Notifications.Count);
        Assert.All(bitbook.Notifications, n => Assert.Equal(host.Session.Manifest.Name, n.PluginName));
    }

    [Theory]
    [InlineData(SignatureState.Verified, "bb1anna", SignatureState.Verified, "bb1anna", false)]
    [InlineData(SignatureState.Verified, "bb1anna", SignatureState.Verified, "bb1mallory", true)]
    [InlineData(SignatureState.Verified, "bb1anna", SignatureState.None, null, true)]
    [InlineData(SignatureState.None, null, SignatureState.Verified, "bb1mallory", true)]
    [InlineData(SignatureState.None, null, SignatureState.None, null, false)] // unsigned asks for a confirmation anyway
    public void AnUpdateIsTheSameAuthorsOnlyWhenTheSignaturesSaySo(SignatureState before, string? author, SignatureState now, string? by, bool another)
    {
        InstalledPlugin installed = new(Id, "1.0.0", true, [], "blake3:x", before, author);
        Assert.Equal(another, PluginManager.IsAnotherAuthor(installed, new SignatureCheck(now, by, null)));
        Assert.False(PluginManager.IsAnotherAuthor(null, new SignatureCheck(now, by, null)));
    }

    [Fact]
    public void ManySmallUploadsCountOnceAMinute()
    {
        ManualClock clock = new(DateTimeOffset.UtcNow);
        PluginLimits limits = new(clock);
        for (int i = 0; i < 1000; i++)
        {
            Assert.True(limits.TryMedia(PluginLimits.MediaBytesPerDay / 1000));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.False(limits.TryMedia(PluginLimits.MediaBytesPerDay / 1000));
        clock.Advance(TimeSpan.FromHours(24));
        Assert.True(limits.TryMedia(PluginLimits.MediaBytesPerDay / 1000));
    }

    [Fact]
    public async Task TheLogStaysSmallAndOneLineEach()
    {
        string path = Path.Combine(PluginFixtures.NewScratch(), "plugins.log");
        PluginLog log = new(path, TimeProvider.System);
        log.Write(Id, "says: one\ntwo\u001b[2J\rthree");
        Assert.EndsWith(" says: one two [2J three\n", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        await File.AppendAllTextAsync(path, new string('x', (int)PluginLog.MaxBytes), TestContext.Current.CancellationToken);
        log.Write(Id, "posted");
        Assert.Single(await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(Path.ChangeExtension(path, ".old.log")));
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void TheDailyMediaLimitCounts()
    {
        ManualClock clock = new(DateTimeOffset.UtcNow);
        PluginSession session = new(Manifest(["media.write"]), [new PluginScope(PluginScopeKind.MediaWrite)], new FakeBitBook(), "staging", new PluginLog(Path.Combine(AppContext.BaseDirectory, "media-limit.log"), clock), clock);
        session.CountMedia(PluginLimits.MediaBytesPerDay - 1);
        session.CountMedia(1);
        Assert.Equal(StatusCode.ResourceExhausted, Assert.Throws<RpcException>(() => session.CountMedia(1)).StatusCode);
        clock.Advance(TimeSpan.FromHours(25));
        session.CountMedia(1);
    }

    [Theory(Timeout = PluginFixtures.TestTimeout)]
    [InlineData("not-declared", "{\"type\":\"text\",\"markdown\":\"x\"}")]
    [InlineData("panel", "{\"type\":\"script\",\"src\":\"https://evil.example/x.js\"}")]
    [InlineData("panel", "{\"type\":\"text\",\"markdown\":\"x\",\"color\":\"#ff0000\"}")]
    [InlineData("panel", "not json")]
    public async Task OnlyDeclaredValidUiIsShown(string id, string tree)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PluginTestHost host = await StartAsync(["ui.contribute"]);
        RpcException e = await Assert.ThrowsAsync<RpcException>(async () => await new Ui.UiClient(host.Connect(host.Session.Token)).SetContributionAsync(new Contribution { Id = id, Tree = tree }, cancellationToken: ct));
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        Assert.Empty(host.Session.Contributions);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginHearsOnlyWhatItMayKnow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeBitBook bitbook = new();
        await using PluginTestHost host = await StartAsync(["posts.read:main"], bitbook);
        using AsyncServerStreamingCall<Event> events = new Events.EventsClient(host.Connect(host.Session.Token)).Subscribe(new SubscribeRequest(), cancellationToken: ct);
        await PluginFixtures.EventuallyAsync(() => bitbook.HasSubscribers, what: "the subscription");
        bitbook.Raise(new PluginEvent("post.received", Anna, "aud-family"));
        bitbook.Raise(new PluginEvent("chat.received", Anna, string.Empty));
        bitbook.Raise(new PluginEvent("friend.accepted", Anna, string.Empty));
        bitbook.Raise(new PluginEvent("post.received", Anna, "main"));
        Assert.True(await events.ResponseStream.MoveNext(ct));
        Assert.Equal(new Event { Kind = "post.received", Identity = Anna, Audience = "main" }, events.ResponseStream.Current);
        bitbook.Raise(new PluginEvent("sync.completed", Anna, string.Empty));
        Assert.True(await events.ResponseStream.MoveNext(ct));
        Assert.Equal("sync.completed", events.ResponseStream.Current.Kind);
    }

    private static async Task<string> UploadAsync(CallInvoker api, string name, byte[] data)
    {
        using MemoryStream content = new(data);
        return await new Publishing.PublishingClient(api).UploadAsync(name, content, Ct);
    }

    private static Task<PluginTestHost> StartAsync(string[] grants, FakeBitBook? bitbook = null, TimeProvider? clock = null, string id = Id) =>
        PluginTestHost.StartAsync(new IdlePlugin(), Manifest(grants, id), grants, bitbook, clock: clock, cancellationToken: Ct);

    /// <summary>A manifest asking for <paramref name="permissions"/>, with one panel if it may contribute UI.</summary>
    private static PluginManifest Manifest(string[] permissions, string id = Id)
    {
        string toml = $"""
            id = "{id}"
            name = "Probe"
            version = "1.0.0"
            api = "bitbook.plugin.v1"
            license = "GPL-3.0-or-later"
            authors = ["Test"]
            description = "Probes the host."
            entry = "lib/Probe.dll"
            min_bitbook = "1.0.0"
            permissions = [{string.Join(", ", permissions.Select(p => $"\"{p}\""))}]

            """;
        if (permissions.Contains("ui.contribute"))
        {
            toml += """

                [[ui.contributions]]
                placement = "panel"
                id = "panel"
                title = "Probe"
                """;
        }

        return PluginManifest.TryParse(toml, out PluginManifest? manifest, out IReadOnlyList<string> errors) ? manifest : throw new InvalidOperationException(string.Join("; ", errors));
    }

    /// <summary>A plugin that only connects: the tests make the calls themselves, on its socket and token.</summary>
    private sealed class IdlePlugin : BitBookPlugin;
}
