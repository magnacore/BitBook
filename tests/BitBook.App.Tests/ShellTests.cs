// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Platform;
using BitBook.App.Theme;
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;

namespace BitBook.App.Tests;

/// <summary>The shell (TODO 4.3a/d): it follows the daemon to the right screen, and the width to the right layout.</summary>
public sealed class ShellTests
{
    [Theory]
    [InlineData(320, SizeClass.Compact)]
    [InlineData(599, SizeClass.Compact)]
    [InlineData(600, SizeClass.Medium)]
    [InlineData(839, SizeClass.Medium)]
    [InlineData(840, SizeClass.Expanded)]
    [InlineData(1199, SizeClass.Expanded)]
    [InlineData(1200, SizeClass.Large)]
    public void WidthsMapToTheDesignBreakpoints(double width, SizeClass expected)
    {
        ShellViewModel shell = new(new TestRig().Services, new InlineUiThread());
        shell.UpdateWidth(width);
        Assert.Equal(expected, shell.SizeClass);
        Assert.Equal(expected == SizeClass.Compact, shell.IsCompact);
        Assert.Equal(expected >= SizeClass.Expanded, shell.HasTwoPanes);
    }

    [Fact]
    public void TheScreenFollowsTheDaemon()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        Assert.True(shell.IsWaiting);

        rig.Connection.Lose();
        Assert.True(shell.IsNoDaemon);

        rig.Connection.Set(DaemonState.Locked);
        Assert.IsType<UnlockViewModel>(shell.Gate);

        rig.Connection.Set(DaemonState.Running);
        Assert.True(shell.IsMain);
        Assert.Null(shell.Gate);
        Assert.IsType<TimelineViewModel>(shell.Page);

        rig.Connection.Set(DaemonState.DuplicateDevice);
        Assert.True(Assert.IsType<MoveOrCopyViewModel>(shell.Gate).IsDuplicate);

        rig.Connection.Set(DaemonState.Failed);
        Assert.True(shell.IsProblem);
    }

    [Fact]
    public void NavigationKeepsEachPage()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        PageViewModel timeline = shell.Page!;
        shell.NavIndex = (int)Destination.Friends;
        Assert.Equal(Destination.Friends, shell.Destination);
        FriendsViewModel friends = Assert.IsType<FriendsViewModel>(shell.Page);
        Assert.Equal(2, friends.Friends.Count);
        Assert.Single(friends.Requests);

        shell.Navigate(Destination.Timeline);
        Assert.Same(timeline, shell.Page);
    }

    [Fact]
    public void EventsReachTheOpenPages()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        TimelineViewModel timeline = Assert.IsType<TimelineViewModel>(shell.Page);
        Assert.False(timeline.HasNewPosts);

        rig.Connection.Raise(new DaemonEvent { FeedUpdated = new FeedUpdated { Owner = "bb1anna", Feed = "main", Posts = 1 } });
        Assert.True(timeline.HasNewPosts);
    }

    [Fact]
    public async Task OlderPostsAreOfferedOnlyWhileMoreMayFollow()
    {
        // A short timeline has nothing older (DESIGN.md §5.1).
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        Assert.False(Assert.IsType<TimelineViewModel>(shell.Page).HasOlder);

        // A full page may have more behind it, until a page comes back short.
        TestRig full = new();
        full.Daemon.On<TimelineRequest>("Timeline", request => new TimelineResponse
        {
            Posts =
            {
                Enumerable.Range(0, string.IsNullOrEmpty(request.Before) ? TimelineViewModel.PageSize : 3)
                    .Select(i => new TimelinePost { FeedOwner = "bb1anna", Feed = "main", Author = "bb1anna", AuthorName = "Anna", Id = $"01JC{i:D22}", Body = "Hi" }),
            },
        });
        ShellViewModel fullShell = new(full.Services, new InlineUiThread());
        full.Connection.Set(DaemonState.Running);
        TimelineViewModel timeline = Assert.IsType<TimelineViewModel>(fullShell.Page);
        Assert.True(timeline.HasOlder);

        await timeline.LoadMoreAsync();
        Assert.Equal(TimelineViewModel.PageSize + 3, timeline.Posts.Count);
        Assert.False(timeline.HasOlder);
    }

    [Fact]
    public void TimesReadAsPeopleSayThem()
    {
        DateTimeOffset now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("never", Display.Since(string.Empty, now));
        Assert.Equal("never", Display.Since("yesterday", now));
        Assert.Equal("just now", Display.Since("2026-11-05T11:59:30Z", now));
        Assert.Equal("5m ago", Display.Since("2026-11-05T11:55:00Z", now));
        Assert.Equal("2h ago", Display.Since("2026-11-05T10:00:00Z", now));
        Assert.Equal("3d ago", Display.Since("2026-11-02T12:00:00Z", now));
        Assert.Equal("01JC", Display.Abbreviate("01JC"));
        Assert.Equal("AE", Display.Initials("Anna Example"));
        Assert.Equal("?", Display.Initials(" "));
        Assert.Equal("11.4 MB", Display.Size(12_000_000));
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero), Display.TimeOf("01M6MG2P00" + new string('0', 16)));
        Assert.Null(Display.TimeOf("short"));
    }

    [Fact]
    public void TheComposeButtonGivesWayToAnOpenDetail()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        shell.UpdateWidth(400);
        Assert.True(shell.ShowFab);
        shell.Compose();
        Assert.False(shell.ShowFab);
        Assert.True(shell.ShowDetailOverlay);
        shell.CloseDetail();
        Assert.True(shell.ShowFab);
        shell.Navigate(Destination.Me);
        Assert.False(shell.ShowFab); // It would cover the page's rows.
        shell.Navigate(Destination.Timeline);
        Assert.True(shell.ShowFab);
    }

    [Theory]
    [InlineData(400, false, false)]
    [InlineData(720, true, false)]
    [InlineData(1000, true, false)]
    [InlineData(1280, true, true)]
    public void TheRailBecomesASidebarOnlyWhenThereIsRoom(double width, bool rail, bool sidebar)
    {
        ShellViewModel shell = new(LayoutTests.Populated().Services, new InlineUiThread());
        shell.UpdateWidth(width);
        Assert.Equal((rail, sidebar), (shell.ShowRail, shell.IsLarge));
    }

    [Fact]
    public async Task TheHeartReactsTakesItBackAndStaysAsItWasWhenTheDaemonRefuses()
    {
        TestRig rig = LayoutTests.Populated();
        TimelinePost post = new() { Author = "bb1anna", AuthorName = "Anna", Id = "01JC0000000000000000000000", Reactions = 2 };
        bool refuse = true;
        RpcException notNow = new(new Grpc.Core.Status(StatusCode.Unavailable, "not now"));
        rig.Daemon.On<ReactRequest>("React", _ => refuse ? throw notNow : new CommentResponse());
        rig.Daemon.On<ReactRequest>("Unreact", _ => refuse ? throw notNow : new UnreactResponse { Removed = 1 });
        PostViewModel card = new(rig.Services, new InlineUiThread(), post, "bb1me");

        await card.ReactCommand.ExecuteAsync(null);
        Assert.Equal((false, 2u), (card.Reacted, card.ReactionCount));

        refuse = false;
        await card.ReactCommand.ExecuteAsync(null);
        Assert.Equal((true, 3u, Localization.Strings.TakeBackYourHeart), (card.Reacted, card.ReactionCount, card.ReactLabel));
        Assert.Equal(("bb1anna", post.Id, "❤"), rig.Daemon.RequestsTo<ReactRequest>("React").Select(r => (r.PostAuthor, r.PostId, r.Reaction)).Last());

        refuse = true;
        await card.ReactCommand.ExecuteAsync(null);
        Assert.Equal((true, 3u), (card.Reacted, card.ReactionCount));

        refuse = false;
        await card.ReactCommand.ExecuteAsync(null);
        Assert.Equal((false, 2u), (card.Reacted, card.ReactionCount));
        Assert.Equal(("bb1anna", post.Id, "❤"), rig.Daemon.RequestsTo<ReactRequest>("Unreact").Select(r => (r.PostAuthor, r.PostId, r.Reaction)).Last());

        // The daemon remembers: after a restart, or on another device, the heart is as you left it.
        Assert.True(new PostViewModel(rig.Services, new InlineUiThread(), new TimelinePost(post) { OwnReactions = { "👍", "❤" } }, "bb1me").Reacted);
        Assert.False(new PostViewModel(rig.Services, new InlineUiThread(), new TimelinePost(post) { OwnReactions = { "👍" } }, "bb1me").Reacted);
    }

    [Fact]
    public async Task ThePostPagesReactionsAreSwitchesToo()
    {
        TestRig rig = LayoutTests.Populated();
        bool liked = true;
        rig.Daemon.On<CommentsRequest>("Comments", _ => new CommentsResponse { Reactions = { new PostReaction { Reaction = "👍", Count = liked ? 2u : 1u, Own = liked } } });
        rig.Daemon.On<ReactRequest>("React", _ => new CommentResponse());
        rig.Daemon.On<ReactRequest>("Unreact", _ =>
        {
            liked = false;
            return new UnreactResponse { Removed = 1 };
        });
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        PostDetailViewModel page = new(rig.Services, new InlineUiThread(), shell, "bb1anna", "01JC0000000000000000000000");
        await page.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal((true, false), (page.Liked, page.Laughed));

        await page.ReactAsync("👍");
        Assert.Equal((false, "👍 1"), (page.Liked, page.Reactions));
        Assert.Empty(rig.Daemon.RequestsTo<ReactRequest>("React"));
        await page.ReactAsync("😂");
        Assert.Equal("😂", Assert.Single(rig.Daemon.RequestsTo<ReactRequest>("React")).Reaction);
    }

    [Fact]
    public void APersonKeepsTheirColour()
    {
        // A fixed value: the colour must not change between runs, versions or devices.
        Assert.Equal(PersonTone.Four, new AvatarViewModel("bb1anna", "Anna").Tone);
        Assert.Equal(new AvatarViewModel("bb1anna", "Anna").Tone, new AvatarViewModel("bb1anna", "Another name").Tone);
        HashSet<PersonTone> tones = [.. Enumerable.Range(0, 200).Select(i => new AvatarViewModel($"bb1friend{i}", "F").Tone)];
        Assert.Equal(Enum.GetValues<PersonTone>().Length, tones.Count);
    }

    [Fact]
    public void MeOffersAnInviteBesideTheIdWhichIsntOne()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        shell.Navigate(Destination.Me);
        MeViewModel me = Assert.IsType<MeViewModel>(shell.Page);
        Assert.Equal("bb1me", me.Identity);
        Assert.Empty(rig.Daemon.RequestsTo<CreateInviteRequest>("CreateInvite")); // Nothing is made until it's asked for.

        me.InviteFriendCommand.Execute(null);
        InviteViewModel invite = Assert.IsType<InviteViewModel>(shell.Detail);
        Assert.Single(rig.Daemon.RequestsTo<CreateInviteRequest>("CreateInvite"));
        Assert.StartsWith("bitbook:invite", invite.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWhatsNewBarOpensTheComposer()
    {
        TestRig rig = LayoutTests.Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        Assert.IsType<TimelineViewModel>(shell.Page).ComposeCommand.Execute(null);
        Assert.IsType<ComposeViewModel>(shell.Detail);
    }

    [Theory]
    [InlineData("system", PlatformThemeVariant.Dark, ColorContrastPreference.NoPreference, "Dark")]
    [InlineData("system", PlatformThemeVariant.Light, ColorContrastPreference.NoPreference, "Light")]
    [InlineData("light", PlatformThemeVariant.Dark, ColorContrastPreference.NoPreference, "Light")]
    [InlineData("dark", PlatformThemeVariant.Light, ColorContrastPreference.NoPreference, "Dark")]
    [InlineData("dark", PlatformThemeVariant.Light, ColorContrastPreference.High, "HighContrastDark")]
    [InlineData("system", PlatformThemeVariant.Light, ColorContrastPreference.High, "HighContrastLight")]
    [InlineData("nonsense", PlatformThemeVariant.Dark, ColorContrastPreference.NoPreference, "Dark")]
    public void TheThemeFollowsTheSettingAndTheSystem(string setting, PlatformThemeVariant os, ColorContrastPreference contrast, string expected)
    {
        Assert.Equal(expected, ThemeChoice.Variant(setting, os, contrast).Key.ToString());
    }

    [Fact]
    public void TheThemeSettingIsReadWhenRunningAndWhenItChanges()
    {
        TestRig rig = LayoutTests.Populated();
        string theme = "dark";
        rig.Daemon.On<GetSettingsRequest>("GetSettings", _ => new SettingsResponse { Settings = { new Setting { Key = "ui.theme", Shared = true, Value = new SettingValue { Text = theme }, Rule = "one of \"system\", \"light\", \"dark\"" } } });
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        Assert.Equal("system", shell.ThemeSetting);
        rig.Connection.Set(DaemonState.Running);
        Assert.Equal("dark", shell.ThemeSetting);

        theme = "light";
        rig.Connection.Raise(new DaemonEvent { Settings = new SettingsChanged { Keys = { "ui.theme" } } });
        Assert.Equal("light", shell.ThemeSetting);

        SettingItem item = new(new Setting { Key = "ui.theme", Value = new SettingValue { Text = "light" }, Rule = "one of \"system\", \"light\", \"dark\"" });
        Assert.Equal(["system", "light", "dark"], item.Choices);
        Assert.True(item.IsChoice);
        Assert.False(item.IsText);
        Assert.Equal("Appearance · Theme", item.Label);
        Assert.Equal("Network · mDNS trusted", new SettingItem(new Setting { Key = "network.mdns_trusted", Value = new SettingValue { List = new StringList() }, Rule = "up to 1024" }).Label);
        Assert.Equal("Media · Max attachment MB", new SettingItem(new Setting { Key = "media.max_attachment_mb", Value = new SettingValue { Integer = 1 }, Rule = "an integer" }).Label);
    }
}
