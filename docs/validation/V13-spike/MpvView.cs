// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike: libmpv render API drawing into Avalonia's own OpenGL surface (composited, so overlays work).
using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;

namespace V13Spike;

internal sealed unsafe class MpvView : OpenGlControlBase, IPlayerView
{
    private readonly string _file;
    private readonly Metrics _metrics;
    private readonly string _hwdec;
    private IntPtr _mpv;
    private IntPtr _render;
    private GlInterface? _gl;
    private Mpv.GetProcAddressFn? _getProc;   // kept alive: native code holds the pointer
    private Mpv.UpdateFn? _onUpdate;          // kept alive: native code holds the pointer
    private IntPtr _initParams, _apiType, _fbo, _flip, _block;
    private int _pendingUpdate;
    private string? _glRenderer;

    public MpvView(string file, Metrics metrics, string hwdec)
    {
        _file = file;
        _metrics = metrics;
        _hwdec = hwdec;
    }

    public string Engine => "mpv";

    protected override void OnOpenGlInit(GlInterface gl)
    {
        try { Init(gl); }
        catch (Exception e) { Console.Error.WriteLine("[mpv] init failed: " + e); }
    }

    private void Init(GlInterface gl)
    {
        _gl = gl;
        Console.Error.WriteLine("[mpv] OnOpenGlInit");
        IntPtr getString = gl.GetProcAddress("glGetString");
        if (getString != IntPtr.Zero) _glRenderer = Marshal.PtrToStringUTF8(((delegate* unmanaged<int, IntPtr>)getString)(0x1F01));
        _mpv = Mpv.mpv_create();
        if (_mpv == IntPtr.Zero) throw new InvalidOperationException("mpv_create failed");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "vo", "libmpv"), "vo");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "hwdec", _hwdec), "hwdec");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "keep-open", "yes"), "keep-open");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "terminal", Environment.GetEnvironmentVariable("V13_MPV_LOG") == "1" ? "yes" : "no"), "terminal");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "config", "no"), "config");
        if (Environment.GetEnvironmentVariable("V13_MPV_LOG") == "1") Mpv.Check(Mpv.mpv_set_option_string(_mpv, "msg-level", "all=warn,vd=v,vo=v,hwdec=v"), "msg-level");
        Mpv.Check(Mpv.mpv_set_option_string(_mpv, "volume", "0"), "volume");   // muted, the audio clock still runs
        foreach (string kv in (Environment.GetEnvironmentVariable("V13_MPV_OPTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = kv.Split('=', 2);
            Mpv.Check(Mpv.mpv_set_option_string(_mpv, parts[0], parts[1]), parts[0]);
        }
        Mpv.Check(Mpv.mpv_initialize(_mpv), "initialize");

        _getProc = (_, name) => gl.GetProcAddress(Marshal.PtrToStringUTF8(name)!);
        Mpv.OpenGlInitParams init = new() { GetProcAddress = Marshal.GetFunctionPointerForDelegate(_getProc), Ctx = IntPtr.Zero };
        _initParams = Marshal.AllocHGlobal(Marshal.SizeOf<Mpv.OpenGlInitParams>());
        Marshal.StructureToPtr(init, _initParams, false);
        _apiType = Marshal.StringToCoTaskMemUTF8("opengl");
        Mpv.RenderParam[] create =
        {
            new() { Type = Mpv.RenderParamApiType, Data = _apiType },
            new() { Type = Mpv.RenderParamOpenGlInitParams, Data = _initParams },
            new() { Type = Environment.GetEnvironmentVariable("V13_X11DISPLAY") == "1" ? Mpv.RenderParamX11Display : Mpv.RenderParamInvalid,
                    Data = Environment.GetEnvironmentVariable("V13_X11DISPLAY") == "1" ? X11.XOpenDisplay(IntPtr.Zero) : IntPtr.Zero },
            new() { Type = Mpv.RenderParamInvalid, Data = IntPtr.Zero },
        };
        Mpv.Check(Mpv.mpv_render_context_create(out _render, _mpv, create), "render_context_create");

        _fbo = Marshal.AllocHGlobal(Marshal.SizeOf<Mpv.OpenGlFbo>());
        _flip = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(_flip, 1);
        _block = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(_block, 0);   // never block Avalonia's render loop waiting for the frame's target time

        // Called on an mpv thread: never call mpv from here, just schedule a render.
        _onUpdate = _ =>
        {
            System.Threading.Interlocked.Exchange(ref _pendingUpdate, 1);
            System.Threading.Interlocked.Increment(ref _posts);
            Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
        };
        Mpv.mpv_render_context_set_update_callback(_render, _onUpdate, IntPtr.Zero);
        Mpv.Command(_mpv, "loadfile", _file);
        StartPoller();
        Console.Error.WriteLine($"[mpv] loadfile issued, renderer={_glRenderer}");
    }

    private int _renders;
    private readonly bool _continuous = Environment.GetEnvironmentVariable("V13_CONT") == "1";
    private bool _paused;
    private long _updateFrames, _renderCalls, _offUi, _posts;
    private double _renderMs;
    private int _uiThread = System.Environment.CurrentManagedThreadId;
    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_renders++ < 3) Console.Error.WriteLine($"[mpv] render fb={fb} size={Bounds.Width}x{Bounds.Height}");
        if (_render == IntPtr.Zero) return;
        ulong flags = Mpv.mpv_render_context_update(_render);
        double scale = Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        Mpv.OpenGlFbo fbo = new()
        {
            Fbo = fb,
            W = (int)(Bounds.Width * scale),
            H = (int)(Bounds.Height * scale),
            InternalFormat = 0,
        };
        Marshal.StructureToPtr(fbo, _fbo, false);
        Mpv.RenderParam[] p =
        {
            new() { Type = Mpv.RenderParamOpenGlFbo, Data = _fbo },
            new() { Type = Mpv.RenderParamFlipY, Data = _flip },
            new() { Type = Mpv.RenderParamBlockForTargetTime, Data = _block },
            new() { Type = Mpv.RenderParamInvalid, Data = IntPtr.Zero },
        };
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        Mpv.mpv_render_context_render(_render, p);
        _renderMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _renderCalls++;
        if (System.Environment.CurrentManagedThreadId != _uiThread) _offUi++;
        if ((flags & Mpv.RenderUpdateFrame) != 0)
        {
            _updateFrames++;
            _metrics.FramePresented();
        }
        Mpv.mpv_render_context_report_swap(_render);
        // Continuous mode: while playing, render on every vsync and let mpv pace frames to it.
        if (_continuous && !_paused) RequestNextFrameRendering();
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _stop = true;
        _poller?.Join();
        if (_render != IntPtr.Zero)
        {
            Mpv.mpv_render_context_set_update_callback(_render, null, IntPtr.Zero);
            Mpv.mpv_render_context_free(_render);
            _render = IntPtr.Zero;
        }
        if (_mpv != IntPtr.Zero) { Mpv.mpv_terminate_destroy(_mpv); _mpv = IntPtr.Zero; }
        foreach (IntPtr ptr in new[] { _initParams, _fbo, _flip, _block }) if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        if (_apiType != IntPtr.Zero) Marshal.FreeCoTaskMem(_apiType);
    }

    // All property reads happen on this background thread: mpv_get_property waits for mpv's core
    // thread, so calling it from the UI (render) thread stalls rendering (V13 finding).
    private volatile bool _stop, _frozen;
    private double _pos, _dur;
    private long _frameAtWarm = -1, _frameNow = -1;
    private System.Threading.Thread? _poller;

    private void StartPoller()
    {
        _poller = new System.Threading.Thread(() =>
        {
            while (!_stop)
            {
                IntPtr h = _mpv;
                if (h != IntPtr.Zero)
                {
                    if (Mpv.GetDouble(h, "avsync") is double a) _metrics.AvSync(a);
                    _pos = Mpv.GetDouble(h, "time-pos") ?? 0;
                    _dur = Mpv.GetDouble(h, "duration") ?? 0;
                    long f = Mpv.GetLong(h, "estimated-frame-number") ?? -1;
                    double now = _metrics.Clock.Elapsed.TotalMilliseconds;
                    if (_frameAtWarm < 0 && now >= _metrics.WarmupMs) _frameAtWarm = f;
                    if (!_frozen) _frameNow = f;
                }
                System.Threading.Thread.Sleep(100);
            }
        }) { IsBackground = true };
        _poller.Start();
    }

    public void SampleEngine() { }

    public double Position => _pos;
    public double Duration => _dur;

    public void TogglePause()
    {
        if (_mpv == IntPtr.Zero) return;
        Mpv.Command(_mpv, "cycle", "pause");
        _paused = !_paused;
        if (!_paused) RequestNextFrameRendering();
    }

    public void Seek(double seconds)
    {
        if (_mpv != IntPtr.Zero) Mpv.Command(_mpv, "seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");
    }

    public void FinalStats()
    {
        if (_mpv == IntPtr.Zero) return;
        _frozen = true;
        _metrics.Extra["engine_frames_advanced"] = _frameNow - _frameAtWarm;
        _metrics.Extra["hwdec_current"] = Mpv.GetString(_mpv, "hwdec-current");
        _metrics.Extra["frame_drop_count"] = Mpv.GetLong(_mpv, "frame-drop-count");
        _metrics.Extra["decoder_frame_drop_count"] = Mpv.GetLong(_mpv, "decoder-frame-drop-count");
        _metrics.Extra["vo_delayed_frame_count"] = Mpv.GetLong(_mpv, "vo-delayed-frame-count");
        _metrics.Extra["mistimed_frame_count"] = Mpv.GetLong(_mpv, "mistimed-frame-count");
        _metrics.Extra["video_codec"] = Mpv.GetString(_mpv, "video-codec");
        _metrics.Extra["engine_version"] = Mpv.GetString(_mpv, "mpv-version");
        _metrics.Extra["gl_renderer"] = _glRenderer;
        _metrics.Extra["update_frame_flags"] = _updateFrames;
        _metrics.Extra["render_calls"] = _renderCalls;
        _metrics.Extra["render_calls_off_ui_thread"] = _offUi;
        _metrics.Extra["update_callbacks"] = _posts;
        _metrics.Extra["avg_render_ms"] = System.Math.Round(_renderMs / System.Math.Max(1, _renderCalls), 2);
    }
}
