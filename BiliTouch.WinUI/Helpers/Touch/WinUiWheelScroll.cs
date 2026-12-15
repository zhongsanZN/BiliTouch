using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BiliTouch.Helpers;
using BiliTouch.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT.Interop;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// WinUI 3 全站统一竖向滚轮 / 老式非精密触控板平滑滚动引擎：
/// - 精密触控板（PTP）竖向双指走系统原生 120Hz DirectManipulation，不触发 WM_MOUSEWHEEL，完全零干预；
/// - 老式笔记本 Synaptics/ELAN 触控板及鼠标滚轮经 WM_MOUSEWHEEL / WM_POINTERWHEEL 由此接管，
///   按 WheelScrollPhysics 线性换算并接入设置页 TouchpadFeedSensitivity (25%~175%)，
///   以 CompositionTarget.Rendering 120Hz 指数逼近驱动 ScrollViewer.ChangeView(disableAnimation: true)，
///   彻底根治老式触控板在 WinUI 3 ScrollViewer 下“一滑飞到底”与灵敏度滑块无效问题。
/// </summary>
public static class WinUiWheelScroll
{
    private const uint SpiGetWheelScrollLines = 0x0068;
    private const int PrecisionIdleMs = 90;

    public static readonly DependencyProperty ExcludedProperty =
        DependencyProperty.RegisterAttached("Excluded", typeof(bool), typeof(WinUiWheelScroll), new PropertyMetadata(false));

    public static bool GetExcluded(DependencyObject obj) => (bool)obj.GetValue(ExcludedProperty);
    public static void SetExcluded(DependencyObject obj, bool value) => obj.SetValue(ExcludedProperty, value);

    private sealed class Motion
    {
        public readonly WheelScrollPhysics.StreamState Stream = new();
        public double Current;
        public double Target;
        public double EnvelopeMin;
        public double EnvelopeMax;
        public long LastFrameTicks;
        public long LastInputTicks;
        public bool Active;
        public bool IsContinuous;
        public bool HookedLifecycle;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, Motion> Motions = new();
    private static readonly List<ScrollViewer> Active = new();
    private static bool _rendering;
    private static long _cachedLinesTick;
    private static int _cachedScrollLines = 3;

    /// <summary>
    /// 在 Win32 WM_MOUSEWHEEL / WM_POINTERWHEEL 层拦截并处理竖向滚动。
    /// 返回 true 表示已接管并吞掉原生消息；返回 false 表示交还 WinUI 原生处理（如弹窗、视频区调音量、顶部下拉刷新等）。
    /// </summary>
    public static bool TryHandleWindowWheel(Window window, int rawDelta, Point screenPoint)
    {
        if (rawDelta == 0) return false;
        if (window.Content is not FrameworkElement root || root.XamlRoot == null) return false;

        // 存在可交互弹层（ComboBox 下拉、MenuFlyout、ContentDialog、TeachingTip 等）时交给原生处理，绝不穿透滚背景页
        if (HasInteractiveOpenPopup(root.XamlRoot)) return false;

        if (!TryScreenToClientDip(window, screenPoint, out var clientDip)) return false;

        var target = ResolveVerticalScrollTarget(root, clientDip, rawDelta);
        if (target == null) return false;

        return HandleScrollViewerWheel(target, rawDelta);
    }

    private static bool HasInteractiveOpenPopup(XamlRoot xamlRoot)
    {
        try
        {
            var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
            for (var i = 0; i < popups.Count; i++)
            {
                var p = popups[i];
                if (!p.IsOpen || p.Child == null) continue;
                if (p.Child is UIElement ui && ui.Visibility == Visibility.Visible && ui.IsHitTestVisible)
                {
                    // 忽略无交互的 ToolTip
                    if (ui is ToolTip) continue;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static ScrollViewer? ResolveVerticalScrollTarget(FrameworkElement root, Point clientDip, int rawDelta)
    {
        IEnumerable<UIElement> hits;
        try
        {
            hits = VisualTreeHelper.FindElementsInHostCoordinates(clientDip, root, includeAllElements: false);
        }
        catch
        {
            return null;
        }

        ScrollViewer? candidate = null;
        foreach (var el in hits)
        {
            if (IsExcludedElement(el))
                return null;

            if (el is ScrollViewer sv && IsEligibleVerticalScrollViewer(sv))
            {
                // 已在顶部继续向上滚时放行给 WinUiModuleGestures（支持滚轮拉出顶部下拉刷新）
                if (rawDelta > 0 && sv.VerticalOffset <= 0.5)
                {
                    Cancel(sv);
                    return null;
                }

                // 若当前 ScrollViewer 在该方向仍有余量则优先命中它；否则继续向外找外层可滚 ScrollViewer
                var canMove = rawDelta < 0
                    ? sv.VerticalOffset < sv.ScrollableHeight - 0.5
                    : sv.VerticalOffset > 0.5;
                if (canMove)
                    return sv;

                candidate ??= sv;
            }
        }

        // 若唯一命中的 ScrollViewer 已经滚到底且继续向下滚，直接接管为边界无操作（防止穿透误滚其他区域）
        return candidate;
    }

    private static bool IsExcludedElement(UIElement el)
    {
        if (GetExcluded(el)) return true;

        // 避开原生使用滚轮的交互控件与大图缩放画廊（内联态评论图允许父级评论流滚轮，分屏/独窗态留给缩放）
        if (el is ComboBox or Slider or NumberBox or DatePicker or TimePicker or CalendarView or CalendarDatePicker)
            return true;

        if (el is WinUiInlineImageGallery gallery && !gallery.IsInline)
            return true;

        if (el is TextBox tb && (tb.AcceptsReturn || tb.TextWrapping != TextWrapping.NoWrap))
            return true;

        return false;
    }

    private static bool IsEligibleVerticalScrollViewer(ScrollViewer sv)
    {
        if (sv.Visibility != Visibility.Visible || !sv.IsLoaded) return false;
        if (ReferenceEquals(sv.Tag, WinUiHorizontalSwipe.PagerTagMarker)) return false;
        if (sv.VerticalScrollMode == ScrollMode.Disabled) return false;
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return false;
        return sv.ScrollableHeight > 0.5;
    }

    public static bool HandleExternalWheel(ScrollViewer viewer, int rawDelta) =>
        rawDelta != 0 && IsEligibleVerticalScrollViewer(viewer) && HandleScrollViewerWheel(viewer, rawDelta);

    private static bool HandleScrollViewerWheel(ScrollViewer viewer, int rawDelta)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var nowMs = Environment.TickCount64;
        var motion = Motions.GetOrCreateValue(viewer);

        if (!motion.HookedLifecycle)
        {
            motion.HookedLifecycle = true;
            viewer.Unloaded += OnViewerUnloaded;
            viewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnViewerPointerPressed), handledEventsToo: true);
        }

        var step = WheelScrollPhysics.ComputeStep(
            motion.Stream,
            rawDelta,
            nowMs,
            CoreSvc.Settings.TouchpadFeedSensitivity,
            GetSystemWheelScrollLines(),
            viewer.ViewportHeight,
            IsReportedTouchpad());

        if (Math.Abs(step.PixelDelta) < 0.001) return true;

        var currentOffset = viewer.VerticalOffset;
        if (!motion.Active)
        {
            motion.Current = motion.Target = motion.EnvelopeMin = motion.EnvelopeMax = currentOffset;
            motion.LastFrameTicks = nowTicks;
            motion.Active = true;
            Active.Add(viewer);
        }
        else if (WasMovedExternally(viewer, motion))
        {
            motion.Current = motion.Target = motion.EnvelopeMin = motion.EnvelopeMax = currentOffset;
        }
        else if (step.DirectionReversed)
        {
            // 反向滚动立刻截断残余过冲，避免先飘完旧方向再回头
            motion.Target = motion.Current;
            motion.EnvelopeMin = Math.Min(currentOffset, motion.Current);
            motion.EnvelopeMax = Math.Max(currentOffset, motion.Current);
        }

        motion.IsContinuous = step.IsContinuous;
        motion.Target = Math.Clamp(motion.Target + step.PixelDelta, 0.0, viewer.ScrollableHeight);
        motion.EnvelopeMin = Math.Min(motion.EnvelopeMin, Math.Min(motion.Current, motion.Target));
        motion.EnvelopeMax = Math.Max(motion.EnvelopeMax, Math.Max(motion.Current, motion.Target));
        motion.LastInputTicks = nowTicks;

        if (!_rendering)
        {
            _rendering = true;
            CompositionTarget.Rendering += OnRendering;
        }
        return true;
    }

    private static void OnRendering(object? sender, object e)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        for (var i = Active.Count - 1; i >= 0; i--)
        {
            var viewer = Active[i];
            if (!Motions.TryGetValue(viewer, out var motion) || !viewer.IsLoaded || viewer.Visibility != Visibility.Visible || WasMovedExternally(viewer, motion))
            {
                Cancel(viewer);
                continue;
            }

            var dt = Stopwatch.GetElapsedTime(motion.LastFrameTicks, nowTicks).TotalSeconds;
            motion.LastFrameTicks = nowTicks;
            var maxScroll = viewer.ScrollableHeight;
            motion.Target = Math.Clamp(motion.Target, 0.0, maxScroll);
            motion.Current = Math.Clamp(motion.Current, 0.0, maxScroll);

            if (Math.Abs(motion.Target - motion.Current) < 0.01)
            {
                if (!motion.IsContinuous ||
                    Stopwatch.GetElapsedTime(motion.LastInputTicks, nowTicks).TotalMilliseconds >= PrecisionIdleMs)
                {
                    Stop(viewer);
                }
                continue;
            }

            // 基于本引擎维护的权威 Current 逐帧平滑推进（绝不受 WinUI ChangeView 异步滞后 1~2 帧回读干扰）
            var next = WheelScrollPhysics.AdvanceOffset(motion.Current, motion.Target, dt, motion.IsContinuous);
            motion.Current = next;
            motion.EnvelopeMin = Math.Min(motion.EnvelopeMin, next);
            motion.EnvelopeMax = Math.Max(motion.EnvelopeMax, next);
            viewer.ChangeView(null, next, null, disableAnimation: true);

            if (!motion.IsContinuous && Math.Abs(motion.Target - next) < 0.01)
                Stop(viewer);
        }
    }

    // 仅当外部（拖拽滚动条 / 快捷键 Home/End / 代码置顶）把偏移带离本次手势包络区间超过 24px 时才中止，
    // 彻底杜绝 WinUI 3 ChangeView 异步落后 1~2 帧时误杀中途惯性导致的“时快时慢布朗运动”。
    private static bool WasMovedExternally(ScrollViewer viewer, Motion motion)
    {
        var actual = viewer.VerticalOffset;
        return actual < motion.EnvelopeMin - 24.0 || actual > motion.EnvelopeMax + 24.0;
    }

    public static void Cancel(ScrollViewer viewer)
    {
        if (Motions.TryGetValue(viewer, out var motion))
        {
            motion.Current = motion.Target = motion.EnvelopeMin = motion.EnvelopeMax = viewer.VerticalOffset;
            motion.IsContinuous = false;
            motion.Stream.Reset();
        }
        Stop(viewer);
    }

    private static void Stop(ScrollViewer viewer)
    {
        if (Motions.TryGetValue(viewer, out var motion))
            motion.Active = false;
        Active.Remove(viewer);
        if (_rendering && Active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            _rendering = false;
        }
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv) Cancel(sv);
    }

    private static void OnViewerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ScrollViewer sv) Cancel(sv);
    }

    private static int GetSystemWheelScrollLines()
    {
        var now = Environment.TickCount64;
        if (_cachedLinesTick != 0 && now - _cachedLinesTick < 5000)
            return _cachedScrollLines;
        _cachedLinesTick = now;
        try
        {
            uint lines = 3;
            if (SystemParametersInfo(SpiGetWheelScrollLines, 0, ref lines, 0))
                _cachedScrollLines = lines == uint.MaxValue ? -1 : (int)Math.Clamp(lines, 1u, 10u);
        }
        catch
        {
            _cachedScrollLines = 3;
        }
        return _cachedScrollLines;
    }

    private static bool IsReportedTouchpad()
    {
        try
        {
            return GetCurrentInputMessageSource(out var source) && source.DeviceType == 0x10;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryScreenToClientDip(Window window, Point screenPoint, out Point clientDip)
    {
        clientDip = default;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return false;
            var pt = new NativePoint { X = (int)Math.Round(screenPoint.X), Y = (int)Math.Round(screenPoint.Y) };
            if (!ScreenToClient(hwnd, ref pt)) return false;
            var dpi = Math.Max(0.25, WindowChromeHelper.GetDpiScale(window));
            clientDip = new Point(pt.X / dpi, pt.Y / dpi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource { public uint DeviceType, OriginId; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref uint pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);
}
