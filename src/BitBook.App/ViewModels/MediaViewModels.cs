// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using Avalonia.Controls;
using BitBook.App.Localization;
using BitBook.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BitBook.App.ViewModels;

/// <summary>
/// The app's media state (DESIGN.md §7, TODO 4.6a): **one player at a time** (starting one pauses the other), the mini
/// player for one that's left the screen, and requests to show a picture or go fullscreen, which the shell follows.
/// </summary>
public sealed partial class MediaHub : ObservableObject
{
    /// <summary>What plays (or played last and is still loaded).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMiniPlayer))]
    public partial MediaViewModel? NowPlaying { get; private set; }

    /// <summary>The player shown fullscreen, if any.</summary>
    [ObservableProperty]
    public partial MediaViewModel? Fullscreen { get; private set; }

    /// <summary>Whether the mini player shows: something is loaded and its own place isn't on screen.</summary>
    public bool ShowMiniPlayer => NowPlaying is { IsOnScreen: false, IsClosed: false };

    /// <summary>A picture to show in the viewer.</summary>
    public event EventHandler<ImageViewerViewModel>? ImageRequested;

    /// <summary>A player starts: any other pauses.</summary>
    public void Starting(MediaViewModel player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (NowPlaying is { } other && other != player)
        {
            other.Pause();
            other.PropertyChanged -= Follow;
        }

        if (NowPlaying != player)
        {
            NowPlaying = player;
            player.PropertyChanged += Follow;
        }
    }

    /// <summary>A player was closed: the mini player goes.</summary>
    public void Closed(MediaViewModel player)
    {
        if (NowPlaying == player)
        {
            player.PropertyChanged -= Follow;
            NowPlaying = null;
        }

        if (Fullscreen == player)
        {
            Fullscreen = null;
        }
    }

    /// <summary>Shows a player fullscreen, or (null) leaves fullscreen.</summary>
    public void SetFullscreen(MediaViewModel? player)
    {
        Fullscreen = player;
    }

    /// <summary>Asks the shell to show a picture.</summary>
    public void ShowImage(ImageViewerViewModel image)
    {
        ImageRequested?.Invoke(this, image);
    }

    private void Follow(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaViewModel.IsOnScreen) or nameof(MediaViewModel.IsClosed))
        {
            OnPropertyChanged(nameof(ShowMiniPlayer));
        }
    }
}

/// <summary>
/// One video or audio attachment in the app's player (DESIGN.md §7): **nothing plays until asked** (the engine's
/// player is made at the first Play), Material controls over the picture, seeking, volume, mute and fullscreen, and
/// the keyboard (space, arrows, M, F). Status comes from the engine's thread and is applied on the UI thread.
/// </summary>
public sealed partial class MediaViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly TimeSpan Skip = TimeSpan.FromSeconds(5);
    private readonly IMediaEngine _engine;
    private readonly MediaHub _hub;
    private readonly IUiThread _ui;
    private IMediaPlayer? _player;
    private bool _following;

    /// <summary>Creates the player for a downloaded file.</summary>
    public MediaViewModel(IMediaEngine engine, MediaHub hub, IUiThread ui, string path, string title, bool isVideo)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        LocalPath = path;
        Title = title;
        IsVideo = isVideo;
    }

    /// <summary>The file.</summary>
    public string LocalPath { get; }

    /// <summary>Its name, as the mini player shows it.</summary>
    public string Title { get; }

    /// <summary>A video (a picture with controls over it), or audio (the audio bar).</summary>
    public bool IsVideo { get; }

    /// <summary>Whether it's audio.</summary>
    public bool IsAudio => !IsVideo;

    /// <summary>Whether it was ever started (before that, only a play button shows).</summary>
    [ObservableProperty]
    public partial bool IsStarted { get; private set; }

    /// <summary>Whether it plays.</summary>
    [ObservableProperty]
    public partial bool IsPlaying { get; private set; }

    /// <summary>Whether it reached the end.</summary>
    [ObservableProperty]
    public partial bool IsEnded { get; private set; }

    /// <summary>Where it is, in seconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimeText))]
    public partial double Position { get; private set; }

    /// <summary>How long it is, in seconds (0 until known).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimeText), nameof(SliderMaximum))]
    public partial double Duration { get; private set; }

    /// <summary>The slider's end: the length once known (a slider ending at 0 would show its thumb at the end).</summary>
    public double SliderMaximum => Duration > 0 ? Duration : 1;

    /// <summary>The slider's value: follows the position, and seeks when the user moves it.</summary>
    [ObservableProperty]
    public partial double Scrub { get; set; }

    /// <summary>The volume, 0 to 100.</summary>
    [ObservableProperty]
    public partial double Volume { get; set; } = 100;

    /// <summary>Whether it's muted.</summary>
    [ObservableProperty]
    public partial bool Muted { get; set; }

    /// <summary>Why it can't play, if it can't.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>The picture, once a video started (the engine's control).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InlineSurface), nameof(FullscreenSurface))]
    public partial Control? Surface { get; private set; }

    /// <summary>Whether it's shown fullscreen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InlineSurface), nameof(FullscreenSurface))]
    public partial bool IsFullscreen { get; private set; }

    /// <summary>The picture where it sits in the post (none while fullscreen: a control has one place).</summary>
    public Control? InlineSurface => IsFullscreen ? null : Surface;

    /// <summary>The picture in the fullscreen view.</summary>
    public Control? FullscreenSurface => IsFullscreen ? Surface : null;

    /// <summary>Whether its own place (the post or message) is on screen; set by the view.</summary>
    [ObservableProperty]
    public partial bool IsOnScreen { get; set; }

    /// <summary>Whether it was closed (stopped and unloaded).</summary>
    [ObservableProperty]
    public partial bool IsClosed { get; private set; }

    /// <summary>"1:05 / 3:20".</summary>
    public string TimeText => $"{Clock(Position)} / {Clock(Duration)}";

    /// <summary>Plays or pauses (space).</summary>
    [RelayCommand]
    public void PlayPause()
    {
        if (IsPlaying)
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    /// <summary>Plays: makes the engine's player the first time, and pauses any other.</summary>
    public void Play()
    {
        _hub.Starting(this);
        if (_player is null)
        {
            _player = _engine.CreatePlayer();
            _player.StatusChanged += OnStatus;
            _player.Open(LocalPath);
            _player.SetVolume(Volume);
            _player.SetMuted(Muted);
            if (IsVideo)
            {
                Surface = _engine.CreateVideoSurface(_player);
            }
        }

        if (IsEnded)
        {
            _player.Seek(TimeSpan.Zero);
        }

        IsStarted = true;
        IsClosed = false;
        _player.Play();
    }

    /// <summary>Pauses.</summary>
    public void Pause()
    {
        _player?.Pause();
    }

    /// <summary>Back 5 seconds (←).</summary>
    [RelayCommand]
    public void SkipBack() => SeekTo(Position - Skip.TotalSeconds);

    /// <summary>On 5 seconds (→).</summary>
    [RelayCommand]
    public void SkipForward() => SeekTo(Position + Skip.TotalSeconds);

    /// <summary>Mutes or unmutes (M).</summary>
    [RelayCommand]
    public void ToggleMute() => Muted = !Muted;

    /// <summary>Into or out of fullscreen (F; Escape leaves it).</summary>
    [RelayCommand]
    public void ToggleFullscreen()
    {
        if (!IsVideo)
        {
            return;
        }

        IsFullscreen = !IsFullscreen;
        _hub.SetFullscreen(IsFullscreen ? this : null);
    }

    /// <summary>Stops and unloads (the mini player's close).</summary>
    [RelayCommand]
    public async Task CloseAsync()
    {
        await DisposeAsync().ConfigureAwait(true);
    }

    /// <summary>Jumps to <paramref name="seconds"/> (kept within the media).</summary>
    public void SeekTo(double seconds)
    {
        double target = Math.Clamp(seconds, 0, Duration > 0 ? Duration : double.MaxValue);
        _player?.Seek(TimeSpan.FromSeconds(target));
        SetPosition(target);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        IMediaPlayer? player = _player;
        _player = null;
        IsPlaying = false;
        IsStarted = false;
        IsClosed = true;
        if (IsFullscreen)
        {
            IsFullscreen = false;
        }

        Surface = null;
        _hub.Closed(this);
        if (player is not null)
        {
            player.StatusChanged -= OnStatus;
            await player.DisposeAsync().ConfigureAwait(true);
        }
    }

    partial void OnScrubChanged(double value)
    {
        if (!_following && Math.Abs(value - Position) > 0.5)
        {
            SeekTo(value);
        }
    }

    partial void OnVolumeChanged(double value) => _player?.SetVolume(Math.Clamp(value, 0, 100));

    partial void OnMutedChanged(bool value) => _player?.SetMuted(value);

    private void OnStatus(object? sender, MediaStatus status)
    {
        _ui.Post(() =>
        {
            if (sender != _player)
            {
                return;
            }

            Duration = status.Duration.TotalSeconds;
            SetPosition(status.Position.TotalSeconds);
            IsPlaying = status.Playing;
            IsEnded = status.Ended;
            Error = status.Error ?? string.Empty;
        });
    }

    private void SetPosition(double seconds)
    {
        _following = true;
        Position = seconds;
        Scrub = seconds;
        _following = false;
    }

    private static string Clock(double seconds)
    {
        TimeSpan t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>A picture shown on its own (DESIGN.md §7.2): fit to the screen, zoom in and out, close.</summary>
/// <param name="path">The file.</param>
/// <param name="title">Its name.</param>
public sealed partial class ImageViewerViewModel(string path, string title) : ObservableObject
{
    private const double Step = 1.25;

    /// <summary>The file.</summary>
    public string LocalPath { get; } = path;

    /// <summary>Its name.</summary>
    public string Title { get; } = title;

    /// <summary>The zoom: 1 fits the screen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomText))]
    public partial double Zoom { get; private set; } = 1;

    /// <summary>"150%".</summary>
    public string ZoomText => Loc.Format(Strings.ZoomPercent, Math.Round(Zoom * 100));

    /// <summary>Zooms in (+).</summary>
    [RelayCommand]
    public void ZoomIn() => Zoom = Math.Min(8, Zoom * Step);

    /// <summary>Zooms out (−).</summary>
    [RelayCommand]
    public void ZoomOut() => Zoom = Math.Max(1, Zoom / Step);

    /// <summary>Back to fitting the screen (0).</summary>
    [RelayCommand]
    public void Fit() => Zoom = 1;
}
