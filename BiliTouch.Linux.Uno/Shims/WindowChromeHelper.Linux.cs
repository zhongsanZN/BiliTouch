using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BiliTouch.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// Linux/X11 与跨平台窗口壳层适配（100% 同签名对齐原版 WindowChromeHelper）：
/// - 完整接入 X11WindowInterop：真隐藏 XUnmapWindow、真激活 _NET_ACTIVE_WINDOW、真居中与 DPI 换算、
///   _MOTIF_WM_HINTS 无边框、顶部空白区 _NET_WM_MOVERESIZE 拖拽与双击最大化/还原。
/// </summary>
public static class WindowChromeHelper
{
    private sealed class DragState
    {
        public Window Window = null!;
        public FrameworkElement Root = null!;
        public double CaptionHeightDip;
        public FrameworkElement?[] Excludes = Array.Empty<FrameworkElement?>();
        public bool Installed;
        public bool PointerDown;
        public uint PointerId;
        public Point PressPt;
        public long LastClickTick;
        public Point LastClickPt;
    }

    private sealed class WindowState
    {
        public bool IsCloaked;
        public bool PendingMaximize;
    }

    private static readonly ConditionalWeakTable<Window, WindowState> States = new();
    private static readonly ConditionalWeakTable<FrameworkElement, DragState> DragStates = new();

    public static double GetDpiScale(Window window) => X11WindowInterop.GetEffectiveDpiScale(window);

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
        }
        catch { }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            X11WindowInterop.SetBorderless(window);
            X11WindowInterop.SyncWindowTitleAndPid(window, force: true);
            if (window.Content is FrameworkElement fe)
            {
                RoutedEventHandler? onLoaded = null;
                onLoaded = (_, _) =>
                {
                    fe.Loaded -= onLoaded;
                    X11WindowInterop.SetBorderless(window);
                    X11WindowInterop.SyncWindowTitleAndPid(window, force: true);
                };
                fe.Loaded += onLoaded;
            }
        }
    }

    public static void SetImmersiveDarkMode(Window window, bool dark) { }
    public static void SetTransitionsDisabled(Window window, bool disabled) { }
    public static void SetLayeredOpacity(Window window, byte? alpha) { }

    public static void PlaceBehindWindow(Window window, Window frontWindow)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        if (States.TryGetValue(window, out var st) && st.IsCloaked) return;
        X11WindowInterop.PlaceBehindWindow(window, frontWindow);
    }

    public static bool SetCloaked(Window window, bool cloaked)
    {
        var st = States.GetOrCreateValue(window);
        st.IsCloaked = cloaked;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return false;

        if (cloaked)
        {
            // 记录隐藏前是否要求最大化，避免 XUnmap 后 KWin 丢弃待处理的 MAXIMIZED 状态
            st.PendingMaximize = X11WindowInterop.IsMaximized(window)
                || (window.GetType().Name == "PlayerWindow" && CoreSvc.Settings.PlayerDefaultMaximized);
            X11WindowInterop.HideWindow(window);
        }
        else
        {
            var wantMax = st.PendingMaximize
                || (window.GetType().Name == "PlayerWindow"
                    && (CoreSvc.Settings.PlayerDefaultMaximized
                        || window.AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }));
            st.PendingMaximize = false;
            X11WindowInterop.ShowAndActivateWindow(window, requestMaximize: wantMax);
        }
        // X11 cannot stage an invisible DWM window. Preserve the old hide/show
        // operations but signal the shared caller to use its non-DWM fallback.
        return false;
    }

    public static bool TryShowCloakedAtTop(Window window) => false;

    public static void ShowNoActivate(Window window)
    {
        // Linux X11 无 DWMWA_CLOAK：若窗口当前处于隐身态，绝不提前 Map/Activate 抢焦点或盖住主窗
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
            && States.TryGetValue(window, out var st) && st.IsCloaked)
        {
            return;
        }
        try { window.Activate(); } catch { }
    }

    public static void PlaceAtTopNoActivate(Window window)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (States.TryGetValue(window, out var st) && st.IsCloaked) return;
            X11WindowInterop.ShowAndActivateWindow(window);
        }
    }

    public static void BringToFrontAtomic(Window window)
    {
        var st = States.GetOrCreateValue(window);
        st.IsCloaked = false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var wantMax = st.PendingMaximize
                || (window.GetType().Name == "PlayerWindow"
                    && (CoreSvc.Settings.PlayerDefaultMaximized
                        || window.AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }));
            st.PendingMaximize = false;
            X11WindowInterop.ShowAndActivateWindow(window, requestMaximize: wantMax);
        }
        try { window.Activate(); } catch { }
    }

    public static void ApplyInitialDipSizeAndCenter(Window window, double dipWidth, double dipHeight)
    {
        void ApplyNow()
        {
            try
            {
                var scale = GetDpiScale(window);
                var pxW = Math.Max(360, (int)Math.Round(dipWidth * scale));
                var pxH = Math.Max(320, (int)Math.Round(dipHeight * scale));

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                    && X11WindowInterop.TryGetWorkArea(out _, out _, out var workW, out var workH))
                {
                    // 当请求的逻辑初始尺寸本身已占满当前屏幕工作区（如 3200x2136 @ 250% 下 1280x800 DIP）时：
                    // 先设定清晰的居中浮窗还原尺寸，再最大化铺满工作区，避免顶边残留 5~10px 缝且保证点「还原」可明显缩回浮窗
                    if (pxW >= workW && pxH >= workH - 32 && window.GetType().Name is "MainWindow" or "PlayerWindow")
                    {
                        var floatW = Math.Max(840, (int)Math.Round(workW * 0.88));
                        var floatH = Math.Max(600, (int)Math.Round(workH * 0.88));
                        X11WindowInterop.MoveAndResizeCentered(window, floatW, floatH);
                        var st = States.GetOrCreateValue(window);
                        if (st.IsCloaked)
                            st.PendingMaximize = true;
                        else
                            X11WindowInterop.SetMaximized(window, true);
                        return;
                    }

                    if (pxW > workW) pxW = workW;
                    if (pxH > workH) pxH = workH;
                    if (!X11WindowInterop.MoveAndResizeCentered(window, pxW, pxH))
                        window.AppWindow?.Resize(new SizeInt32(pxW, pxH));
                }
                else
                {
                    window.AppWindow?.Resize(new SizeInt32(pxW, pxH));
                }
            }
            catch { }
        }

        ApplyNow();

        if (window.Content is FrameworkElement fe && fe.XamlRoot == null)
        {
            RoutedEventHandler? onLoaded = null;
            onLoaded = (_, _) =>
            {
                fe.Loaded -= onLoaded;
                // 若窗体已被显式最大化，不再覆盖为居中浮窗尺寸
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && X11WindowInterop.IsMaximized(window))
                    return;
                ApplyNow();
            };
            fe.Loaded += onLoaded;
        }
    }

    public static void ResizeClientDip(Window window, double dipWidth, double dipHeight)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow == null) return;
            var scale = GetDpiScale(window);
            appWindow.Resize(new SizeInt32(
                Math.Max(1, (int)Math.Round(dipWidth * scale)),
                Math.Max(1, (int)Math.Round(dipHeight * scale))));
        }
        catch { }
    }

    public static void SetMinDipSize(Window window, double minDipWidth, double minDipHeight)
    {
        try
        {
            if (window.AppWindow?.Presenter is OverlappedPresenter p && p.State != OverlappedPresenterState.Maximized)
            {
                var scale = GetDpiScale(window);
                p.PreferredMinimumWidth = (int)Math.Round(minDipWidth * scale);
                p.PreferredMinimumHeight = (int)Math.Round(minDipHeight * scale);
            }
        }
        catch { }
    }

    public static void UpdateCaptionDragRectangles(Window window, FrameworkElement root, double captionHeightDip, params FrameworkElement?[] excludeElements)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        if (root == null) return;

        var host = window.Content as FrameworkElement ?? root;
        var ds = DragStates.GetOrCreateValue(host);
        ds.Window = window;
        ds.Root = root;
        // MainWindow 传入 CaptionHeightDip=20，实测顶部空白区可达 44 DIP（且我们严格排除了全部交互控件与 excludeElements）
        ds.CaptionHeightDip = Math.Max(captionHeightDip, 42);
        ds.Excludes = excludeElements;

        if (ds.Installed) return;
        ds.Installed = true;

        host.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => OnCaptionPointerPressed(ds, host, e)), handledEventsToo: false);
        host.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => OnCaptionPointerMoved(ds, host, e)), handledEventsToo: false);
        host.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => ds.PointerDown = false), handledEventsToo: true);
        host.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => ds.PointerDown = false), handledEventsToo: true);
    }

    private static void OnCaptionPointerPressed(DragState ds, FrameworkElement host, PointerRoutedEventArgs e)
    {
        try
        {
            var pt = e.GetCurrentPoint(host);
            if (!pt.Properties.IsLeftButtonPressed) return;
            if (!IsInCaptionDragArea(ds, host, pt.Position, e.OriginalSource as DependencyObject))
                return;

            var now = Environment.TickCount64;
            if (now - ds.LastClickTick <= 360
                && Math.Abs(pt.Position.X - ds.LastClickPt.X) <= 10
                && Math.Abs(pt.Position.Y - ds.LastClickPt.Y) <= 10)
            {
                ds.LastClickTick = 0;
                ds.PointerDown = false;
                var isMax = X11WindowInterop.IsMaximized(ds.Window);
                X11WindowInterop.SetMaximized(ds.Window, !isMax);
                e.Handled = true;
                return;
            }

            ds.LastClickTick = now;
            ds.LastClickPt = pt.Position;
            ds.PointerDown = true;
            ds.PointerId = e.Pointer.PointerId;
            ds.PressPt = pt.Position;
        }
        catch { }
    }

    private static void OnCaptionPointerMoved(DragState ds, FrameworkElement host, PointerRoutedEventArgs e)
    {
        if (!ds.PointerDown || e.Pointer.PointerId != ds.PointerId) return;
        try
        {
            var pt = e.GetCurrentPoint(host);
            if (!pt.Properties.IsLeftButtonPressed)
            {
                ds.PointerDown = false;
                return;
            }

            var dx = pt.Position.X - ds.PressPt.X;
            var dy = pt.Position.Y - ds.PressPt.Y;
            if (dx * dx + dy * dy < 16) return; // 超过 4 DIP 触发原生 WM 拖拽，避免误触双击

            ds.PointerDown = false;
            X11WindowInterop.BeginMoveDrag(ds.Window);
            e.Handled = true;
        }
        catch
        {
            ds.PointerDown = false;
        }
    }

    private static bool IsInCaptionDragArea(DragState ds, FrameworkElement host, Point pos, DependencyObject? source)
    {
        var uiScale = host is BiliTouch.WinUI.Controls.ScaleLayoutHost slh ? slh.ScaleFactor : 1.0;
        var capLimit = ds.CaptionHeightDip * uiScale;
        if (pos.Y < 0 || pos.Y > capLimit) return false;

        // 若命中任何可交互控件或其子元素，放行给控件自身
        var cur = source;
        while (cur != null && !ReferenceEquals(cur, host))
        {
            if (cur is ButtonBase
                or TextBox
                or PasswordBox
                or RichEditBox
                or AutoSuggestBox
                or Selector
                or Slider
                or ToggleSwitch
                or ScrollBar
                or MenuBarItem
                or NavigationViewItemBase)
            {
                return false;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }

        // 避让显式排除的顶栏控件区域（三键、搜索框、操作栏、超级岛胶囊等）
        foreach (var ex in ds.Excludes)
        {
            if (ex == null || ex.Visibility != Visibility.Visible || ex.ActualWidth <= 0 || ex.ActualHeight <= 0)
                continue;
            try
            {
                var bounds = ex.TransformToVisual(host).TransformBounds(new Rect(0, 0, ex.ActualWidth, ex.ActualHeight));
                if (bounds.Contains(pos)) return false;
            }
            catch { }
        }

        return true;
    }
}
