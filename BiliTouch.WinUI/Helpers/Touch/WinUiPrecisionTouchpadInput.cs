using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using WinRT.Interop;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// WinUI 3 窗口级轻量原生输入钩子（彻底消除与 DirectManipulation 的双体系打架，并保证鼠标侧滚轮绝对优先左右滑）：
/// - 不再调用 RegisterTouchpadCapableWindow 抢占 PT_TOUCHPAD；
/// - 竖向双指滚动与捏合缩放留给 WinUI 3 原生 120Hz DirectManipulation；
/// - 统一在 Win32 层拦截 WM_MOUSEHWHEEL (0x020E)、WM_POINTERHWHEEL (0x024F)、
///   Shift+WM_MOUSEWHEEL (0x020A) 与 Shift+WM_POINTERWHEEL (0x024E)，全部直通横向路由；
/// - 对已处理的 WM_MOUSEHWHEEL 返回 1 (TRUE) 并在短窗内抑制驱动/机械倾斜滚轮附带的尾随竖滚抖动，
///   彻底根治 Logitech Options+/SetPoint 及四向滚轮「优先上下滑而不是左右滑」问题；
/// - 同时拦截 WM_XBUTTONDOWN（鼠标侧键返回/前进）并在 WM_PARENTNOTIFY 动态补挂新子 HWND。
/// </summary>
public sealed class WinUiPrecisionTouchpadInput : IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmParentNotify = 0x0210;
    private const uint WmCreateNotify = 0x0001;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmXButtonDown = 0x020B;
    private const uint WmMouseHWheel = 0x020E;
    private const uint WmPointerWheel = 0x024E;
    private const uint WmPointerHWheel = 0x024F;
    private const int MkShift = 0x0004;
    private const int MkControl = 0x0008;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;

    private static nuint _nextSubclassId = 0x4254_1000; // "BT"

    public sealed record Target(Action Begin, Action<double> Preview, Action<bool> End, string Name = "");

    public static bool AnyClaimedOrSuppressing => false;
    public static long LastHorizontalWheelTick { get; private set; }

    private readonly Window _window;
    private readonly IntPtr _rootHwnd;
    private readonly nuint _subclassId;
    private readonly SubclassProc _subclassProc;
    private readonly HashSet<IntPtr> _hookedHwnds = new();
    private readonly Func<int, Point, bool>? _onHorizontalWheel;
    private readonly Func<int, bool>? _onXButton;
    private readonly Func<int, Point, bool>? _onVerticalWheel;
    private long _lastHWheelEventTick;
    private int _lastHWheelEventDelta;
    private long _lastPointerVWheelTick;
    private int _lastPointerVWheelDelta;
    private long _suppressVerticalUntil;
    private bool _disposed;

    internal event Action<uint>? PointerUp;
    public bool Registered => _hookedHwnds.Count > 0;
    public int HookedWindowCount => _hookedHwnds.Count;

    public WinUiPrecisionTouchpadInput(
        Window window,
        Func<Point, Target?> resolveTarget,
        Func<int, Point, bool>? onHorizontalWheel = null,
        Func<int, bool>? onXButton = null,
        Func<int, Point, bool>? onVerticalWheel = null)
    {
        _window = window;
        _rootHwnd = WindowNative.GetWindowHandle(window);
        _subclassId = ++_nextSubclassId;
        _onHorizontalWheel = onHorizontalWheel;
        _onXButton = onXButton;
        _onVerticalWheel = onVerticalWheel;
        _subclassProc = SubclassWndProc;

        AttachAllWindowHandles();
    }

    public void RefreshChildHooks()
    {
        if (_disposed) return;
        AttachAllWindowHandles();
    }

    private void AttachAllWindowHandles()
    {
        if (_rootHwnd == IntPtr.Zero) return;
        TryHookHwnd(_rootHwnd);

        var children = new List<IntPtr>();
        EnumChildWindows(_rootHwnd, (child, _) =>
        {
            if (ShouldHookChild(child)) children.Add(child);
            return true;
        }, IntPtr.Zero);

        foreach (var child in children)
            TryHookHwnd(child);
    }

    private static bool ShouldHookChild(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return true;
        var cls = sb.ToString();
        if (cls.Contains("Chrome", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("WebView", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private void TryHookHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hookedHwnds.Contains(hwnd)) return;
        if (!SetWindowSubclass(hwnd, _subclassProc, _subclassId, 0)) return;
        _hookedHwnds.Add(hwnd);
    }

    private nint SubclassWndProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (_disposed) return DefSubclassProc(hwnd, msg, wParam, lParam);

        if (msg == 0x0247 /* WM_POINTERUP */) PointerUp?.Invoke((uint)(wParam & 0xffff));
        if (msg == WmDestroy)
        {
            UnhookSingleHwnd(hwnd);
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == WmParentNotify && ((ulong)wParam & 0xFFFF) == WmCreateNotify)
        {
            AttachAllWindowHandles();
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == WmXButtonDown && _onXButton != null)
        {
            var btn = (int)(((ulong)wParam >> 16) & 0xFFFF);
            if (btn is 1 or 2 && _onXButton(btn))
                return 1;
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if ((msg == WmMouseHWheel || msg == WmPointerHWheel) && _onHorizontalWheel != null)
        {
            var delta = unchecked((short)(((ulong)wParam >> 16) & 0xFFFF));
            var sx = unchecked((short)((long)lParam & 0xFFFF));
            var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
            if (delta != 0)
            {
                var now = Environment.TickCount64;
                // 若系统对同一格物理滚轮先后派发 WM_POINTERHWHEEL 与 WM_MOUSEHWHEEL，短窗去重但仍吞掉不透传
                if (now - _lastHWheelEventTick <= 12 && _lastHWheelEventDelta == delta)
                {
                    _suppressVerticalUntil = now + 95;
                    return msg == WmMouseHWheel ? 1 : 0;
                }
                if (_onHorizontalWheel(delta, new Point(sx, sy)))
                {
                    _lastHWheelEventTick = now;
                    _lastHWheelEventDelta = delta;
                    LastHorizontalWheelTick = now;
                    _suppressVerticalUntil = now + 95;
                    // 对 WM_MOUSEHWHEEL 返回 1 (TRUE)，防止罗技 Options+/SetPoint 等鼠标驱动误判未处理而降级为竖向滚轮！
                    return msg == WmMouseHWheel ? 1 : 0;
                }
            }
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == WmMouseWheel || msg == WmPointerWheel)
        {
            var now = Environment.TickCount64;
            var shiftDown = msg == WmMouseWheel
                ? (((ulong)wParam & MkShift) != 0) || ((GetKeyState(VkShift) & 0x8000) != 0)
                : ((GetKeyState(VkShift) & 0x8000) != 0);

            if (shiftDown && _onHorizontalWheel != null)
            {
                var rawDelta = unchecked((short)(((ulong)wParam >> 16) & 0xFFFF));
                var hDelta = -rawDelta;
                var sx = unchecked((short)((long)lParam & 0xFFFF));
                var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
                if (hDelta != 0)
                {
                    if (now - _lastHWheelEventTick <= 12 && _lastHWheelEventDelta == hDelta)
                    {
                        _suppressVerticalUntil = now + 95;
                        return 0;
                    }
                    if (_onHorizontalWheel(hDelta, new Point(sx, sy)))
                    {
                        _lastHWheelEventTick = now;
                        _lastHWheelEventDelta = hDelta;
                        LastHorizontalWheelTick = now;
                        _suppressVerticalUntil = now + 95;
                        return 0;
                    }
                }
            }
            else if (now < _suppressVerticalUntil)
            {
                // 吞掉四向倾斜滚轮机械微抖或鼠标驱动在横滚后紧随发出的竖滚降级包
                return 0;
            }
            else if (_onVerticalWheel != null)
            {
                var ctrlDown = msg == WmMouseWheel
                    ? (((ulong)wParam & MkControl) != 0) || ((GetKeyState(VkControl) & 0x8000) != 0)
                    : ((GetKeyState(VkControl) & 0x8000) != 0);
                if (!ctrlDown)
                {
                    var rawDelta = unchecked((short)(((ulong)wParam >> 16) & 0xFFFF));
                    if (rawDelta != 0)
                    {
                        // 同一物理滚轮若先后派发 WM_POINTERWHEEL 与转译后的 WM_MOUSEWHEEL，短窗去重防双倍滚动
                        if (msg == WmMouseWheel && now - _lastPointerVWheelTick <= 6 && _lastPointerVWheelDelta == rawDelta)
                            return 0;

                        var sx = unchecked((short)((long)lParam & 0xFFFF));
                        var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
                        if (_onVerticalWheel(rawDelta, new Point(sx, sy)))
                        {
                            if (msg == WmPointerWheel)
                            {
                                _lastPointerVWheelTick = now;
                                _lastPointerVWheelDelta = rawDelta;
                            }
                            return 0;
                        }
                    }
                }
            }
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    public static bool ContainsViewportPoint(Window window, FrameworkElement element, Point screenPoint)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;
        if (window.Content is not FrameworkElement root || !element.IsLoaded)
            return false;

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return false;
            var pt = new NativePoint { X = (int)Math.Round(screenPoint.X), Y = (int)Math.Round(screenPoint.Y) };
            if (!ScreenToClient(hwnd, ref pt)) return false;

            var scale = Math.Max(0.25, WindowChromeHelper.GetDpiScale(window));
            var rootDipX = pt.X / scale;
            var rootDipY = pt.Y / scale;

            var bounds = element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            var stationaryLeft = bounds.X - element.Translation.X;
            var stationaryTop = bounds.Y - element.Translation.Y;

            return rootDipX >= stationaryLeft && rootDipX <= stationaryLeft + bounds.Width
                && rootDipY >= stationaryTop && rootDipY <= stationaryTop + bounds.Height;
        }
        catch
        {
            return false;
        }
    }

    public void Cancel() { }

    private void UnhookSingleHwnd(IntPtr hwnd)
    {
        if (!_hookedHwnds.Remove(hwnd)) return;
        try { RemoveWindowSubclass(hwnd, _subclassProc, _subclassId); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var hwnds = new IntPtr[_hookedHwnds.Count];
        _hookedHwnds.CopyTo(hwnds);
        foreach (var h in hwnds)
            UnhookSingleHwnd(h);
    }

    private delegate nint SubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);
    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);
}
