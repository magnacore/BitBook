// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BitBook.App.Services;
using BitBook.App.ViewModels;
using BitBook.App.Views;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>
/// The layout harness (TODO 4.3d, 4.12): every key screen rendered at a phone, a tablet and a desktop width, checked for
/// the right navigation and panes, and saved as a picture under the test output (<c>layouts/</c>) for a person to look at.
/// </summary>
public sealed class LayoutTests
{
    /// <summary>The three widths: phone (compact), tablet (medium), desktop (large).</summary>
    public static TheoryData<int, SizeClass> Widths => new() { { 400, SizeClass.Compact }, { 720, SizeClass.Medium }, { 1280, SizeClass.Large } };

    [Theory]
    [MemberData(nameof(Widths))]
    public Task EveryDestinationRendersAtEveryWidth(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = Open(width, DaemonState.Running);
            Assert.Equal(size, shell.SizeClass);
            Assert.Equal(size != SizeClass.Compact, shell.ShowRail);
            foreach ((Destination destination, Type view) in new[]
            {
                (Destination.Timeline, typeof(TimelineView)), (Destination.Chats, typeof(ChatsView)),
                (Destination.Friends, typeof(FriendsView)), (Destination.Me, typeof(MeView)),
            })
            {
                shell.Navigate(destination);
                Capture(window, $"{destination}-{width}");
                Assert.Contains(window.GetVisualDescendants(), v => v.GetType() == view && v.IsVisible);
            }

            window.Close();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task ARowsSecondaryActionsWaitInItsMoreMenuAndWork()
    {
        return HeadlessUi.RunAsync(async () =>
        {
            // Unfriending lives in a friend's More menu (DESIGN.md §5.1); its items reach the page's commands from the popup.
            (ShellViewModel shell, Window window, TestRig rig) = OpenRig(1280, DaemonState.Running);
            shell.Navigate(Destination.Friends);
            HeadlessUi.Settle();
            Button more = window.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == Localization.Strings.MoreActions);
            MenuFlyout menu = Assert.IsType<MenuFlyout>(more.Flyout);
            menu.ShowAt(more);
            HeadlessUi.Settle();
            Capture(window, "Friends-MoreMenu-1280");
            MenuItem unfriend = menu.Items.OfType<MenuItem>().First(i => Equals(i.Header, Localization.Strings.Unfriend));
            Assert.NotNull(unfriend.Command);
            Assert.True(unfriend.Command.CanExecute(unfriend.CommandParameter));
            unfriend.Command.Execute(unfriend.CommandParameter);
            await Task.Delay(50);
            HeadlessUi.Settle();
            Assert.Equal("bb1anna", Assert.Single(rig.Daemon.RequestsTo<FriendActionRequest>("RemoveFriend")).Identity);
            menu.Hide();
            window.Close();
        });
    }

    [Theory]
    [InlineData(400)]
    [InlineData(1280)]
    public Task EveryDestinationRendersInTheDarkScheme(int width)
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = Open(width, DaemonState.Running);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            foreach (Destination destination in new[] { Destination.Timeline, Destination.Chats, Destination.Friends, Destination.Me })
            {
                shell.Navigate(destination);
                Capture(window, $"Dark-{destination}-{width}");
            }

            shell.Navigate(Destination.Timeline);
            shell.ShowSync();
            Capture(window, $"Dark-Sync-{width}");
            window.Close();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public Task DetailsSitBesideTheListOnlyWhenThereIsRoom(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = Open(width, DaemonState.Running);
            shell.Compose();
            Capture(window, $"Compose-{width}");
            bool twoPanes = size >= SizeClass.Expanded;
            Assert.Equal(twoPanes, shell.ShowDetailPane);
            Assert.Equal(!twoPanes, shell.ShowDetailOverlay);
            Assert.Contains(window.GetVisualDescendants(), v => v is ComposeView { IsEffectivelyVisible: true });
            if (twoPanes)
            {
                Assert.Contains(window.GetVisualDescendants(), v => v is TimelineView { IsEffectivelyVisible: true });
            }

            shell.ShowSync();
            Capture(window, $"Sync-{width}");
            Assert.Contains(window.GetVisualDescendants(), v => v is SyncView { IsEffectivelyVisible: true });

            shell.Navigate(Destination.Me);
            Assert.False(shell.HasDetail);
            window.Close();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public Task EveryDetailScreenRendersAtEveryWidth(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window, TestRig rig) = OpenRig(width, DaemonState.Running);
            InlineUiThread ui = new();
            PageViewModel[] details =
            [
                new PostDetailViewModel(rig.Services, ui, shell, "bb1anna", "01JC0000000000000000000000"),
                new ConversationViewModel(rig.Services, ui, "bb1anna", "Anna Example"),
                new InviteViewModel(rig.Services, ui),
                new AddFriendViewModel(rig.Services, ui, shell),
                new AudiencesViewModel(rig.Services, ui),
                new DevicesViewModel(rig.Services, ui, shell) { AfterRestore = true },
                new SettingsViewModel(rig.Services, ui, shell),
            ];
            foreach (PageViewModel detail in details)
            {
                shell.ShowDetail(detail);
                string name = detail.GetType().Name.Replace("ViewModel", string.Empty, StringComparison.Ordinal);
                Capture(window, $"{name}-{width}");
                Assert.Contains(window.GetVisualDescendants(), v => v.GetType().Name == $"{name}View" && v.IsEffectivelyVisible);
                Assert.Equal(size >= SizeClass.Expanded, shell.ShowDetailPane);
            }

            window.Close();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public Task GateScreensRenderAtEveryWidth(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(() =>
        {
            foreach ((DaemonState state, Type view) in new[]
            {
                (DaemonState.NoIdentity, typeof(OnboardingView)), (DaemonState.Locked, typeof(UnlockView)),
                (DaemonState.MovedOrCopied, typeof(MoveOrCopyView)), (DaemonState.DuplicateDevice, typeof(MoveOrCopyView)),
            })
            {
                (ShellViewModel shell, Window window) = Open(width, state);
                Assert.Equal(size, shell.SizeClass);
                Assert.True(shell.IsGate);
                Capture(window, $"{state}-{width}");
                Assert.Contains(window.GetVisualDescendants(), v => v.GetType() == view && v.IsEffectivelyVisible);
                if (shell.Gate is OnboardingViewModel onboarding)
                {
                    // Every step of the onboarding, each the only one shown.
                    onboarding.RecoveryPhrase = "abandon ability able about above absent absorb abstract absurd abuse access accident account accuse achieve acid acoustic acquire across act action actor actress actual";
                    onboarding.PairingUri = "bitbook:pair?d=example";
                    onboarding.FirstInviteUri = "bitbook:invite?v=1&i=bb1me&c=abc";
                    foreach (OnboardingStep step in Enum.GetValues<OnboardingStep>())
                    {
                        onboarding.Step = step;
                        Capture(window, $"Onboarding-{step}-{width}");
                        StackPanel steps = Assert.IsType<StackPanel>(window.GetVisualDescendants().OfType<OnboardingView>().Single().Content);
                        Assert.Single(steps.Children.OfType<StackPanel>(), p => p.IsVisible);
                    }
                }

                window.Close();
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task TheLayoutFollowsAResize()
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = Open(1280, DaemonState.Running);
            Assert.Equal(SizeClass.Large, shell.SizeClass);
            window.Width = 500;
            HeadlessUi.Settle();
            Assert.Equal(SizeClass.Compact, shell.SizeClass);
            window.Width = 900;
            HeadlessUi.Settle();
            Assert.Equal(SizeClass.Expanded, shell.SizeClass);
            window.Close();
            return Task.CompletedTask;
        });
    }

    /// <summary>A shell over a daemon with some friends, posts and settings, shown in a window of <paramref name="width"/>.</summary>
    internal static (ShellViewModel Shell, Window Window) Open(int width, DaemonState state)
    {
        (ShellViewModel shell, Window window, _) = OpenRig(width, state);
        return (shell, window);
    }

    /// <summary>As <see cref="Open"/>, with the rig for building more pages on the same daemon.</summary>
    internal static (ShellViewModel Shell, Window Window, TestRig Rig) OpenRig(int width, DaemonState state, IMediaEngine? media = null)
    {
        TestRig rig = Populated(media);
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        Window window = new() { Width = width, Height = 800, Content = new ShellView { DataContext = shell } };
        window.Show();
        rig.Connection.Set(state);
        HeadlessUi.Settle();
        return (shell, window, rig);
    }

    /// <summary>A rig whose daemon has a little of everything to show.</summary>
    internal static TestRig Populated(IMediaEngine? media = null)
    {
        TestRig rig = new(media, new FakeSignIn());
        rig.Daemon
            .On<TimelineRequest>("Timeline", _ => new TimelineResponse
            {
                Posts =
                {
                    new TimelinePost { FeedOwner = "bb1anna", Feed = "main", Author = "bb1anna", AuthorName = "Anna Example", Id = "01JC0000000000000000000000", Body = "Back from the lake. The water was freezing!", Comments = 2, Reactions = 3 },
                    new TimelinePost
                    {
                        FeedOwner = "bb1me", Feed = "aud-close", Author = "bb1me", AuthorName = "Me", Id = "01JC0000000000000000000001", Body = "Only for close friends.",
                        Attachments = 1, AttachmentList = { new AttachmentInfo { Path = "media/2026/11/01JC0000000000000000000001/lake.mp4", Mime = "video/mp4", Size = 12_000_000, State = MediaState.Missing } },
                    },
                },
            })
            .On<ListFriendsRequest>("ListFriends", _ => new FriendList
            {
                Friends = { new Friend { Identity = "bb1anna", Name = "Anna Example", LastSynced = "2026-11-05T10:00:00Z" }, new Friend { Identity = "bb1ben", Name = "Ben", LastSynced = string.Empty } },
                PendingIn = { new ReceivedFriendRequest { Identity = "bb1cara", Name = "Cara", Code = "123 456" } },
            })
            .On<GetProfileRequest>("GetProfile", r => new Profile { Identity = r.Identity, Name = r.Identity == "bb1me" ? "Me Myself" : string.Empty, Bio = "Hello." })
            .On<ListAudiencesRequest>("ListAudiences", _ => new AudienceList { Audiences = { new AudienceInfo { Name = "main" }, new AudienceInfo { Name = "aud-close", Members = { "bb1anna" } } } })
            .On<GetRecordRequest>("GetRecord", r => new TimelinePost { FeedOwner = r.Author, Feed = "main", Author = r.Author, AuthorName = "Anna Example", Id = r.Id, Body = "Back from the lake. The water was freezing!", Comments = 1, Reactions = 2 })
            .On<CommentsRequest>("Comments", _ => new CommentsResponse
            {
                Comments = { new PostComment { Author = "bb1ben", AuthorName = "Ben", Id = "01JC0000000000000000000009", Body = "Brr! Next time I'm coming." } },
                Reactions = { new PostReaction { Reaction = "❤", Count = 2 }, new PostReaction { Reaction = "👍", Count = 1, Own = true } },
            })
            .On<ChatRequest>("Chat", _ => new ChatResponse
            {
                Messages =
                {
                    new ChatMessage { Author = "bb1me", Id = "01JC0000000000000000000008", Body = "See you at six?", AttachmentList = { new AttachmentInfo { Path = "media/2026/11/01JC0000000000000000000008/map.png", Mime = "image/png", Size = 80_000, State = MediaState.Missing } } },
                    new ChatMessage { Author = "bb1anna", Id = "01JC0000000000000000000007", Body = "Coffee tomorrow?" },
                },
            })
            .On<CreateInviteRequest>("CreateInvite", _ => new InviteInfo { Uri = "bitbook:invite?v=1&i=bb1anna&c=abc", Expires = "2026-11-05T12:15:00Z" })
            .On<ListDevicesRequest>("ListDevices", _ => new DeviceListResponse
            {
                Devices =
                {
                    new DeviceInfo { Name = "Laptop", Endpoint = "bbe1laptop", Primary = true, ThisDevice = true, Role = DeviceRole.Full },
                    new DeviceInfo { Name = "Old phone", Endpoint = "bbe1phone", Role = DeviceRole.Full, LastSeen = "2026-10-01T09:00:00Z" },
                    new DeviceInfo { Name = "Home server", Endpoint = "bbe1node", Role = DeviceRole.Node, LastSeen = "2026-11-05T09:00:00Z" },
                },
            })
            .On<GetStatusRequest>("GetStatus", _ => new Status { State = DaemonState.Running, Identity = "bb1me", DiskFreeBytes = 1_500_000_000, DiskLow = true })
            .On<GetSettingsRequest>("GetSettings", _ => new SettingsResponse
            {
                Settings =
                {
                    new Setting { Key = "retention.months", Value = new SettingValue { Integer = 24 }, Rule = "months, 0 = keep everything", Live = true },
                    new Setting { Key = "network.relays", Value = new SettingValue { List = new StringList { Items = { "https://relay.example.org" } } }, Rule = "https URLs", Shared = true },
                },
            });
        return rig;
    }

    /// <summary>Captures what <paramref name="window"/> shows now into <c>layouts/</c>, after the accessibility check.</summary>
    internal static void CaptureFrame(Window window, string name) => Capture(window, name);

    private static void Capture(Window window, string name)
    {
        HeadlessUi.Settle();
        Accessibility.AssertNamed(window, name);
        string folder = Path.Combine(AppContext.BaseDirectory, "layouts");
        Directory.CreateDirectory(folder);
        using WriteableBitmap? frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        // Written aside and renamed into place, so parallel runs of this suite (stress runs) never share a half-written file.
        string partial = Path.Combine(folder, $"{name}.{Guid.NewGuid():N}.tmp");
        frame.Save(partial, PngBitmapEncoderOptions.Default);
        File.Move(partial, Path.Combine(folder, $"{name}.png"), overwrite: true);
    }
}
