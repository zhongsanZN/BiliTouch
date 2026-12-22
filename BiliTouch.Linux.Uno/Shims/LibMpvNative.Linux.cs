using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliTouch.WinUI.Playback;

internal static unsafe class LibMpvNative
{
    public const string DllName = "libmpv-2";

    public const int MPV_FORMAT_NONE = 0;
    public const int MPV_FORMAT_STRING = 1;
    public const int MPV_FORMAT_FLAG = 3;
    public const int MPV_FORMAT_INT64 = 4;
    public const int MPV_FORMAT_DOUBLE = 5;

    public const int MPV_EVENT_NONE = 0;
    public const int MPV_EVENT_SHUTDOWN = 1;
    public const int MPV_EVENT_LOG_MESSAGE = 2;
    public const int MPV_EVENT_START_FILE = 6;
    public const int MPV_EVENT_END_FILE = 7;
    public const int MPV_EVENT_FILE_LOADED = 8;
    public const int MPV_EVENT_VIDEO_RECONFIG = 17;
    public const int MPV_EVENT_PLAYBACK_RESTART = 21;
    public const int MPV_EVENT_PROPERTY_CHANGE = 22;

    public const int MPV_END_FILE_REASON_EOF = 0;
    public const int MPV_END_FILE_REASON_STOP = 2;
    public const int MPV_END_FILE_REASON_QUIT = 3;
    public const int MPV_END_FILE_REASON_ERROR = 4;

    public const int MPV_RENDER_PARAM_INVALID = 0;
    public const int MPV_RENDER_PARAM_API_TYPE = 1;
    public const int MPV_RENDER_PARAM_OPENGL_INIT_PARAMS = 2;
    public const int MPV_RENDER_PARAM_OPENGL_FBO = 3;
    public const int MPV_RENDER_PARAM_FLIP_Y = 4;
    public const int MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME = 12;
    public const int MPV_RENDER_PARAM_SKIP_RENDERING = 13;
    public const int MPV_RENDER_PARAM_SW_SIZE = 17;
    public const int MPV_RENDER_PARAM_SW_FORMAT = 18;
    public const int MPV_RENDER_PARAM_SW_STRIDE = 19;
    public const int MPV_RENDER_PARAM_SW_POINTER = 20;
    public const ulong MPV_RENDER_UPDATE_FRAME = 1UL << 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent { public int EventId; public int Error; public ulong ReplyUserdata; public IntPtr Data; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty { public IntPtr Name; public int Format; public IntPtr Data; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventLogMessage { public IntPtr Prefix; public IntPtr Level; public IntPtr Text; public int LogLevel; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventEndFile { public int Reason; public int Error; public long PlaylistEntryId; public long PlaylistInsertId; public int PlaylistInsertNumEntries; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvRenderParam { public int Type; public IntPtr Data; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvRenderUpdateFn(IntPtr cbCtx);

    private static int _resolverRegistered;
    public static string? ResolvedDllPath { get; private set; }

    // Linux libmpv requires LC_NUMERIC="C" before mpv_create()
    [DllImport("libc", EntryPoint = "setlocale", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr LinuxSetLocale(int category, [MarshalAs(UnmanagedType.LPUTF8Str)] string locale);

    public static void EnsureResolverRegistered()
    {
        if (System.Threading.Interlocked.Exchange(ref _resolverRegistered, 1) != 0) return;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            try { LinuxSetLocale(1 /* LC_NUMERIC */, "C"); } catch { }
        }
        NativeLibrary.SetDllImportResolver(typeof(LibMpvNative).Assembly, ResolveLibMpv);
    }

    public static string? FindLibMpvPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var p in new[]
            {
                Path.Combine(AppContext.BaseDirectory, "libmpv.so.2"),
                "/usr/lib/libmpv.so.2",
                "/usr/lib64/libmpv.so.2",
                "/usr/lib/aarch64-linux-gnu/libmpv.so.2",
                "/usr/lib/x86_64-linux-gnu/libmpv.so.2"
            })
            {
                if (File.Exists(p)) return p;
            }
            return "libmpv.so.2";
        }

        var rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var baseDir = AppContext.BaseDirectory;
        foreach (var path in new[]
        {
            Path.Combine(baseDir, "libmpv", rid, "libmpv-2.dll"),
            Path.Combine(baseDir, "libmpv-2.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", ".tools", "libmpv", rid, "libmpv-2.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "..", ".tools", "libmpv", rid, "libmpv-2.dll"))
        })
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static IntPtr ResolveLibMpv(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var name in new[] { "libmpv.so.2", "libmpv.so.1", "libmpv.so", "/usr/lib/libmpv.so.2" })
            {
                if (NativeLibrary.TryLoad(name, assembly, searchPath, out var h))
                {
                    ResolvedDllPath = name;
                    return h;
                }
            }
            return IntPtr.Zero;
        }

        var path = FindLibMpvPath();
        if (path != null && NativeLibrary.TryLoad(path, out var handle)) { ResolvedDllPath = path; return handle; }
        if (NativeLibrary.TryLoad("libmpv-2.dll", assembly, searchPath, out var fallback)) { ResolvedDllPath = "libmpv-2.dll"; return fallback; }
        return IntPtr.Zero;
    }

    public static string ReadUtf8(IntPtr ptr) => ptr == IntPtr.Zero ? "" : (Marshal.PtrToStringUTF8(ptr) ?? "");

    public static int Command(IntPtr mpv, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i] + "\0");
                var mem = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                ptrs[i] = mem;
            }
            ptrs[args.Length] = IntPtr.Zero;
            fixed (IntPtr* p = ptrs) return mpv_command(mpv, (IntPtr)p);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
        }
    }

    public static int CommandAsync(IntPtr mpv, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i] + "\0");
                var mem = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                ptrs[i] = mem;
            }
            ptrs[args.Length] = IntPtr.Zero;
            fixed (IntPtr* p = ptrs) return mpv_command_async(mpv, 0, (IntPtr)p);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
        }
    }

    public static string GetPropertyString(IntPtr mpv, string name)
    {
        var ptr = mpv_get_property_string(mpv, name);
        if (ptr == IntPtr.Zero) return "";
        try { return ReadUtf8(ptr); }
        finally { mpv_free(ptr); }
    }

    public static string ErrorString(int code) => ReadUtf8(mpv_error_string(code));

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern ulong mpv_client_api_version();
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_create();
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_initialize(IntPtr ctx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_error_string(int error);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_free(IntPtr data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_set_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, IntPtr data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_set_property_async(IntPtr ctx, ulong replyUserdata, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, IntPtr data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_get_property(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, IntPtr data);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_command(IntPtr ctx, IntPtr args);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, IntPtr args);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_request_log_messages(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_wakeup(IntPtr ctx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_render_context_create(out IntPtr res, IntPtr mpv, MpvRenderParam* parameters);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_render_context_set_update_callback(IntPtr ctx, MpvRenderUpdateFn? callback, IntPtr callbackCtx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern ulong mpv_render_context_update(IntPtr ctx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_render_context_render(IntPtr ctx, MpvRenderParam* parameters);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_render_context_report_swap(IntPtr ctx);
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_render_context_free(IntPtr ctx);
}
