// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike (validation code, not product code): minimal P/Invoke for libmpv (client + render API) and libvlc 3.0.
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace V13Spike;

internal static class NativeLibs
{
    public const string MpvPath = "/opt/anaconda3/envs/bitbook-tools/lib/libmpv.so.2";
    public const string VlcPath = "/lib/x86_64-linux-gnu/libvlc.so.5";

    public static void Register()
    {
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => name switch
        {
            "mpv" => NativeLibrary.Load(MpvPath),
            "vlc" => NativeLibrary.Load(VlcPath),
            _ => IntPtr.Zero,
        });
    }
}

internal static class Mpv
{
    public const int FormatString = 1, FormatFlag = 3, FormatInt64 = 4, FormatDouble = 5;
    public const int RenderParamInvalid = 0, RenderParamApiType = 1, RenderParamOpenGlInitParams = 2,
        RenderParamOpenGlFbo = 3, RenderParamFlipY = 4, RenderParamX11Display = 8, RenderParamBlockForTargetTime = 12;
    public const ulong RenderUpdateFrame = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct RenderParam { public int Type; public IntPtr Data; }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlInitParams { public IntPtr GetProcAddress; public IntPtr Ctx; }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlFbo { public int Fbo; public int W; public int H; public int InternalFormat; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr GetProcAddressFn(IntPtr ctx, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void UpdateFn(IntPtr ctx);

    [DllImport("mpv")] public static extern IntPtr mpv_create();
    [DllImport("mpv")] public static extern int mpv_initialize(IntPtr ctx);
    [DllImport("mpv")] public static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport("mpv")] public static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport("mpv")] public static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport("mpv")] public static extern int mpv_command(IntPtr ctx, IntPtr[] args);
    [DllImport("mpv")] public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double data);
    [DllImport("mpv")] public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out long data);
    [DllImport("mpv")] public static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("mpv")] public static extern void mpv_free(IntPtr data);
    [DllImport("mpv")] public static extern IntPtr mpv_error_string(int error);

    [DllImport("mpv")] public static extern int mpv_render_context_create(out IntPtr res, IntPtr mpv, RenderParam[] parameters);
    [DllImport("mpv")] public static extern void mpv_render_context_set_update_callback(IntPtr ctx, UpdateFn? callback, IntPtr cbCtx);
    [DllImport("mpv")] public static extern ulong mpv_render_context_update(IntPtr ctx);
    [DllImport("mpv")] public static extern int mpv_render_context_render(IntPtr ctx, RenderParam[] parameters);
    [DllImport("mpv")] public static extern void mpv_render_context_report_swap(IntPtr ctx);
    [DllImport("mpv")] public static extern void mpv_render_context_free(IntPtr ctx);

    public static void Command(IntPtr ctx, params string[] args)
    {
        IntPtr[] ptrs = new IntPtr[args.Length + 1];
        for (int i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
        try { Check(mpv_command(ctx, ptrs), "command " + args[0]); }
        finally { for (int i = 0; i < args.Length; i++) Marshal.FreeCoTaskMem(ptrs[i]); }
    }

    public static string? GetString(IntPtr ctx, string name)
    {
        IntPtr p = mpv_get_property_string(ctx, name);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); } finally { mpv_free(p); }
    }

    public static double? GetDouble(IntPtr ctx, string name) =>
        mpv_get_property(ctx, name, FormatDouble, out double v) >= 0 ? v : null;

    public static long? GetLong(IntPtr ctx, string name) =>
        mpv_get_property(ctx, name, FormatInt64, out long v) >= 0 ? v : null;

    public static void Check(int rc, string what)
    {
        if (rc < 0) throw new InvalidOperationException($"mpv {what}: {Marshal.PtrToStringUTF8(mpv_error_string(rc))}");
    }
}

internal static class X11
{
    [DllImport("libX11.so.6")] public static extern IntPtr XOpenDisplay(IntPtr name);
}

internal static class Vlc
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr LockCb(IntPtr opaque, IntPtr planes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void UnlockCb(IntPtr opaque, IntPtr picture, IntPtr planes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void DisplayCb(IntPtr opaque, IntPtr picture);

    /// <summary>libvlc_media_stats_t (VLC 3.0): all fields are 4 bytes, in this order.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MediaStats
    {
        public int ReadBytes; public float InputBitrate; public int DemuxReadBytes; public float DemuxBitrate;
        public int DemuxCorrupted; public int DemuxDiscontinuity; public int DecodedVideo; public int DecodedAudio;
        public int DisplayedPictures; public int LostPictures; public int PlayedAbuffers; public int LostAbuffers;
        public int SentPackets; public int SentBytes; public float SendBitrate;
    }

    [DllImport("vlc")] public static extern IntPtr libvlc_new(int argc, string[] argv);
    [DllImport("vlc")] public static extern void libvlc_release(IntPtr inst);
    [DllImport("vlc")] public static extern IntPtr libvlc_get_version();
    [DllImport("vlc")] public static extern IntPtr libvlc_media_new_path(IntPtr inst, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport("vlc")] public static extern void libvlc_media_release(IntPtr media);
    [DllImport("vlc")] public static extern int libvlc_media_get_stats(IntPtr media, out MediaStats stats);
    [DllImport("vlc")] public static extern IntPtr libvlc_media_player_new_from_media(IntPtr media);
    [DllImport("vlc")] public static extern void libvlc_media_player_release(IntPtr mp);
    [DllImport("vlc")] public static extern int libvlc_media_player_play(IntPtr mp);
    [DllImport("vlc")] public static extern void libvlc_media_player_stop(IntPtr mp);
    [DllImport("vlc")] public static extern void libvlc_media_player_set_pause(IntPtr mp, int pause);
    [DllImport("vlc")] public static extern void libvlc_media_player_pause(IntPtr mp);
    [DllImport("vlc")] public static extern void libvlc_media_player_set_time(IntPtr mp, long ms);
    [DllImport("vlc")] public static extern long libvlc_media_player_get_time(IntPtr mp);
    [DllImport("vlc")] public static extern long libvlc_media_player_get_length(IntPtr mp);
    [DllImport("vlc")] public static extern void libvlc_video_set_callbacks(IntPtr mp, LockCb lockCb, UnlockCb? unlockCb, DisplayCb? displayCb, IntPtr opaque);
    [DllImport("vlc")] public static extern void libvlc_video_set_format(IntPtr mp, [MarshalAs(UnmanagedType.LPUTF8Str)] string chroma, uint width, uint height, uint pitch);
}
