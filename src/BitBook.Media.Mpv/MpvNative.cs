// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;

namespace BitBook.Media.Mpv;

/// <summary>
/// libmpv's client and render API (the parts BitBook uses), and where the library comes from: <c>BITBOOK_LIBMPV</c>,
/// next to the app (how it ships, TODO 5.7), or the system's (<c>libmpv2</c> on Linux).
/// </summary>
internal static partial class MpvNative
{
    public const string Library = "mpv";

    public const int FormatString = 1;
    public const int FormatFlag = 3;
    public const int FormatInt64 = 4;
    public const int FormatDouble = 5;

    public const int EventNone = 0;
    public const int EventShutdown = 1;
    public const int EventIdEndFile = 7;
    public const int EventFileLoaded = 8;
    public const int EventPropertyChange = 22;
    public const int EventHook = 25;

    public const int EndFileReasonError = 4;

    public const int RenderParamInvalid = 0;
    public const int RenderParamApiType = 1;
    public const int RenderParamOpenGlInitParams = 2;
    public const int RenderParamOpenGlFbo = 3;
    public const int RenderParamFlipY = 4;
    public const int RenderParamBlockForTargetTime = 12;

    private static readonly Lazy<IntPtr> Handle = new(Load);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr GetProcAddress(IntPtr context, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void Update(IntPtr context);

    /// <summary>Whether libmpv loaded and speaks client API 2.x.</summary>
    public static bool IsLoaded => Handle.Value != IntPtr.Zero && (mpv_client_api_version() >> 16) == 2;

    [DllImport(Library)]
    public static extern ulong mpv_client_api_version();

    [DllImport(Library)]
    public static extern IntPtr mpv_create();

    [DllImport(Library)]
    public static extern int mpv_initialize(IntPtr context);

    [DllImport(Library)]
    public static extern void mpv_terminate_destroy(IntPtr context);

    [DllImport(Library)]
    private static extern int mpv_set_option_string(IntPtr context, IntPtr name, IntPtr value);

    [DllImport(Library)]
    public static extern int mpv_command_async(IntPtr context, ulong replyUserdata, IntPtr[] args);

    [DllImport(Library)]
    private static extern int mpv_observe_property(IntPtr context, ulong replyUserdata, IntPtr name, int format);

    [DllImport(Library)]
    private static extern int mpv_get_property(IntPtr context, IntPtr name, int format, out long data);

    [DllImport(Library)]
    private static extern int mpv_set_property_string(IntPtr context, IntPtr name, IntPtr value);

    [DllImport(Library)]
    private static extern int mpv_hook_add(IntPtr context, ulong replyUserdata, IntPtr name, int priority);

    [DllImport(Library)]
    public static extern int mpv_hook_continue(IntPtr context, ulong id);

    [DllImport(Library)]
    public static extern IntPtr mpv_wait_event(IntPtr context, double timeout);

    [DllImport(Library)]
    public static extern void mpv_wakeup(IntPtr context);

    [DllImport(Library)]
    public static extern IntPtr mpv_error_string(int error);

    [DllImport(Library)]
    public static extern int mpv_render_context_create(out IntPtr renderContext, IntPtr context, RenderParam[] parameters);

    [DllImport(Library)]
    public static extern void mpv_render_context_set_update_callback(IntPtr renderContext, Update? callback, IntPtr callbackContext);

    [DllImport(Library)]
    public static extern ulong mpv_render_context_update(IntPtr renderContext);

    [DllImport(Library)]
    public static extern int mpv_render_context_render(IntPtr renderContext, RenderParam[] parameters);

    [DllImport(Library)]
    public static extern void mpv_render_context_report_swap(IntPtr renderContext);

    [DllImport(Library)]
    public static extern void mpv_render_context_free(IntPtr renderContext);

    /// <summary>Sets an option before <c>mpv_initialize</c> (strings passed as UTF-8).</summary>
    public static int SetOption(IntPtr context, string name, string value)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        IntPtr v = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            return mpv_set_option_string(context, n, v);
        }
        finally
        {
            Marshal.FreeCoTaskMem(n);
            Marshal.FreeCoTaskMem(v);
        }
    }

    /// <summary>Asks for property-change events of <paramref name="name"/>, tagged <paramref name="id"/>.</summary>
    public static int Observe(IntPtr context, ulong id, string name, int format)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return mpv_observe_property(context, id, n, format);
        }
        finally
        {
            Marshal.FreeCoTaskMem(n);
        }
    }

    /// <summary>Asks to be waited for at <paramref name="name"/> (a hook): mpv goes on after <see cref="mpv_hook_continue"/>.</summary>
    public static int AddHook(IntPtr context, string name)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return mpv_hook_add(context, 0, n, 0);
        }
        finally
        {
            Marshal.FreeCoTaskMem(n);
        }
    }

    /// <summary>Sets a property and waits until mpv's core has it: only while a hook holds the core.</summary>
    public static int SetPropertyNow(IntPtr context, string name, string value)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        IntPtr v = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            return mpv_set_property_string(context, n, v);
        }
        finally
        {
            Marshal.FreeCoTaskMem(n);
            Marshal.FreeCoTaskMem(v);
        }
    }

    /// <summary>A whole-number property, or null if it isn't there: only while a hook holds the core.</summary>
    public static long? ReadInt64Now(IntPtr context, string name) => ReadNow(context, name, FormatInt64);

    /// <summary>A number property, or null if it isn't there: only while a hook holds the core.</summary>
    public static double? ReadDoubleNow(IntPtr context, string name)
    {
        return ReadNow(context, name, FormatDouble) is long bits ? BitConverter.Int64BitsToDouble(bits) : null;
    }

    /// <summary>Runs an mpv command without waiting for it (never block the caller on mpv's core, V13).</summary>
    public static int CommandAsync(IntPtr context, params string[] args)
    {
        IntPtr[] pointers = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            return mpv_command_async(context, 0, pointers);
        }
        finally
        {
            foreach (IntPtr pointer in pointers.Where(p => p != IntPtr.Zero))
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    /// <summary>libmpv's words for an error code.</summary>
    public static string ErrorText(int error)
    {
        return Marshal.PtrToStringUTF8(mpv_error_string(error)) ?? $"error {error}";
    }

    private static long? ReadNow(IntPtr context, string name, int format)
    {
        IntPtr n = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return mpv_get_property(context, n, format, out long data) < 0 ? null : data;
        }
        finally
        {
            Marshal.FreeCoTaskMem(n);
        }
    }

    private static IntPtr Load()
    {
        IntPtr handle = IntPtr.Zero;
        foreach (string candidate in Candidates())
        {
            if (NativeLibrary.TryLoad(candidate, out handle))
            {
                break;
            }
        }

        if (handle != IntPtr.Zero)
        {
            IntPtr loaded = handle;
            NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, (name, _, _) => name == Library ? loaded : IntPtr.Zero);
        }

        return handle;
    }

    private static IEnumerable<string> Candidates()
    {
        if (Environment.GetEnvironmentVariable("BITBOOK_LIBMPV") is { Length: > 0 } configured)
        {
            yield return configured;
        }

        string[] names = OperatingSystem.IsWindows() ? ["libmpv-2.dll", "mpv-2.dll"]
            : OperatingSystem.IsMacOS() ? ["libmpv.2.dylib", "libmpv.dylib"]
            : ["libmpv.so.2", "libmpv.so"];
        foreach (string name in names)
        {
            yield return Path.Combine(AppContext.BaseDirectory, name);
        }

        foreach (string name in names)
        {
            yield return name;
        }
    }

    /// <summary>One <c>mpv_render_param</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    /// <summary><c>mpv_opengl_init_params</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlInitParams
    {
        public IntPtr GetProcAddress;
        public IntPtr Context;
    }

    /// <summary><c>mpv_opengl_fbo</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlFbo
    {
        public int Fbo;
        public int Width;
        public int Height;
        public int InternalFormat;
    }

    /// <summary><c>mpv_event</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    /// <summary><c>mpv_event_property</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    /// <summary><c>mpv_event_hook</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventHookData
    {
        public IntPtr Name;
        public ulong Id;
    }

    /// <summary><c>mpv_event_end_file</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventEndFile
    {
        public int Reason;
        public int Error;
    }
}
