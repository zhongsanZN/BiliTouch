using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 1:1 复刻原版 WPF FluentWindow + DwmInterop 的窗口壳层能力：
/// - 正确按当前显示器 DPI 换算物理像素（杜绝高 DPI 下 1280x800 被缩小成 640x400 DIP）
/// - 初始尺寸夹取到鼠标所在显示器的工作区并居中
/// - TitleBarHeightOption.Collapsed 隐藏系统标题栏与三键，将顶部空白区域交给系统处理窗口拖动和双击
/// - DWM 圆角 + 深浅色沉浸属性 + 桌面/平板最小宽度约束
/// </summary>
public static class WindowChromeHelper
{
    private const int DwmwaTransitionsForceDisabled = 3;
    private const int DwmwaCloak = 13;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int SwShowNoActivate = 4;
    private const int DwmWcpRound = 2;
    private const int MonitorDefaultToNearest = 2;
    private const uint MdtEffectiveDpi = 0;
    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000L;
    private const uint LwaAlpha = 0x00000002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public RectStruct rcMonitor;
        public RectStruct rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct pt);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PointStruct pt, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RectStruct rect, int flags);

    internal static bool TryGetWorkArea(RectInt32 bounds, out RectInt32 work, out double scale)
    {
        work = default;
        scale = 1;
        var rect = new RectStruct
        {
            Left = bounds.X, Top = bounds.Y,
            Right = bounds.X + bounds.Width, Bottom = bounds.Y + bounds.Height
        };
        var monitor = MonitorFromRect(ref rect, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        var area = info.rcWork;
        work = new RectInt32(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
        if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpi, out _) == 0 && dpi > 0)
            scale = dpi / 96.0;
        return work.Width > 0 && work.Height > 0;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, uint dpiType, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static double GetDpiScale(Window window)
    {
        try
        {
            if (window.Content is FrameworkElement fe && fe.XamlRoot != null && fe.XamlRoot.RasterizationScale > 0)
                return fe.XamlRoot.RasterizationScale;
        }
        catch { }

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                var dpi = GetDpiForWindow(hwnd);
                if (dpi > 0) return dpi / 96.0;
            }
        }
        catch { }

        return 1.0;
    }

    /// <summary>启用无系统标题栏的 Win11 现代圆角窗口，配合自绘 WindowButtons 浮层。</summary>
    public static void ConfigureCustomFramelessChrome(Window window)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow != null)
            {
                appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
                appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
            }

            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd != IntPtr.Zero)
            {
                var round = DwmWcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
            }
        }
        catch { }
    }

    public static void SetImmersiveDarkMode(Window window, bool dark)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            var val = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref val, sizeof(int));
        }
        catch { }
    }

    public static void SetTransitionsDisabled(Window window, bool disabled)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            var val = disabled ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref val, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// 控制顶层窗口的 DWM 合成透明度（用于新窗预渲染期间 alpha=0 彻底隐身，待首帧 GPU 提交后再原子翻亮并移除 WS_EX_LAYERED，
    /// 100% 根治新开 WinUI 3 窗口首帧白/黑闪屏，且不影响后续 SwapChainPanel 硬件直出）。
    /// </summary>
    public static void SetLayeredOpacity(Window window, byte? alpha)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            var ex = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            if (alpha.HasValue)
            {
                if ((ex & WsExLayered) == 0)
                    SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(ex | WsExLayered));
                SetLayeredWindowAttributes(hwnd, 0, alpha.Value, LwaAlpha);
            }
            else if ((ex & WsExLayered) != 0)
            {
                SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
                SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(ex & ~WsExLayered));
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
        }
        catch { }
    }

    // 已停靠的窗口保持原来的最大化/还原状态，合并显示与 Z 序更新。
    public static bool TryShowCloakedAtTop(Window window)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            return hwnd != IntPtr.Zero &&
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        }
        catch { return false; }
    }

    /// <summary>将窗口置于指定窗口正后方且不抢占焦点（供一镜到底后台预渲染用）。</summary>
    public static void PlaceBehindWindow(Window window, Window frontWindow)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            var frontHwnd = WindowNative.GetWindowHandle(frontWindow);
            if (hwnd == IntPtr.Zero || frontHwnd == IntPtr.Zero || hwnd == frontHwnd) return;
            SetWindowPos(hwnd, frontHwnd, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch { }
    }

    /// <summary>
    /// 使用 DWMWA_CLOAK 在不改动 WS_EX_LAYERED / 不重建 DirectComposition 交换链的前提下隐身预渲染窗口，
    /// 彻底根治解除 WS_EX_LAYERED + SWP_FRAMECHANGED 造成的 1 帧白/黑闪屏！
    /// </summary>
    public static bool SetCloaked(Window window, bool cloaked)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return false;
            var val = cloaked ? 1 : 0;
            return DwmSetWindowAttribute(hwnd, DwmwaCloak, ref val, sizeof(int)) >= 0;
        }
        catch { return false; }
    }

    /// <summary>不抢占焦点显示窗口（配合 DWMWA_CLOAK 在后台完成原生 GPU 渲染首帧，零任务栏闪烁）。</summary>
    public static void ShowNoActivate(Window window)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, SwShowNoActivate);
        }
        catch { }
    }

    /// <summary>将窗口置于顶层但不触发系统激活重绘（供 DWMWA_CLOAK 解除前原子置顶）。</summary>
    public static void PlaceAtTopNoActivate(Window window)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch { }
    }

    /// <summary>单帧原子置顶并激活窗口（配合 DWMWA_CLOAK 解除实现零闪烁交接）。</summary>
    public static void BringToFrontAtomic(Window window)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    /// <summary>
    /// 按逻辑 DIP 尺寸设置客户区大小，自动按鼠标所在显示器 DPI 换算物理像素并夹取到工作区后居中。
    /// </summary>
    public static void ApplyInitialDipSizeAndCenter(Window window, double dipWidth, double dipHeight)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow == null) return;

            var hwnd = WindowNative.GetWindowHandle(window);
            IntPtr mon = IntPtr.Zero;
            if (GetCursorPos(out var cur))
                mon = MonitorFromPoint(cur, MonitorDefaultToNearest);
            if (mon == IntPtr.Zero && hwnd != IntPtr.Zero)
                mon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);

            double scale = 1.0;
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, MdtEffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0)
                scale = dpiX / 96.0;
            else
                scale = GetDpiScale(window);

            var pxW = (int)Math.Round(dipWidth * scale);
            var pxH = (int)Math.Round(dipHeight * scale);

            var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
            {
                var workW = Math.Max(320, mi.rcWork.Right - mi.rcWork.Left);
                var workH = Math.Max(320, mi.rcWork.Bottom - mi.rcWork.Top);
                int margin = (int)Math.Ceiling(12 * scale);
                int maxW = Math.Max(1, workW - 2 * margin), maxH = Math.Max(1, workH - 2 * margin);
                appWindow.ResizeClient(new SizeInt32(Math.Min(pxW, maxW), Math.Min(pxH, maxH)));
                var actual = appWindow.Size;
                if (actual.Width > maxW || actual.Height > maxH)
                {
                    appWindow.Resize(new SizeInt32(Math.Min(actual.Width, maxW), Math.Min(actual.Height, maxH)));
                    actual = appWindow.Size;
                }
                var x = mi.rcWork.Left + Math.Max(0, (workW - actual.Width) / 2);
                var y = mi.rcWork.Top + Math.Max(0, (workH - actual.Height) / 2);
                appWindow.Move(new PointInt32(x, y));
            }
            else
            {
                appWindow.ResizeClient(new SizeInt32(pxW, pxH));
            }
        }
        catch { }
    }

    /// <summary>按逻辑 DIP 设置客户区大小（供响应测试/自动化截帧用）。</summary>
    public static void ResizeClientDip(Window window, double dipWidth, double dipHeight)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow == null) return;
            var scale = GetDpiScale(window);
            appWindow.ResizeClient(new SizeInt32(
                Math.Max(1, (int)Math.Round(dipWidth * scale)),
                Math.Max(1, (int)Math.Round(dipHeight * scale))));
        }
        catch { }
    }

    /// <summary>按逻辑 DIP 设置窗口最小尺寸（1:1 对齐 FluentWindow.EffectiveMinWidth）。</summary>
    public static void SetMinDipSize(Window window, double minDipWidth, double minDipHeight)
    {
        try
        {
            if (window.AppWindow?.Presenter is OverlappedPresenter p && p.State != OverlappedPresenterState.Maximized)
            {
                var scale = GetDpiScale(window);
                var width = (int)Math.Round(minDipWidth * scale);
                var height = (int)Math.Round(minDipHeight * scale);
                var mon = MonitorFromWindow(WindowNative.GetWindowHandle(window), MonitorDefaultToNearest);
                var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
                {
                    int inset = 2 * (int)Math.Ceiling(12 * scale);
                    width = Math.Min(width, Math.Max(1, mi.rcWork.Right - mi.rcWork.Left - inset));
                    height = Math.Min(height, Math.Max(1, mi.rcWork.Bottom - mi.rcWork.Top - inset));
                }
                if (p.PreferredMinimumWidth != width) p.PreferredMinimumWidth = width;
                if (p.PreferredMinimumHeight != height) p.PreferredMinimumHeight = height;
            }
        }
        catch { }
    }

    /// <summary>
    /// 设置顶部窗口拖动矩形，自动挖空所有交互控件区域（WindowButtons、TabletTopActions 等），
    /// 保证顶部不占布局高度且不吞掉任何按钮/输入框点击。
    /// </summary>
    public static void UpdateCaptionDragRectangles(Window window, FrameworkElement root, double captionHeightDip, params FrameworkElement?[] excludeElements)
    {
        try
        {
            var tb = window.AppWindow?.TitleBar;
            var host = window.Content as FrameworkElement ?? root;
            if (tb == null || host.ActualWidth <= 0) return;
            if (captionHeightDip <= 0 || window.AppWindow!.Presenter.Kind == AppWindowPresenterKind.FullScreen)
            {
                Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(window.AppWindow!.Id)
                    .ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption);
                return;
            }

            var scale = GetDpiScale(window);
            var uiScale = host is BiliTouch.WinUI.Controls.ScaleLayoutHost slh ? slh.ScaleFactor : 1.0;
            var effectiveCapDip = captionHeightDip * uiScale;
            var totalW = (int)Math.Round(host.ActualWidth * scale);
            var capH = Math.Max(1, (int)Math.Round(effectiveCapDip * scale));

            var blocked = new List<(double Left, double Top, double Right, double Bottom)>();
            foreach (var el in excludeElements)
            {
                if (el == null || el.Visibility != Visibility.Visible || el.ActualWidth <= 0 || el.ActualHeight <= 0)
                    continue;
                try
                {
                    var bounds = el.TransformToVisual(host).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                    blocked.Add((bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
                }
                catch { }
            }

            var columns = BiliTouch.Helpers.CaptionGeometry.Build(totalW, capH, scale, blocked);
            var rects = columns.ConvertAll(c => new RectInt32(c.Left, 0, c.Right - c.Left, c.Height));

            tb.SetDragRectangles(rects.ToArray());
        }
        catch { }
    }
}
