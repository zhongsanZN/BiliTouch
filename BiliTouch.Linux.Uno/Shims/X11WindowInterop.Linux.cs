using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 原生 libX11.so.6 窗口壳层互操作层（使用独立 Display 连接避免与 Uno XEvents 线程竞争 XLock）：
/// 补齐 Uno 7.0 X11 缺失的窗口生命周期与 EWMH 协议能力：
/// - 真隐藏 XUnmapWindow + SKIP_TASKBAR/PAGER（解决超级岛/关闭复用留黑壳）
/// - 真显示与前置 XMapRaised + _NET_ACTIVE_WINDOW（解决超级岛恢复/复用播放窗不置顶）
/// - 真取消最大化 _NET_WM_STATE_REMOVE MAXIMIZED_HORZ/VERT（解决自绘还原键失效）
/// - 无边框标题栏拖拽 _NET_WM_MOVERESIZE（解决顶部空白区不可拖拽）
/// - UTF-8 窗口标题 _NET_WM_NAME / _NET_WM_ICON_NAME 与 _NET_WM_PID（解决任务栏中文乱码）
/// - _MOTIF_WM_HINTS decorations=0（解决图片预览窗系统双标题栏）
/// - _NET_WORKAREA 居中与精准 DPI 换算（解决预热播放窗缩成一角、直播间/浏览器偏移 y=60）
/// - 关窗事件循环立即唤醒（消除 Uno X11 1000ms poll 关窗延迟）
/// </summary>
internal static class X11WindowInterop
{
    private const string LibX11 = "libX11.so.6";

    private const int ClientMessage = 33;
    private const int PropModeReplace = 0;
    private const long SubstructureRedirectMask = 1L << 20;
    private const long SubstructureNotifyMask = 1L << 19;
    private const long NetWmStateRemove = 0;
    private const long NetWmStateAdd = 1;
    private const long NetWmMoveResizeMove = 8;
    private const uint CwStackMode = 1 << 6;
    private const int StackBelow = 1;
    private const int StackAbove = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct XClientMessageEvent
    {
        public int type;
        public IntPtr serial;
        public int send_event;
        public IntPtr display;
        public IntPtr window;
        public IntPtr message_type;
        public int format;
        public IntPtr ptr1;
        public IntPtr ptr2;
        public IntPtr ptr3;
        public IntPtr ptr4;
        public IntPtr ptr5;
        // Pad to 192 bytes (XEvent union size on 64-bit)
        public IntPtr pad1, pad2, pad3, pad4, pad5, pad6, pad7, pad8, pad9, pad10, pad11, pad12;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowChanges
    {
        public int x, y, width, height, border_width;
        public IntPtr sibling;
        public int stack_mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MotifWmHints
    {
        public IntPtr flags;
        public IntPtr functions;
        public IntPtr decorations;
        public IntPtr input_mode;
        public IntPtr status;
    }

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] private static extern int XDefaultScreen(IntPtr display);
    [DllImport(LibX11)] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] private static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern IntPtr XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string atomName, bool onlyIfExists);
    [DllImport(LibX11)] private static extern int XUnmapWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XMapWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XMapRaised(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XRaiseWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XLowerWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XMoveResizeWindow(IntPtr display, IntPtr window, int x, int y, uint width, uint height);
    [DllImport(LibX11)] private static extern int XResizeWindow(IntPtr display, IntPtr window, uint width, uint height);
    [DllImport(LibX11)] private static extern int XMoveWindow(IntPtr display, IntPtr window, int x, int y);
    [DllImport(LibX11)] private static extern int XConfigureWindow(IntPtr display, IntPtr window, uint valueMask, ref XWindowChanges changes);
    [DllImport(LibX11)] private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate, IntPtr eventMask, ref XClientMessageEvent ev);
    [DllImport(LibX11)] private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format, int mode, IntPtr data, int nelements);
    [DllImport(LibX11)] private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr longOffset, IntPtr longLength, bool delete, IntPtr reqType, out IntPtr actualType, out int actualFormat, out IntPtr nitems, out IntPtr bytesAfter, out IntPtr prop);
    [DllImport(LibX11)] private static extern int XFree(IntPtr data);
    [DllImport(LibX11)] private static extern int XFlush(IntPtr display);
    [DllImport(LibX11)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport(LibX11)] private static extern int XUngrabPointer(IntPtr display, IntPtr time);
    [DllImport(LibX11)] private static extern bool XQueryPointer(IntPtr display, IntPtr w, out IntPtr rootRet, out IntPtr childRet, out int rootX, out int rootY, out int winX, out int winY, out uint maskRet);

    private static readonly object X11Lock = new();
    private static IntPtr _display;
    private static bool _displayAttempted;
    private static readonly Dictionary<string, IntPtr> AtomCache = new(StringComparer.Ordinal);

    private static bool _reflectionDone;
    private static MethodInfo? _getHostFromWindow;
    private static PropertyInfo? _rootX11WindowProp;
    private static PropertyInfo? _topX11WindowProp;
    private static PropertyInfo? _x11WindowHandleProp;
    private static FieldInfo? _hostWrapperField;
    private static PropertyInfo? _wrapperScaleProp;
    private static MethodInfo? _hostGetKeyboardSource;
    private static EventInfo? _kbSourceKeyDownEvent;

    private static double _lastKnownDpiScale;
    private static readonly ConditionalWeakTable<Window, StrongBox<string>> LastSyncedTitle = new();
    private static readonly ConditionalWeakTable<Window, StrongBox<bool>> PidWritten = new();
    private static readonly ConditionalWeakTable<Window, StrongBox<bool>> EscapeHooked = new();

    private static IntPtr EnsureDisplay()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return IntPtr.Zero;
        if (_display != IntPtr.Zero) return _display;
        if (_displayAttempted) return IntPtr.Zero;
        _displayAttempted = true;
        try { _display = XOpenDisplay(IntPtr.Zero); } catch { _display = IntPtr.Zero; }
        return _display;
    }

    private static IntPtr GetAtomLocked(IntPtr display, string name)
    {
        if (AtomCache.TryGetValue(name, out var atom) && atom != IntPtr.Zero)
            return atom;
        atom = XInternAtom(display, name, false);
        AtomCache[name] = atom;
        return atom;
    }

    private static bool EnsureUnoReflection()
    {
        if (_reflectionDone) return _getHostFromWindow != null;
        try
        {
            Assembly? x11Asm = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "Uno.UI.Runtime.X11", StringComparison.Ordinal))
                {
                    x11Asm = asm;
                    break;
                }
            }
            if (x11Asm == null) return false;

            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var hostType = x11Asm.GetType("Uno.UI.Runtime.X11.X11XamlRootHost");
            var x11WinType = x11Asm.GetType("Uno.UI.Runtime.X11.X11Window");
            var wrapperType = x11Asm.GetType("Uno.UI.Runtime.X11.X11WindowWrapper");

            _getHostFromWindow = hostType?.GetMethod("GetHostFromWindow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            _rootX11WindowProp = hostType?.GetProperty("RootX11Window", any);
            _topX11WindowProp = hostType?.GetProperty("TopX11Window", any);
            _hostWrapperField = hostType?.GetField("_wrapper", any);
            _hostGetKeyboardSource = hostType?.GetMethod("GetKeyboardSource", any);
            _x11WindowHandleProp = x11WinType?.GetProperty("Window", any);
            _wrapperScaleProp = wrapperType?.GetProperty("RasterizationScale", any)
                ?? wrapperType?.BaseType?.GetProperty("RasterizationScale", any);
            var kbType = x11Asm.GetType("Uno.UI.Runtime.X11.X11KeyboardInputSource");
            _kbSourceKeyDownEvent = kbType?.GetEvent("KeyDown", any);
            _reflectionDone = true;
            return _getHostFromWindow != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetWindowXids(Window window, out IntPtr rootXid, out IntPtr topXid)
    {
        rootXid = IntPtr.Zero;
        topXid = IntPtr.Zero;
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return false;
        if (!EnsureUnoReflection()) return false;

        try
        {
            var host = _getHostFromWindow!.Invoke(null, [window]);
            if (host == null) return false;

            var rootObj = _rootX11WindowProp?.GetValue(host);
            if (rootObj != null && _x11WindowHandleProp?.GetValue(rootObj) is IntPtr r)
                rootXid = r;

            var topObj = _topX11WindowProp?.GetValue(host);
            if (topObj != null && _x11WindowHandleProp?.GetValue(topObj) is IntPtr t)
                topXid = t;

            return rootXid != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    public static double GetEffectiveDpiScale(Window window)
    {
        try
        {
            if (window.Content is FrameworkElement fe && fe.XamlRoot != null && fe.XamlRoot.RasterizationScale > 0)
            {
                _lastKnownDpiScale = fe.XamlRoot.RasterizationScale;
                return _lastKnownDpiScale;
            }
        }
        catch { }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && EnsureUnoReflection())
        {
            try
            {
                var host = _getHostFromWindow?.Invoke(null, [window]);
                var wrapper = host != null ? _hostWrapperField?.GetValue(host) : null;
                if (wrapper != null && _wrapperScaleProp?.GetValue(wrapper) is float s && s > 0.1f)
                {
                    _lastKnownDpiScale = s;
                    return _lastKnownDpiScale;
                }
            }
            catch { }
        }

        if (_lastKnownDpiScale > 0.1)
            return _lastKnownDpiScale;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var xft = ReadXftDpiScale();
            if (xft > 0.1)
            {
                _lastKnownDpiScale = xft;
                return xft;
            }
        }

        return 1.0;
    }

    private static double ReadXftDpiScale()
    {
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return 0;
            try
            {
                var root = XDefaultRootWindow(dpy);
                var propAtom = GetAtomLocked(dpy, "RESOURCE_MANAGER");
                var strAtom = GetAtomLocked(dpy, "STRING");
                if (XGetWindowProperty(dpy, root, propAtom, IntPtr.Zero, new IntPtr(16384), false, strAtom,
                        out _, out var fmt, out var nitems, out _, out var data) == 0 && data != IntPtr.Zero)
                {
                    try
                    {
                        if (fmt == 8 && nitems.ToInt64() > 0)
                        {
                            var text = Marshal.PtrToStringUTF8(data, (int)Math.Min(65536, nitems.ToInt64()));
                            if (!string.IsNullOrEmpty(text))
                            {
                                foreach (var raw in text.Split('\n'))
                                {
                                    var line = raw.Trim();
                                    if (!line.StartsWith("Xft.dpi:", StringComparison.OrdinalIgnoreCase)) continue;
                                    var valStr = line["Xft.dpi:".Length..].Trim();
                                    if (double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi) && dpi >= 48 && dpi <= 576)
                                        return dpi / 96.0;
                                }
                            }
                        }
                    }
                    finally { XFree(data); }
                }
            }
            catch { }
        }
        return 0;
    }

    public static bool TryGetWorkArea(out int x, out int y, out int width, out int height)
    {
        x = 0; y = 0; width = 0; height = 0;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return false;
            try
            {
                var root = XDefaultRootWindow(dpy);
                var waAtom = GetAtomLocked(dpy, "_NET_WORKAREA");
                var cardAtom = GetAtomLocked(dpy, "CARDINAL");
                if (XGetWindowProperty(dpy, root, waAtom, IntPtr.Zero, new IntPtr(4), false, cardAtom,
                        out _, out var fmt, out var nitems, out _, out var data) == 0 && data != IntPtr.Zero)
                {
                    try
                    {
                        if (fmt == 32 && nitems.ToInt64() >= 4)
                        {
                            x = (int)Marshal.ReadIntPtr(data, 0 * IntPtr.Size).ToInt64();
                            y = (int)Marshal.ReadIntPtr(data, 1 * IntPtr.Size).ToInt64();
                            width = (int)Marshal.ReadIntPtr(data, 2 * IntPtr.Size).ToInt64();
                            height = (int)Marshal.ReadIntPtr(data, 3 * IntPtr.Size).ToInt64();
                            if (width >= 320 && height >= 240) return true;
                        }
                    }
                    finally { XFree(data); }
                }

                var scr = XDefaultScreen(dpy);
                width = XDisplayWidth(dpy, scr);
                height = XDisplayHeight(dpy, scr);
                return width >= 320 && height >= 240;
            }
            catch { return false; }
        }
    }

    public static void HideWindow(Window window)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                SendWmStateLocked(dpy, rootXid, NetWmStateAdd,
                    GetAtomLocked(dpy, "_NET_WM_STATE_SKIP_TASKBAR"),
                    GetAtomLocked(dpy, "_NET_WM_STATE_SKIP_PAGER"));
                XUnmapWindow(dpy, rootXid);
                XFlush(dpy);
            }
            catch { }
        }
    }

    public static void ShowAndActivateWindow(Window window, bool requestMaximize = false)
    {
        if (!TryGetWindowXids(window, out var rootXid, out var topXid)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                SendWmStateLocked(dpy, rootXid, NetWmStateRemove,
                    GetAtomLocked(dpy, "_NET_WM_STATE_SKIP_TASKBAR"),
                    GetAtomLocked(dpy, "_NET_WM_STATE_SKIP_PAGER"));
                SendWmStateLocked(dpy, rootXid, NetWmStateRemove,
                    GetAtomLocked(dpy, "_NET_WM_STATE_HIDDEN"),
                    IntPtr.Zero);

                if (topXid != IntPtr.Zero)
                    XMapWindow(dpy, topXid);
                XMapRaised(dpy, rootXid);

                if (requestMaximize)
                {
                    SendWmStateLocked(dpy, rootXid, NetWmStateAdd,
                        GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_HORZ"),
                        GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_VERT"));
                }

                // EWMH _NET_ACTIVE_WINDOW: source=2 (pager/app force raise) so KWin Wayland activates reliably
                var ev = new XClientMessageEvent
                {
                    type = ClientMessage,
                    send_event = 1,
                    display = dpy,
                    window = rootXid,
                    message_type = GetAtomLocked(dpy, "_NET_ACTIVE_WINDOW"),
                    format = 32,
                    ptr1 = new IntPtr(2),
                    ptr2 = IntPtr.Zero,
                    ptr3 = IntPtr.Zero
                };
                XSendEvent(dpy, XDefaultRootWindow(dpy), false,
                    new IntPtr(SubstructureRedirectMask | SubstructureNotifyMask), ref ev);
                XFlush(dpy);
            }
            catch { }
        }
        SyncWindowTitleAndPid(window, force: true);
    }

    public static void PlaceBehindWindow(Window window, Window frontWindow)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _) || !TryGetWindowXids(frontWindow, out var frontXid, out _))
            return;
        if (rootXid == frontXid) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                var changes = new XWindowChanges { sibling = frontXid, stack_mode = StackBelow };
                XConfigureWindow(dpy, rootXid, CwStackMode | (1 << 5) /* CWSibling */, ref changes);
                XFlush(dpy);
            }
            catch { }
        }
    }

    public static bool IsMaximized(Window window)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return false;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return false;
            try
            {
                var stateAtom = GetAtomLocked(dpy, "_NET_WM_STATE");
                var atomType = GetAtomLocked(dpy, "ATOM");
                var maxH = GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_HORZ");
                var maxV = GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_VERT");
                if (XGetWindowProperty(dpy, rootXid, stateAtom, IntPtr.Zero, new IntPtr(64), false, atomType,
                        out _, out var fmt, out var nitems, out _, out var data) == 0 && data != IntPtr.Zero)
                {
                    try
                    {
                        if (fmt == 32)
                        {
                            var count = (int)nitems.ToInt64();
                            for (var i = 0; i < count; i++)
                            {
                                var a = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                                if (a == maxH || a == maxV) return true;
                            }
                        }
                    }
                    finally { XFree(data); }
                }
            }
            catch { }
        }
        return false;
    }

    public static void SetMaximized(Window window, bool maximized)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                SendWmStateLocked(dpy, rootXid, maximized ? NetWmStateAdd : NetWmStateRemove,
                    GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_HORZ"),
                    GetAtomLocked(dpy, "_NET_WM_STATE_MAXIMIZED_VERT"));
                XFlush(dpy);
            }
            catch { }
        }
    }

    public static void BeginMoveDrag(Window window)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                var rootWin = XDefaultRootWindow(dpy);
                XQueryPointer(dpy, rootWin, out _, out _, out var rootX, out var rootY, out _, out _, out _);
                XUngrabPointer(dpy, IntPtr.Zero);
                var ev = new XClientMessageEvent
                {
                    type = ClientMessage,
                    send_event = 1,
                    display = dpy,
                    window = rootXid,
                    message_type = GetAtomLocked(dpy, "_NET_WM_MOVERESIZE"),
                    format = 32,
                    ptr1 = new IntPtr(rootX),
                    ptr2 = new IntPtr(rootY),
                    ptr3 = new IntPtr(NetWmMoveResizeMove),
                    ptr4 = new IntPtr(1), // Button1
                    ptr5 = new IntPtr(1)  // Normal application source
                };
                XSendEvent(dpy, rootWin, false,
                    new IntPtr(SubstructureRedirectMask | SubstructureNotifyMask), ref ev);
                XFlush(dpy);
            }
            catch { }
        }
    }

    public static void SetBorderless(Window window)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                var atom = GetAtomLocked(dpy, "_MOTIF_WM_HINTS");
                var hints = new MotifWmHints
                {
                    flags = new IntPtr(3),       // MWM_HINTS_FUNCTIONS | MWM_HINTS_DECORATIONS
                    functions = new IntPtr(0x3E),// RESIZE | MOVE | MINIMIZE | MAXIMIZE | CLOSE
                    decorations = IntPtr.Zero,   // 0 = borderless
                    input_mode = IntPtr.Zero,
                    status = IntPtr.Zero
                };
                var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<MotifWmHints>());
                try
                {
                    Marshal.StructureToPtr(hints, ptr, false);
                    XChangeProperty(dpy, rootXid, atom, atom, 32, PropModeReplace, ptr, 5);
                    XFlush(dpy);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
        }
    }

    public static void SyncWindowTitleAndPid(Window window, bool force = false)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        string title;
        try
        {
            title = window.Title ?? "";
            // PlayerWindow 合集切集时内部 TopTitleText 会实时变化而 window.Title 可能停留在首集，主动同步到 _NET_WM_NAME
            if (string.Equals(window.GetType().Name, "PlayerWindow", StringComparison.Ordinal)
                && window.Content is FrameworkElement root
                && FindNamedTextBlock(root, "TopTitleText") is { Text: { Length: > 0 } topTxt }
                && !topTxt.StartsWith("正在加载", StringComparison.Ordinal)
                && !string.Equals(topTxt, "BiliTouch 播放器", StringComparison.Ordinal))
            {
                var desired = $"{topTxt} - BiliTouch";
                if (!string.Equals(title, desired, StringComparison.Ordinal))
                {
                    title = desired;
                    try { window.Title = desired; } catch { }
                }
            }
        }
        catch { return; }

        var titleBox = LastSyncedTitle.GetOrCreateValue(window);
        var pidBox = PidWritten.GetOrCreateValue(window);
        if (!force && pidBox.Value && ReferenceEquals(titleBox.Value, title))
            return;

        if (!TryGetWindowXids(window, out var rootXid, out _)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                var utf8Atom = GetAtomLocked(dpy, "UTF8_STRING");
                var bytes = Encoding.UTF8.GetBytes(title);
                var buf = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
                try
                {
                    if (bytes.Length > 0) Marshal.Copy(bytes, 0, buf, bytes.Length);
                    XChangeProperty(dpy, rootXid, GetAtomLocked(dpy, "_NET_WM_NAME"), utf8Atom, 8, PropModeReplace, buf, bytes.Length);
                    XChangeProperty(dpy, rootXid, GetAtomLocked(dpy, "_NET_WM_ICON_NAME"), utf8Atom, 8, PropModeReplace, buf, bytes.Length);
                }
                finally { Marshal.FreeHGlobal(buf); }
                titleBox.Value = title;

                if (!pidBox.Value)
                {
                    var pidVal = new IntPtr(Environment.ProcessId);
                    var pidPtr = Marshal.AllocHGlobal(IntPtr.Size);
                    try
                    {
                        Marshal.WriteIntPtr(pidPtr, pidVal);
                        XChangeProperty(dpy, rootXid, GetAtomLocked(dpy, "_NET_WM_PID"),
                            GetAtomLocked(dpy, "CARDINAL"), 32, PropModeReplace, pidPtr, 1);
                        pidBox.Value = true;
                    }
                    finally { Marshal.FreeHGlobal(pidPtr); }
                }

                XFlush(dpy);
            }
            catch { }
        }
    }

    public static bool MoveAndResizeCentered(Window window, int pxWidth, int pxHeight)
    {
        if (!TryGetWindowXids(window, out var rootXid, out _)) return false;
        if (!TryGetWorkArea(out var wx, out var wy, out var ww, out var wh)) return false;

        var clampedW = Math.Clamp(pxWidth, 320, ww);
        var clampedH = Math.Clamp(pxHeight, 240, wh);
        var x = wx + Math.Max(0, (ww - clampedW) / 2);
        var y = wy + Math.Max(0, (wh - clampedH) / 2);

        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return false;
            try
            {
                XMoveResizeWindow(dpy, rootXid, x, y, (uint)clampedW, (uint)clampedH);
                XFlush(dpy);
                return true;
            }
            catch { return false; }
        }
    }

    public static void WakeWindowEventLoop(Window window)
    {
        if (!TryGetWindowXids(window, out var rootXid, out var topXid)) return;
        lock (X11Lock)
        {
            var dpy = EnsureDisplay();
            if (dpy == IntPtr.Zero) return;
            try
            {
                // 立即从屏幕撤下窗口，并给 Root/Top 发一个轻量 ClientMessage 唤醒 Uno 的 poll(1000ms) 使其瞬间完成 XDestroyWindow
                XUnmapWindow(dpy, rootXid);
                var wakeAtom = GetAtomLocked(dpy, "_BILITOUCH_WAKE");
                var ev = new XClientMessageEvent
                {
                    type = ClientMessage,
                    send_event = 1,
                    display = dpy,
                    window = rootXid,
                    message_type = wakeAtom,
                    format = 32
                };
                XSendEvent(dpy, rootXid, false, IntPtr.Zero, ref ev);
                if (topXid != IntPtr.Zero)
                {
                    ev.window = topXid;
                    XSendEvent(dpy, topXid, false, IntPtr.Zero, ref ev);
                }
                XFlush(dpy);
            }
            catch { }
        }
    }

    private static Microsoft.UI.Xaml.Controls.TextBlock? FindNamedTextBlock(DependencyObject root, string name)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is Microsoft.UI.Xaml.Controls.TextBlock tb && string.Equals(tb.Name, name, StringComparison.Ordinal))
                return tb;
            var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
                stack.Push(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    /// <summary>
    /// 直接在 Uno X11KeyboardInputSource.KeyDown 底层订阅 Esc 关窗（绕过无聚焦子控件时 XAML PreviewKeyDown 不冒泡的缺陷）。
    /// </summary>
    public static void AttachWindowKeyDownEscapeClose(Window window)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        var flag = EscapeHooked.GetOrCreateValue(window);
        if (flag.Value) return;
        if (!EnsureUnoReflection() || _hostGetKeyboardSource == null || _kbSourceKeyDownEvent == null) return;

        try
        {
            var host = _getHostFromWindow?.Invoke(null, [window]);
            if (host == null) return;
            var kb = _hostGetKeyboardSource.Invoke(host, null);
            if (kb == null) return;

            var wr = new WeakReference<Window>(window);
            Windows.Foundation.TypedEventHandler<object, Windows.UI.Core.KeyEventArgs> handler = (_, args) =>
            {
                if (args.VirtualKey != Windows.System.VirtualKey.Escape) return;
                if (!wr.TryGetTarget(out var w)) return;
                args.Handled = true;
                var q = w.DispatcherQueue;
                void DoClose()
                {
                    try { DisposeHostedWebViews(w); } catch { }
                    try { w.Close(); } catch { }
                    WakeWindowEventLoop(w);
                }
                if (q != null) q.TryEnqueue(DoClose);
                else DoClose();
            };

            _kbSourceKeyDownEvent.AddEventHandler(kb, handler);
            flag.Value = true;
            window.Closed += (_, _) =>
            {
                try { _kbSourceKeyDownEvent.RemoveEventHandler(kb, handler); } catch { }
            };
        }
        catch { }
    }

    /// <summary>
    /// 彻底销毁窗口内嵌的 Uno X11 WebView2（Gtk.Window + WebKit.WebView + WebKitWebProcess/WebKitNetworkProcess），
    /// 解决 Uno 仅在 GC Finalizer 才关 Gtk.Window 导致的子进程与孤儿 X11 窗永久残留问题。
    /// </summary>
    public static void DisposeHostedWebViews(Window window)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        try
        {
            if (window.Content is not DependencyObject root) return;
            var webViews = new List<Microsoft.UI.Xaml.Controls.WebView2>();
            var stack = new Stack<DependencyObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur is Microsoft.UI.Xaml.Controls.WebView2 wv)
                    webViews.Add(wv);
                var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(cur);
                for (var i = 0; i < count; i++)
                    stack.Push(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(cur, i));
            }

            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var wv in webViews)
            {
                try
                {
                    var core = wv.CoreWebView2;
                    if (core != null)
                    {
                        var nativeField = core.GetType().GetField("_nativeWebView", any);
                        var native = nativeField?.GetValue(core);
                        if (native != null)
                        {
                            var nt = native.GetType();
                            var winField = nt.GetField("_window", any);
                            var webField = nt.GetField("_webview", any);
                            var gtkWin = winField?.GetValue(native);
                            var wkView = webField?.GetValue(native);

                            // 清空引用防止 GC Finalizer 再次重复关闭
                            try { winField?.SetValue(native, null); } catch { }
                            try { webField?.SetValue(native, null); } catch { }
                            try { nativeField?.SetValue(core, null); } catch { }

                            if (gtkWin != null || wkView != null)
                            {
                                var runOnGtk = nt.GetMethod("RunOnGtkThread", any, null, [typeof(Action)], null);
                                Action teardown = () =>
                                {
                                    try { wkView?.GetType().GetMethod("StopLoading", any, null, Type.EmptyTypes, null)?.Invoke(wkView, null); } catch { }
                                    try { wkView?.GetType().GetMethod("TryClose", any, null, Type.EmptyTypes, null)?.Invoke(wkView, null); } catch { }
                                    try { wkView?.GetType().GetMethod("Destroy", any, null, Type.EmptyTypes, null)?.Invoke(wkView, null); } catch { }
                                    try { (wkView as IDisposable)?.Dispose(); } catch { }
                                    try { gtkWin?.GetType().GetMethod("Hide", any, null, Type.EmptyTypes, null)?.Invoke(gtkWin, null); } catch { }
                                    try { gtkWin?.GetType().GetMethod("Close", any, null, Type.EmptyTypes, null)?.Invoke(gtkWin, null); } catch { }
                                    try { gtkWin?.GetType().GetMethod("Destroy", any, null, Type.EmptyTypes, null)?.Invoke(gtkWin, null); } catch { }
                                    try { (gtkWin as IDisposable)?.Dispose(); } catch { }
                                };

                                if (runOnGtk != null)
                                    _ = System.Threading.Tasks.Task.Run(() => { try { runOnGtk.Invoke(null, [teardown]); } catch { } });
                                else
                                    teardown();
                            }
                        }
                    }

                    // 从视觉树摘除触发 Uno DetachNativeElement，避免残留子窗挂在 RootX11Window 下
                    if (wv.Parent is Microsoft.UI.Xaml.Controls.Panel parentPanel)
                        parentPanel.Children.Remove(wv);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void SendWmStateLocked(IntPtr dpy, IntPtr window, long action, IntPtr prop1, IntPtr prop2)
    {
        var ev = new XClientMessageEvent
        {
            type = ClientMessage,
            send_event = 1,
            display = dpy,
            window = window,
            message_type = GetAtomLocked(dpy, "_NET_WM_STATE"),
            format = 32,
            ptr1 = new IntPtr(action),
            ptr2 = prop1,
            ptr3 = prop2,
            ptr4 = new IntPtr(1) // Normal app source
        };
        XSendEvent(dpy, XDefaultRootWindow(dpy), false,
            new IntPtr(SubstructureRedirectMask | SubstructureNotifyMask), ref ev);
    }
}
