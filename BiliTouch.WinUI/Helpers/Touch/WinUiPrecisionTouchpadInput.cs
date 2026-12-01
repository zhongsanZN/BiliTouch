using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using WinRT.Interop;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// WinUI 3 窗口级轻量原生输入钩子（彻底消除与 DirectManipulation 的双体系打架）：
/// - 不再调用 RegisterTouchpadCapableWindow 抢占 PT_TOUCHPAD（在 WinUI 3 中会被 ScrollViewer DirectManipulation
///   通过 DM_POINTERHITTEST 中途截胡并发出 WM_POINTERCAPTURECHANGED，导致两套系统打架与偶发失效）；
/// - 竖向双指滚动与捏合缩放 100% 留给 WinUI 3 原生 120Hz DirectManipulation；
/// - 统一在 Win32 层拦截 WM_MOUSEHWHEEL（精密触控板横滑 & 横向滚轮）直通单一 WinUiHorizontalSwipe.FeedHorizontalWheelDelta 状态机，
///   以及 WM_XBUTTONDOWN（鼠标侧键返回/前进）。
/// </summary>
public sealed class WinUiPrecisionTouchpadInput : IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmMouseHWheel = 0x020E;
    private const uint WmXButtonDown = 0x020B;

    private static nuint _nextSubclassId = 0x4254_1000; // "BT"

    public sealed record Target(Action Begin, Action<double> Preview, Action<bool> End, string Name = "");

    public static bool AnyClaimedOrSuppressing => false;

    private readonly Window _window;
    private readonly IntPtr _rootHwnd;
    private readonly nuint _subclassId;
    private readonly SubclassProc _subclassProc;
    private readonly HashSet<IntPtr> _hookedHwnds = new();
    private readonly Func<int, Point, bool>? _onHorizontalWheel;
    private readonly Func<int, bool>? _onXButton;
    private bool _disposed;

    public bool Registered => _hookedHwnds.Count > 0;
    public int HookedWindowCount => _hookedHwnds.Count;

    public WinUiPrecisionTouchpadInput(
        Window window,
        Func<Point, Target?> resolveTarget,
        Func<int, Point, bool>? onHorizontalWheel = null,
        Func<int, bool>? onXButton = null)
    {
        _window = window;
        _rootHwnd = WindowNative.GetWindowHandle(window);
        _subclassId = ++_nextSubclassId;
        _onHorizontalWheel = onHorizontalWheel;
        _onXButton = onXButton;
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

        if (msg == WmDestroy)
        {
            UnhookSingleHwnd(hwnd);
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == WmXButtonDown && _onXButton != null)
        {
            var btn = (int)(((ulong)wParam >> 16) & 0xFFFF);
            if (btn is 1 or 2 && _onXButton(btn))
                return 1;
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        if (msg == WmMouseHWheel && _onHorizontalWheel != null)
        {
            var delta = unchecked((short)(((ulong)wParam >> 16) & 0xFFFF));
            var sx = unchecked((short)((long)lParam & 0xFFFF));
            var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
            if (delta != 0 && _onHorizontalWheel(delta, new Point(sx, sy)))
                return 0;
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
}
