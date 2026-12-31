// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Runtime.InteropServices;
using BitBook.App.Services;

namespace BitBook.Media.Mpv;

/// <summary>
/// One libmpv player (TODO 4.6b). Every call is queued with <c>mpv_command_async</c>, and what it does comes back from
/// observed properties on its own event thread: a synchronous mpv call waits for mpv's core thread, and on the UI or
/// render thread that cut playback to about 20 fps in V13. A file loads paused (no autoplay, DESIGN.md §7). The handle
/// is destroyed only once no video surface renders it (<see cref="AttachRenderer"/>).
/// </summary>
internal sealed class MpvPlayer : IMediaPlayer
{
    private const ulong TimePos = 1;
    private const ulong Duration = 2;
    private const ulong Paused = 3;
    private const ulong EofReached = 4;
    private const ulong Height = 5;
    private const ulong Fps = 6;

    /// <summary>
    /// The file and nothing else (TODO 5.26). mpv recognizes playlists, edit lists and cue sheets by what's in them, so a
    /// friend's "video.mp4" could name a web address and playing it would show a stranger the user's IP address. Only
    /// FFmpeg's demuxer reads files, it may open local files only, nothing a file refers to is opened, and nothing that
    /// lies beside it (subtitles, sound, covers) either.
    /// </summary>
    private static readonly (string Name, string Value)[] OnlyTheFile =
    [
        ("demuxer", "lavf"),
        ("demuxer-lavf-o", "protocol_whitelist=file"),
        ("access-references", "no"),
        ("autoload-files", "no"),
        ("sub-auto", "no"),
        ("audio-file-auto", "no"),
        ("cover-art-auto", "no"),
    ];

    /// <summary>The graphics card decodes where mpv knows it to work well.</summary>
    private const string HardwareDecoding = "auto-safe";

    /// <summary>The ways of decoding on Linux whose frames stay on the graphics card; where none works, the processor decodes.</summary>
    private const string WithoutCopying = "vaapi,nvdec";

    private readonly Lock _gate = new();
    private readonly Thread _events;
    private IntPtr _handle;
    private int _renderers;
    private bool _disposed;
    private volatile bool _stopping;
    private double _position;
    private double _duration;
    private bool _paused = true;
    private bool _ended;
    private string? _error;
    private long _height;
    private double _fps;
    private bool _fast;

    /// <summary>Creates the player; <paramref name="headless"/> renders and plays nothing (tests).</summary>
    public MpvPlayer(bool headless)
    {
        if (!MpvNative.IsLoaded)
        {
            throw new InvalidOperationException("libmpv isn't available.");
        }

        _handle = MpvNative.mpv_create();
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("mpv_create failed.");
        }

        Set("config", "no");
        Set("terminal", "no");
        Set("input-default-bindings", "no");
        Set("keep-open", "yes");
        Set("idle", "yes");
        Set("pause", "yes");
        Set("hwdec", HardwareDecoding);
        foreach ((string name, string value) in OnlyTheFile)
        {
            Set(name, value);
        }

        Set("vo", headless ? "null" : "libmpv");
        if (headless)
        {
            Set("ao", "null");
        }

        int initialized = MpvNative.mpv_initialize(_handle);
        if (initialized < 0)
        {
            MpvNative.mpv_terminate_destroy(_handle);
            throw new InvalidOperationException($"mpv_initialize: {MpvNative.ErrorText(initialized)}");
        }

        foreach ((ulong id, string name, int format) in new[]
        {
            (TimePos, "time-pos", MpvNative.FormatDouble), (Duration, "duration", MpvNative.FormatDouble),
            (Paused, "pause", MpvNative.FormatFlag), (EofReached, "eof-reached", MpvNative.FormatFlag),
            (Height, "height", MpvNative.FormatInt64), (Fps, "container-fps", MpvNative.FormatDouble),
        })
        {
            if (MpvNative.Observe(_handle, id, name, format) is int observed and < 0)
            {
                MpvNative.mpv_terminate_destroy(_handle);
                throw new InvalidOperationException($"mpv observe {name}: {MpvNative.ErrorText(observed)}");
            }
        }

        // The size is known then, and no decoder is made yet.
        if (MpvNative.AddHook(_handle, "on_preloaded") is int hooked and < 0)
        {
            MpvNative.mpv_terminate_destroy(_handle);
            throw new InvalidOperationException($"mpv hook: {MpvNative.ErrorText(hooked)}");
        }

        _events = new Thread(EventLoop) { IsBackground = true, Name = "mpv events" };
        _events.Start();
    }

    /// <inheritdoc />
    public event EventHandler<MediaStatus>? StatusChanged;

    /// <summary>The mpv handle, for a render context (only while a surface is attached).</summary>
    internal IntPtr Handle => _handle;

    /// <inheritdoc />
    public void Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _ended = false;
        Command("loadfile", path, "replace");
    }

    /// <inheritdoc />
    public void Play() => Command("set", "pause", "no");

    /// <inheritdoc />
    public void Pause() => Command("set", "pause", "yes");

    /// <inheritdoc />
    public void Seek(TimeSpan position) => Command("seek", position.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute");

    /// <inheritdoc />
    public void SetVolume(double volume) => Command("set", "volume", Math.Clamp(volume, 0, 100).ToString("0", CultureInfo.InvariantCulture));

    /// <inheritdoc />
    public void SetMuted(bool muted) => Command("set", "mute", muted ? "yes" : "no");

    /// <summary>A surface starts rendering this player.</summary>
    internal void AttachRenderer()
    {
        lock (_gate)
        {
            _renderers++;
        }
    }

    /// <summary>A surface freed its render context: the handle may go now, if the player was disposed.</summary>
    internal void DetachRenderer()
    {
        bool destroy;
        lock (_gate)
        {
            _renderers--;
            destroy = _disposed && _renderers == 0;
        }

        if (destroy)
        {
            Destroy();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        bool destroy;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            destroy = _renderers == 0;
        }

        Command("stop");
        if (destroy)
        {
            Destroy();
        }

        return ValueTask.CompletedTask;
    }

    private void Destroy()
    {
        IntPtr handle;
        lock (_gate)
        {
            handle = _handle;
            _handle = IntPtr.Zero;
        }

        if (handle != IntPtr.Zero)
        {
            // libmpv mustn't be called on a handle while it's destroyed: the event loop stops (woken from its wait) first.
            _stopping = true;
            MpvNative.mpv_wakeup(handle);
            _events.Join();
            MpvNative.mpv_terminate_destroy(handle);
        }
    }

    private void Set(string name, string value)
    {
        int result = MpvNative.SetOption(_handle, name, value);
        if (result < 0)
        {
            throw new InvalidOperationException($"mpv option {name}: {MpvNative.ErrorText(result)}");
        }
    }

    private void Command(params string[] args)
    {
        lock (_gate)
        {
            if (_handle != IntPtr.Zero)
            {
                MpvNative.CommandAsync(_handle, args);
            }
        }
    }

    private void EventLoop()
    {
        IntPtr handle = _handle;
        while (!_stopping)
        {
            MpvNative.Event e = Marshal.PtrToStructure<MpvNative.Event>(MpvNative.mpv_wait_event(handle, -1));
            if (_stopping)
            {
                return;
            }

            switch (e.EventId)
            {
                case MpvNative.EventShutdown:
                    return;
                case MpvNative.EventPropertyChange when e.Data != IntPtr.Zero:
                    Changed(Marshal.PtrToStructure<MpvNative.EventProperty>(e.Data), e.ReplyUserdata);
                    break;
                case MpvNative.EventIdEndFile when e.Data != IntPtr.Zero:
                    MpvNative.EventEndFile end = Marshal.PtrToStructure<MpvNative.EventEndFile>(e.Data);
                    if (end.Reason == MpvNative.EndFileReasonError)
                    {
                        _error = MpvNative.ErrorText(end.Error);
                        Report();
                    }

                    break;
                case MpvNative.EventHook when e.Data != IntPtr.Zero:
                    ChooseDecoding(handle);
                    _ = MpvNative.mpv_hook_continue(handle, Marshal.PtrToStructure<MpvNative.EventHookData>(e.Data).Id);
                    break;
                case MpvNative.EventFileLoaded:
                    _error = null;
                    Report();
                    break;
                default:
                    break;
            }
        }
    }

    private void Changed(MpvNative.EventProperty property, ulong id)
    {
        if (property.Data == IntPtr.Zero)
        {
            // Unavailable now (no file, or not known yet).
            if (id == TimePos)
            {
                _position = 0;
            }

            return;
        }

        switch (id)
        {
            case TimePos when property.Format == MpvNative.FormatDouble:
                _position = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(property.Data));
                break;
            case Duration when property.Format == MpvNative.FormatDouble:
                _duration = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(property.Data));
                break;
            case Paused when property.Format == MpvNative.FormatFlag:
                _paused = Marshal.ReadInt32(property.Data) != 0;
                break;
            case EofReached when property.Format == MpvNative.FormatFlag:
                _ended = Marshal.ReadInt32(property.Data) != 0;
                break;
            case Height when property.Format == MpvNative.FormatInt64:
                _height = Marshal.ReadInt64(property.Data);
                Adapt();
                return;
            case Fps when property.Format == MpvNative.FormatDouble:
                _fps = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(property.Data));
                Adapt();
                return;
            default:
                return;
        }

        Report();
    }

    /// <summary>
    /// The render profile for this video (V13): mpv's default scaler saturates integrated GPUs at 4K, and at 1440p above
    /// 30 fps, so those switch to <c>profile=fast</c> (once; smaller video keeps the better scaling).
    /// </summary>
    internal static bool NeedsFastProfile(long height, double fps) => height >= 2160 || (height >= 1440 && fps > 30);

    /// <summary>
    /// How to decode a video of this size (mpv's <c>hwdec</c>). On Linux, Avalonia draws with GLX, so mpv can't hand the
    /// card's frames straight to it; copying them back got 10 to 48 of 4K's 60 frames a second, where the processor alone
    /// keeps up (V13). Large video is therefore offered only what doesn't copy.
    /// </summary>
    internal static string DecodingFor(long height, double fps, bool linux)
    {
        return linux && NeedsFastProfile(height, fps) ? WithoutCopying : HardwareDecoding;
    }

    /// <summary>
    /// Chooses the decoding for the file being opened, before its decoder is made. Changing it later loses the picture
    /// until the next key frame, if no frame was shown yet. mpv waits meanwhile, so it answers at once.
    /// </summary>
    private static void ChooseDecoding(IntPtr handle)
    {
        long height = 0;
        double fps = 0;
        long tracks = MpvNative.ReadInt64Now(handle, "track-list/count") ?? 0;
        for (long i = 0; i < tracks; i++)
        {
            height = Math.Max(height, MpvNative.ReadInt64Now(handle, $"track-list/{i}/demux-h") ?? 0);
            fps = Math.Max(fps, MpvNative.ReadDoubleNow(handle, $"track-list/{i}/demux-fps") ?? 0);
        }

        _ = MpvNative.SetPropertyNow(handle, "hwdec", DecodingFor(height, fps, OperatingSystem.IsLinux()));
    }

    private void Adapt()
    {
        if (!_fast && NeedsFastProfile(_height, _fps))
        {
            _fast = true;
            Command("apply-profile", "fast");
        }
    }

    private void Report()
    {
        StatusChanged?.Invoke(this, new MediaStatus(
            TimeSpan.FromSeconds(Math.Max(0, _position)), TimeSpan.FromSeconds(Math.Max(0, _duration)), !_paused && !_ended, _ended, _error));
    }
}
