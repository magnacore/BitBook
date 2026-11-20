// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;

namespace BitBook.Media.Mpv;

/// <summary>
/// A player's picture, drawn by libmpv's render API into Avalonia's own OpenGL surface, so BitBook's controls compose
/// over it (V13, the <c>bitbook-media</c> skill): the render context is made when the GL context is current, mpv's
/// update callback only asks for the next frame, rendering never blocks for a frame's target time, and the context is
/// freed before the player may destroy its handle.
/// </summary>
internal sealed class MpvVideoSurface : OpenGlControlBase
{
    private readonly MpvPlayer _player;
    private IntPtr _render;
    private IntPtr _initParams;
    private IntPtr _apiType;
    private IntPtr _fbo;
    private IntPtr _flip;
    private IntPtr _block;
    private MpvNative.GetProcAddress? _getProcAddress;
    private MpvNative.Update? _update;

    /// <summary>Shows <paramref name="player"/>'s picture.</summary>
    public MpvVideoSurface(MpvPlayer player)
    {
        _player = player;
    }

    /// <inheritdoc />
    protected override void OnOpenGlInit(GlInterface gl)
    {
        ArgumentNullException.ThrowIfNull(gl);
        if (_player.Handle == IntPtr.Zero)
        {
            return;
        }

        // Kept in fields: native code holds these pointers for the render context's life.
        _getProcAddress = (_, name) => gl.GetProcAddress(Marshal.PtrToStringUTF8(name) ?? string.Empty);
        _initParams = Marshal.AllocHGlobal(Marshal.SizeOf<MpvNative.OpenGlInitParams>());
        Marshal.StructureToPtr(new MpvNative.OpenGlInitParams { GetProcAddress = Marshal.GetFunctionPointerForDelegate(_getProcAddress) }, _initParams, false);
        _apiType = Marshal.StringToCoTaskMemUTF8("opengl");
        MpvNative.RenderParam[] create =
        [
            new() { Type = MpvNative.RenderParamApiType, Data = _apiType },
            new() { Type = MpvNative.RenderParamOpenGlInitParams, Data = _initParams },
            new() { Type = MpvNative.RenderParamInvalid },
        ];
        if (MpvNative.mpv_render_context_create(out _render, _player.Handle, create) < 0)
        {
            _render = IntPtr.Zero;
            return;
        }

        _player.AttachRenderer();
        _fbo = Marshal.AllocHGlobal(Marshal.SizeOf<MpvNative.OpenGlFbo>());
        _flip = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(_flip, 1);
        _block = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(_block, 0);

        // On an mpv thread: never call mpv here, only ask Avalonia for the next frame.
        _update = _ => Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
        MpvNative.mpv_render_context_set_update_callback(_render, _update, IntPtr.Zero);
    }

    /// <inheritdoc />
    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_render == IntPtr.Zero)
        {
            return;
        }

        MpvNative.mpv_render_context_update(_render);
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        Marshal.StructureToPtr(new MpvNative.OpenGlFbo { Fbo = fb, Width = (int)(Bounds.Width * scale), Height = (int)(Bounds.Height * scale) }, _fbo, false);
        MpvNative.RenderParam[] render =
        [
            new() { Type = MpvNative.RenderParamOpenGlFbo, Data = _fbo },
            new() { Type = MpvNative.RenderParamFlipY, Data = _flip },
            new() { Type = MpvNative.RenderParamBlockForTargetTime, Data = _block },
            new() { Type = MpvNative.RenderParamInvalid },
        ];
        if (MpvNative.mpv_render_context_render(_render, render) >= 0)
        {
            MpvNative.mpv_render_context_report_swap(_render);
        }
    }

    /// <inheritdoc />
    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        if (_render != IntPtr.Zero)
        {
            MpvNative.mpv_render_context_set_update_callback(_render, null, IntPtr.Zero);
            MpvNative.mpv_render_context_free(_render);
            _render = IntPtr.Zero;
            _player.DetachRenderer();
        }

        foreach (IntPtr pointer in new[] { _initParams, _fbo, _flip, _block }.Where(p => p != IntPtr.Zero))
        {
            Marshal.FreeHGlobal(pointer);
        }

        if (_apiType != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_apiType);
        }

        (_initParams, _fbo, _flip, _block, _apiType) = (IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }
}
