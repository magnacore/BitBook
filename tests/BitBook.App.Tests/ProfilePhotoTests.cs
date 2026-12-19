// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using BitBook.App.ViewModels;
using BitBook.App.Views;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>
/// Profile photos in the app (TODO 5.18): one avatar per person, showing their photo once it's in the folder and
/// following their profile, and Me's buttons to add, change and remove one's own.
/// </summary>
public sealed class ProfilePhotoTests : IDisposable
{
    /// <summary>A 16×16 PNG, teal above and orange below, so a render shows the picture really drawn.</summary>
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAHElEQVR4nGNgyMwmDY1qoImGFz02JKFRDTTRAAATh0IQwceeGwAAAABJRU5ErkJggg==");

    private static readonly string[] Owners = ["bb1me", "bb1anna"];

    private const string Avatar = "media/2026/12/01JC0000000000000000000000/avatar.webp";

    private readonly string _folder = System.IO.Path.Combine(AppContext.BaseDirectory, "photos", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void AnAvatarShowsThePhotoItsProfileNamesOnceItsHereAndFollowsChanges()
    {
        TestRig rig = new();
        rig.Platform.Folder = _folder;
        string named = string.Empty;
        rig.Daemon.On<GetProfileRequest>("GetProfile", r => new Profile { Identity = r.Identity, Name = "Anna Example", Avatar = named });
        rig.Connection.Set(DaemonState.Running);

        // No photo: the initials, and one avatar for every place that shows Anna.
        AvatarViewModel anna = rig.Services.Avatars.For("bb1anna", "Anna");
        Assert.Same(anna, rig.Services.Avatars.For("bb1anna", string.Empty));
        Assert.False(anna.HasPicture);
        Assert.Equal("AE", anna.Initials);

        // Named, but the file isn't here yet: still the initials.
        named = Avatar;
        Updated(rig, "bb1anna");
        Assert.False(anna.HasPicture);

        // It arrived: the photo. Another feed changing doesn't matter.
        string local = FolderPaths.FileInFeed(_folder, "bb1me", "bb1anna", "main", Avatar);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(local)!);
        File.WriteAllBytes(local, Png);
        rig.Services.Avatars.OnEvent(new DaemonEvent { FeedUpdated = new FeedUpdated { Owner = "bb1anna", Feed = "aud-close" } });
        Assert.False(anna.HasPicture);
        Updated(rig, "bb1anna");
        Assert.Equal(local, anna.PicturePath);

        // Removed from the profile: the initials again.
        named = string.Empty;
        Updated(rig, "bb1anna");
        Assert.False(anna.HasPicture);
    }

    [Fact]
    public async Task MeAddsChangesAndRemovesThePhotoThroughTheDaemon()
    {
        TestRig rig = LayoutTests.Populated();
        rig.Daemon.On<SetProfileRequest>("SetProfile", _ => new SetProfileResponse());
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        rig.Connection.Set(DaemonState.Running);
        shell.Navigate(Destination.Me);
        MeViewModel me = Assert.IsType<MeViewModel>(shell.Page);
        Assert.Same(rig.Services.Avatars.For("bb1me", string.Empty), me.Avatar);

        // A picture chosen: sent with the profile as it is; cancelling the picker sends nothing.
        rig.Platform.Picked.Add("/home/me/Pictures/me.jpg");
        await me.ChangePhotoAsync();
        SetProfileRequest added = Assert.Single(rig.Daemon.RequestsTo<SetProfileRequest>("SetProfile"));
        Assert.Equal(("Me Myself", "Hello.", "/home/me/Pictures/me.jpg", false), (added.Name, added.Bio, added.AvatarFile, added.RemoveAvatar));
        rig.Platform.Picked.Clear();
        await me.ChangePhotoAsync();
        Assert.Single(rig.Daemon.RequestsTo<SetProfileRequest>("SetProfile"));

        await me.RemovePhotoAsync();
        SetProfileRequest removed = rig.Daemon.RequestsTo<SetProfileRequest>("SetProfile")[^1];
        Assert.Equal((string.Empty, true), (removed.AvatarFile, removed.RemoveAvatar));
    }

    [Fact]
    public Task PhotosShowInACircleOnMeAndOnPosts()
    {
        return HeadlessUi.RunAsync(() =>
        {
            TestRig rig = LayoutTests.Populated();
            rig.Platform.Folder = _folder;
            rig.Daemon.On<GetProfileRequest>("GetProfile", r => new Profile { Identity = r.Identity, Name = r.Identity == "bb1me" ? "Me Myself" : "Anna Example", Bio = "Hello.", Avatar = Avatar });
            foreach (string owner in Owners)
            {
                string local = FolderPaths.FileInFeed(_folder, "bb1me", owner, "main", Avatar);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(local)!);
                File.WriteAllBytes(local, Png);
            }

            ShellViewModel shell = new(rig.Services, new InlineUiThread());
            Window window = new() { Width = 1280, Height = 800, Content = new ShellView { DataContext = shell } };
            window.Show();
            rig.Connection.Set(DaemonState.Running);
            HeadlessUi.Settle();
            LayoutTests.CaptureFrame(window, "Photo-Timeline-1280");
            Assert.Contains(window.GetVisualDescendants().OfType<AvatarView>(), a => a.GetVisualDescendants().OfType<Ellipse>().Any(e => e.IsEffectivelyVisible));

            shell.Navigate(Destination.Me);
            HeadlessUi.Settle();
            LayoutTests.CaptureFrame(window, "Photo-Me-1280");
            AvatarView mine = window.GetVisualDescendants().OfType<AvatarView>().Single(a => a.IsEffectivelyVisible && a.Classes.Contains("AvatarLarge"));
            Assert.True(mine.GetVisualDescendants().OfType<Ellipse>().Single().IsEffectivelyVisible);
            window.Close();
            return Task.CompletedTask;
        });
    }

    private static void Updated(TestRig rig, string owner) =>
        rig.Services.Avatars.OnEvent(new DaemonEvent { FeedUpdated = new FeedUpdated { Owner = owner, Feed = "main" } });
}
