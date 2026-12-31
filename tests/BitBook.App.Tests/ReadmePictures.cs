// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.Styling;
using BitBook.App.ViewModels;
using BitBook.App.Views;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>
/// The README's screenshots (TODO 5.17): a few screens with friendlier sample people and recent times, rendered headless
/// into the test output's <c>layouts/</c> as <c>Readme-*.png</c>. <c>docs/images/update-screenshots.sh</c> copies them
/// into <c>docs/images/screenshots/</c>, so the pictures follow the UI whenever it changes.
/// </summary>
public sealed class ReadmePictures
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public Task TheReadmeScreensRender()
    {
        return HeadlessUi.RunAsync(() =>
        {
            InlineUiThread ui = new();
            // The headless renderer has no emoji font, so no screen with reactions on it.
            Shoot(1280, ThemeVariant.Light, "Readme-timeline-desktop", (shell, rig) => shell.ShowDetail(new ConversationViewModel(rig.Services, ui, "bb1anna", "Anna Example")));
            Shoot(1280, ThemeVariant.Dark, "Readme-friends-desktop-dark", (shell, _) => shell.Navigate(Destination.Friends));
            Shoot(400, ThemeVariant.Light, "Readme-timeline-phone", (_, _) => { });
            Shoot(400, ThemeVariant.Dark, "Readme-welcome-phone-dark", (_, _) => { }, DaemonState.NoIdentity);
            return Task.CompletedTask;
        });
    }

    /// <summary>Opens the app at <paramref name="width"/> × 800 in <paramref name="theme"/> and <paramref name="state"/>, does <paramref name="show"/>, and captures it.</summary>
    private static void Shoot(int width, ThemeVariant theme, string name, Action<ShellViewModel, TestRig> show, DaemonState state = DaemonState.Running)
    {
        TestRig rig = Showcase();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        Window window = new() { Width = width, Height = 800, RequestedThemeVariant = theme, Content = new ShellView { DataContext = shell } };
        window.Show();
        rig.Connection.Set(state);
        HeadlessUi.Settle();
        show(shell, rig);
        LayoutTests.CaptureFrame(window, name);
        window.Close();
    }

    /// <summary>The layout tests' daemon, with sample people a visitor can relate to and times from just now.</summary>
    private static TestRig Showcase()
    {
        TestRig rig = LayoutTests.Populated();
        const string Lake = "Back from the lake. The water was freezing, but the light at sunset made up for it.";
        rig.Daemon
            .On<GetStatusRequest>("GetStatus", _ => new Status { State = DaemonState.Running, Identity = "bb1me", DiskFreeBytes = 120_000_000_000 })
            .On<TimelineRequest>("Timeline", _ => new TimelineResponse
            {
                Posts =
                {
                    new TimelinePost { FeedOwner = "bb1carla", Feed = "main", Author = "bb1carla", AuthorName = "Cara Lindqvist", Id = Id(TimeSpan.FromMinutes(12), 0), Body = "First loaf from the new oven. Slightly lopsided, entirely delicious.", Reactions = 4 },
                    new TimelinePost { FeedOwner = "bb1anna", Feed = "main", Author = "bb1anna", AuthorName = "Anna Example", Id = Id(TimeSpan.FromHours(2), 1), Body = Lake, Comments = 2, Reactions = 3 },
                    new TimelinePost { FeedOwner = "bb1ben", Feed = "main", Author = "bb1ben", AuthorName = "Ben Okafor", Id = Id(TimeSpan.FromHours(5), 2), Body = "Anyone up for a walk along the river on Saturday morning? I'll bring coffee.", Comments = 1 },
                },
            })
            .On<GetRecordRequest>("GetRecord", r => new TimelinePost { FeedOwner = r.Author, Feed = "main", Author = r.Author, AuthorName = "Anna Example", Id = r.Id, Body = Lake, Comments = 2, Reactions = 3 })
            .On<CommentsRequest>("Comments", _ => new CommentsResponse
            {
                Comments =
                {
                    new PostComment { Author = "bb1ben", AuthorName = "Ben Okafor", Id = Id(TimeSpan.FromHours(1), 3), Body = "Brr! Next time I'm coming." },
                    new PostComment { Author = "bb1carla", AuthorName = "Cara Lindqvist", Id = Id(TimeSpan.FromMinutes(40), 4), Body = "That sunset is unreal." },
                },
                Reactions = { new PostReaction { Reaction = "❤", Count = 3 } },
            })
            .On<ListFriendsRequest>("ListFriends", _ => new FriendList
            {
                Friends =
                {
                    new Friend { Identity = "bb1anna", Name = "Anna Example", LastSynced = Now.AddMinutes(-2).ToString("O") },
                    new Friend { Identity = "bb1ben", Name = "Ben Okafor", LastSynced = Now.AddHours(-1).ToString("O") },
                    new Friend { Identity = "bb1carla", Name = "Cara Lindqvist", LastSynced = Now.AddMinutes(-12).ToString("O") },
                },
                PendingIn = { new ReceivedFriendRequest { Identity = "bb1dana", Name = "Dana", Code = "482 913" } },
            })
            .On<ChatRequest>("Chat", _ => new ChatResponse
            {
                Messages =
                {
                    new ChatMessage { Author = "bb1anna", Id = Id(TimeSpan.FromMinutes(30), 5), Body = "Perfect, thanks." },
                    new ChatMessage { Author = "bb1me", Id = Id(TimeSpan.FromMinutes(34), 6), Body = "Yes! See you at eight." },
                    new ChatMessage { Author = "bb1anna", Id = Id(TimeSpan.FromMinutes(38), 7), Body = "Coffee tomorrow? The new place by the station opens at eight." },
                },
            });
        return rig;
    }

    /// <summary>A record id (a ULID) written <paramref name="ago"/>; <paramref name="n"/> keeps ids apart.</summary>
    private static string Id(TimeSpan ago, int n)
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        long ms = (Now - ago).ToUnixTimeMilliseconds();
        char[] time = new char[10];
        for (int i = 9; i >= 0; i--)
        {
            time[i] = Alphabet[(int)(ms % 32)];
            ms /= 32;
        }

        return new string(time) + n.ToString("D16", System.Globalization.CultureInfo.InvariantCulture);
    }
}
