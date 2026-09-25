// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike: LibVLC 3 frame callbacks (vmem, RV32) copied into an Avalonia WriteableBitmap.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace V13Spike;

internal sealed unsafe class VlcView : Decorator, IPlayerView
{
    private const int Buffers = 3;
    private readonly Metrics _metrics;
    private readonly int _w, _h, _pitch;
    private readonly IntPtr[] _buf = new IntPtr[Buffers];
    private readonly object _gate = new();
    private readonly FrameImage _image;
    private readonly WriteableBitmap _bitmap;
    private readonly IntPtr _vlc, _media, _player;
    private readonly Vlc.LockCb _lock;       // kept alive: native code holds the pointers
    private readonly Vlc.UnlockCb _unlock;
    private readonly Vlc.DisplayCb _display;
    private int _writing = -1, _latest = -1, _reading = -1, _next;
    private long _latestTicks;
    private int _uiPosted;

    public VlcView(string file, Metrics metrics, int width, int height, string logFile, bool hw)
    {
        _metrics = metrics;
        _w = width; _h = height; _pitch = width * 4;
        for (int i = 0; i < Buffers; i++) _buf[i] = (IntPtr)NativeMemory.AlignedAlloc((nuint)(_pitch * _h), 64);
        _image = new FrameImage(metrics);
        _bitmap = new WriteableBitmap(new PixelSize(_w, _h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _image.Source = _bitmap;
        Child = _image;

        string[] args =
        {
            "--no-video-title-show", "--no-osd", "--gain=0", "--no-snapshot-preview", "--quiet",
            "--file-logging", "--logfile=" + logFile, "--log-verbose=2",
            hw ? "--avcodec-hw=any" : "--avcodec-hw=none",
        };
        _vlc = Vlc.libvlc_new(args.Length, args);
        if (_vlc == IntPtr.Zero) throw new InvalidOperationException("libvlc_new failed");
        _media = Vlc.libvlc_media_new_path(_vlc, file);
        _player = Vlc.libvlc_media_player_new_from_media(_media);
        _lock = OnLock;
        _unlock = (_, _, _) => { };
        _display = OnDisplay;
        Vlc.libvlc_video_set_callbacks(_player, _lock, _unlock, _display, IntPtr.Zero);
        Vlc.libvlc_video_set_format(_player, "RV32", (uint)_w, (uint)_h, (uint)_pitch);
        Vlc.libvlc_media_player_play(_player);
    }

    public string Engine => "vlc";

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        int idx;
        lock (_gate)
        {
            idx = _next;
            if (idx == _reading || idx == _latest) idx = (idx + 1) % Buffers;
            if (idx == _reading || idx == _latest) idx = (idx + 1) % Buffers;
            _next = (idx + 1) % Buffers;
            _writing = idx;
        }
        *(IntPtr*)planes = _buf[idx];
        return (IntPtr)idx;
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        lock (_gate)
        {
            _latest = (int)picture;
            _writing = -1;
            _latestTicks = Stopwatch.GetTimestamp();
        }
        if (System.Threading.Interlocked.Exchange(ref _uiPosted, 1) == 0)
            Dispatcher.UIThread.Post(CopyToBitmap, DispatcherPriority.Render);
    }

    private void CopyToBitmap()
    {
        System.Threading.Interlocked.Exchange(ref _uiPosted, 0);
        int idx;
        long ticks;
        lock (_gate)
        {
            if (_latest < 0) return;
            idx = _latest; ticks = _latestTicks;
            _latest = -1; _reading = idx;
        }
        using (ILockedFramebuffer fb = _bitmap.Lock())
        {
            if (fb.RowBytes == _pitch)
                Buffer.MemoryCopy((void*)_buf[idx], (void*)fb.Address, (long)_pitch * _h, (long)_pitch * _h);
            else
                for (int y = 0; y < _h; y++)
                    Buffer.MemoryCopy((byte*)_buf[idx] + y * _pitch, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, _pitch);
        }
        lock (_gate) _reading = -1;
        _image.NewFrame = true;
        _image.InvalidateVisual();
        _metrics.ExtraLatency(Stopwatch.GetElapsedTime(ticks).TotalMilliseconds);
    }

    public void SampleEngine() { }

    /// <summary>Draws the bitmap and counts a frame when Avalonia renders a new one (vsync-aligned, like mpv's render).</summary>
    private sealed class FrameImage : Control
    {
        private readonly Metrics _m;
        public volatile bool NewFrame;
        public WriteableBitmap? Source;
        public FrameImage(Metrics m) => _m = m;
        public override void Render(Avalonia.Media.DrawingContext context)
        {
            if (Source is null) return;
            context.DrawImage(Source, new Rect(Source.Size), new Rect(Bounds.Size));
            if (NewFrame) { NewFrame = false; _m.FramePresented(); }
        }
    }

    public double Position => Vlc.libvlc_media_player_get_time(_player) / 1000.0;
    public double Duration => Vlc.libvlc_media_player_get_length(_player) / 1000.0;
    public void TogglePause() => Vlc.libvlc_media_player_pause(_player);
    public void Seek(double seconds) => Vlc.libvlc_media_player_set_time(_player, (long)(seconds * 1000));

    public void FinalStats()
    {
        if (Vlc.libvlc_media_get_stats(_media, out Vlc.MediaStats s) != 0)
        {
            _metrics.Extra["decoded_video"] = s.DecodedVideo;
            _metrics.Extra["displayed_pictures"] = s.DisplayedPictures;
            _metrics.Extra["lost_pictures"] = s.LostPictures;
            _metrics.Extra["lost_abuffers"] = s.LostAbuffers;
        }
        _metrics.Extra["engine_version"] = Marshal.PtrToStringUTF8(Vlc.libvlc_get_version());
        _metrics.Extra["output_size"] = $"{_w}x{_h}";
    }

    public void Shutdown()
    {
        Vlc.libvlc_media_player_stop(_player);
        Vlc.libvlc_media_player_release(_player);
        Vlc.libvlc_media_release(_media);
        Vlc.libvlc_release(_vlc);
        for (int i = 0; i < Buffers; i++) NativeMemory.AlignedFree((void*)_buf[i]);
    }
}
