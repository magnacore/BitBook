// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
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
        TestRig rig = Populated();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        Window window = new() { Width = width, Height = 800, Content = new ShellView { DataContext = shell } };
        window.Show();
        rig.Connection.Set(state);
        HeadlessUi.Settle();
        return (shell, window);
    }

    /// <summary>A rig whose daemon has a little of everything to show.</summary>
    internal static TestRig Populated()
    {
        TestRig rig = new();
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
            .On<GetProfileRequest>("GetProfile", r => new Profile { Identity = r.Identity, Name = "Me Myself", Bio = "Hello." })
            .On<ListAudiencesRequest>("ListAudiences", _ => new AudienceList { Audiences = { new AudienceInfo { Name = "main" }, new AudienceInfo { Name = "aud-close", Members = { "bb1anna" } } } })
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

    private static void Capture(Window window, string name)
    {
        HeadlessUi.Settle();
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
