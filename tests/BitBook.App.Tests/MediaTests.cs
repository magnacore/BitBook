// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using BitBook.App.ViewModels;
using BitBook.App.Views;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>The in-app media (TODO 4.6a, DESIGN.md §7): the player, one at a time, the mini player, the picture viewer.</summary>
public sealed class MediaTests
{
    [Fact]
    public Task NothingPlaysUntilAskedAndThenTheEnginesPlayerTakesOver()
    {
        // Avalonia objects (a video surface) belong to the headless UI thread: made elsewhere, they claim the dispatcher.
        return HeadlessUi.RunAsync(() =>
        {
            (TestRig rig, FakeMediaEngine engine) = Rig();
            AttachmentViewModel video = Ready(rig, "media/2026/11/x/lake.mp4", "video/mp4");
            MediaViewModel media = Assert.IsType<MediaViewModel>(video.Media);
            Assert.True(video.ShowPlayer);
            Assert.False(video.ShowFileRow);
            Assert.Empty(engine.Players);
            Assert.False(media.IsStarted);

            media.PlayPause();
            FakePlayer player = Assert.Single(engine.Players);
            Assert.Equal([$"Open {video.LocalPath}", "Volume 100", "Muted False", "Play"], player.Calls);
            Assert.True(media.IsPlaying);
            Assert.NotNull(media.Surface);
            Assert.Same(media, rig.Services.MediaHub.NowPlaying);

            media.PlayPause();
            Assert.False(media.IsPlaying);
            Assert.Equal("Pause", player.Calls[^1]);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task OnlyOnePlaysAtATime()
    {
        // Avalonia objects (a video surface) belong to the headless UI thread: made elsewhere, they claim the dispatcher.
        return HeadlessUi.RunAsync(() =>
        {
            (TestRig rig, FakeMediaEngine engine) = Rig();
            MediaViewModel first = Ready(rig, "media/a.mp4", "video/mp4").Media!;
            MediaViewModel second = Ready(rig, "media/b.mp3", "audio/mpeg").Media!;
            first.Play();
            second.Play();
            Assert.Equal("Pause", engine.Players[0].Calls[^1]);
            Assert.False(first.IsPlaying);
            Assert.True(second.IsPlaying);
            Assert.Same(second, rig.Services.MediaHub.NowPlaying);
            Assert.True(second.IsAudio);
            Assert.Null(second.Surface);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task StatusSeekingVolumeMuteAndTheEnd()
    {
        // Avalonia objects (a video surface) belong to the headless UI thread: made elsewhere, they claim the dispatcher.
        return HeadlessUi.RunAsync(() =>
        {
            (TestRig rig, FakeMediaEngine engine) = Rig();
            MediaViewModel media = Ready(rig, "media/a.mp4", "video/mp4").Media!;
            media.Play();
            FakePlayer player = engine.Players[0];

            media.SkipForward();
            Assert.Equal("Seek 5", player.Calls[^1]);
            Assert.Equal("0:05 / 1:00", media.TimeText);

            // The slider follows the position without seeking; moving it seeks.
            int calls = player.Calls.Count;
            media.Scrub = 30;
            Assert.Equal("Seek 30", player.Calls[^1]);
            Assert.Equal(calls + 1, player.Calls.Count);
            media.SkipBack();
            Assert.Equal(25, media.Position);
            media.SeekTo(500);
            Assert.Equal(60, media.Position);

            media.ToggleMute();
            Assert.Equal("Muted True", player.Calls[^1]);
            media.Volume = 40;
            Assert.Equal("Volume 40", player.Calls[^1]);

            player.End();
            Assert.True(media.IsEnded);
            media.Play();
            Assert.Equal(["Seek 0", "Play"], player.Calls[^2..]);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task FullscreenMovesThePictureAndEscapeComesBack()
    {
        // Avalonia objects (a video surface) belong to the headless UI thread: made elsewhere, they claim the dispatcher.
        return HeadlessUi.RunAsync(() =>
        {
            (TestRig rig, _) = Rig();
            ShellViewModel shell = new(rig.Services, new InlineUiThread());
            MediaViewModel media = Ready(rig, "media/a.mp4", "video/mp4").Media!;
            media.Play();
            Control surface = media.Surface!;
            Assert.Same(surface, media.InlineSurface);

            media.ToggleFullscreen();
            Assert.Same(media, shell.Media.Fullscreen);
            Assert.Null(media.InlineSurface);
            Assert.Same(surface, media.FullscreenSurface);

            shell.CloseDetail();
            Assert.Null(shell.Media.Fullscreen);
            Assert.Same(surface, media.InlineSurface);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TheMiniPlayerShowsWhatPlaysOffScreenUntilClosed()
    {
        (TestRig rig, FakeMediaEngine engine) = Rig();
        MediaHub hub = rig.Services.MediaHub;
        MediaViewModel media = Ready(rig, "media/a.mp3", "audio/mpeg").Media!;
        media.IsOnScreen = true;
        media.Play();
        Assert.False(hub.ShowMiniPlayer);
        media.IsOnScreen = false;
        Assert.True(hub.ShowMiniPlayer);

        await media.CloseAsync();
        Assert.False(hub.ShowMiniPlayer);
        Assert.Null(hub.NowPlaying);
        Assert.True(engine.Players[0].Disposed);
    }

    [Fact]
    public async Task PicturesOpenInTheViewerAndOtherFilesWithTheSystem()
    {
        (TestRig rig, FakeMediaEngine engine) = Rig();
        ShellViewModel shell = new(rig.Services, new InlineUiThread());
        AttachmentViewModel photo = Ready(rig, "media/lake.jpg", "image/jpeg");
        Assert.True(photo.ShowPicture);
        await photo.OpenAsync();
        ImageViewerViewModel image = Assert.IsType<ImageViewerViewModel>(shell.Image);
        Assert.Equal("lake.jpg", image.Title);
        image.ZoomIn();
        image.ZoomIn();
        Assert.Equal("156%", image.ZoomText);
        image.ZoomOut();
        image.Fit();
        image.ZoomOut();
        Assert.Equal(1, image.Zoom);
        shell.CloseDetail();
        Assert.Null(shell.Image);

        AttachmentViewModel document = Ready(rig, "media/notes.pdf", "application/pdf");
        Assert.True(document.ShowFileRow);
        await document.OpenAsync();
        Assert.Equal([document.LocalPath], rig.Platform.Opened);

        // Without an engine, video opens with the system too.
        engine.IsAvailable = false;
        AttachmentViewModel video = Ready(rig, "media/b.mp4", "video/mp4");
        Assert.Null(video.Media);
        await video.OpenAsync();
        Assert.Equal(video.LocalPath, rig.Platform.Opened[^1]);
    }

    [Theory]
    [InlineData("media/holiday.pdf.exe", "application/pdf")]
    [InlineData("media/holiday.EXE", "image/jpeg")]
    [InlineData("media/setup.msi", "application/octet-stream")]
    [InlineData("media/run.sh", "text/plain")]
    [InlineData("media/app.AppImage", "application/octet-stream")]
    [InlineData("media/link.desktop", "text/plain")]
    [InlineData("media/page.html", "text/html")]
    [InlineData("media/drawing.svg", "image/svg+xml")]
    [InlineData("media/letter.docm", "application/msword")]
    [InlineData("media/noextension", "video/mp4")]
    public async Task WhatCouldBeAProgramIsNeverOpenedOnlyShownInItsFolder(string path, string claimed)
    {
        TestRig rig = new();
        AttachmentViewModel file = new(rig.Services, new InlineUiThread(), "bb1anna", "main", new AttachmentInfo { Path = path, Mime = claimed, Size = 1000, State = MediaState.Present })
        {
            LocalPath = Path.Combine(rig.Platform.Folder, path),
        };
        Assert.True(file.ShowFileRow);
        Assert.False(file.CanOpen);
        Assert.True(file.CanOnlyShow);
        await file.OpenAsync();
        Assert.Empty(rig.Platform.Opened);
        Assert.Equal([file.LocalPath], rig.Platform.Revealed);
    }

    [Theory]
    [MemberData(nameof(LayoutTests.Widths), MemberType = typeof(LayoutTests))]
    public Task PlayersAndThePictureRenderAtEveryWidth(int width, SizeClass size)
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window, TestRig rig) = LayoutTests.OpenRig(width, DaemonState.Running, new FakeMediaEngine());
            Assert.Equal(size, shell.SizeClass);
            AttachmentViewModel video = Ready(rig, "media/2026/11/x/lake.mp4", "video/mp4");
            AttachmentViewModel audio = Ready(rig, "media/2026/11/x/song.mp3", "audio/mpeg");
            AttachmentViewModel document = Ready(rig, "media/2026/11/x/minutes.pdf", "application/pdf");
            AttachmentViewModel program = Ready(rig, "media/2026/11/x/setup.exe", "application/octet-stream");
            StackPanel panel = new() { Children = { new AttachmentBlock { DataContext = video }, new AttachmentBlock { DataContext = audio }, new AttachmentBlock { DataContext = document }, new AttachmentBlock { DataContext = program } } };
            window.Content = panel;
            HeadlessUi.Settle();
            LayoutTests.CaptureFrame(window, $"Media-idle-{width}");

            // Space on the focused player plays it.
            MediaPlayerView player = window.GetVisualDescendants().OfType<MediaPlayerView>().First();
            player.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessUi.Settle();
            Assert.True(video.Media!.IsPlaying);
            LayoutTests.CaptureFrame(window, $"Media-playing-{width}");
            window.Close();

            (ShellViewModel shell2, Window full, TestRig rig2) = LayoutTests.OpenRig(width, DaemonState.Running, new FakeMediaEngine());
            AttachmentViewModel clip = Ready(rig2, "media/clip.mp4", "video/mp4");
            clip.Media!.Play();
            clip.Media.ToggleFullscreen();
            LayoutTests.CaptureFrame(full, $"Media-fullscreen-{width}");
            Assert.Contains(full.GetVisualDescendants(), v => v is Border { Name: "FakeVideo", IsEffectivelyVisible: true });
            clip.Media.ToggleFullscreen();
            shell2.Image = new ImageViewerViewModel(Path.Combine(AppContext.BaseDirectory, "none.jpg"), "lake.jpg");
            LayoutTests.CaptureFrame(full, $"Picture-{width}");
            Assert.Contains(full.GetVisualDescendants(), v => v is ImageViewerView { IsEffectivelyVisible: true });
            full.Close();
            return Task.CompletedTask;
        });
    }

    private static (TestRig Rig, FakeMediaEngine Engine) Rig()
    {
        FakeMediaEngine engine = new();
        return (new TestRig(engine), engine);
    }

    private static AttachmentViewModel Ready(TestRig rig, string path, string mime)
    {
        AttachmentViewModel a = new(rig.Services, new InlineUiThread(), "bb1anna", "main", new AttachmentInfo { Path = path, Mime = mime, Size = 1000, State = MediaState.Present });
        a.LocalPath = mime.StartsWith("image/", StringComparison.Ordinal) ? Path.Combine(AppContext.BaseDirectory, "pictures", "plain.jpg") : Path.Combine(rig.Platform.Folder, path);
        return a;
    }
}
