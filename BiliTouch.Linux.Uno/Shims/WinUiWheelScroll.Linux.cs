using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>纯物理滚轮步长计算器（与 Windows 原版 1:1 保持完全一致的签名与曲线）。</summary>
public static class WheelScrollPhysics
{
    public const int WheelDelta = 120;
    public const double DipPerLine = 32.0;
    public const double MaxBurstRatio = 1.65;

    public static double ComputeStep(int wheelDelta, int systemScrollLines, double viewportHeight, bool isHighPrecision = false)
    {
        if (wheelDelta == 0) return 0;
        var notches = wheelDelta / (double)WheelDelta;

        if (isHighPrecision)
        {
            var ptpStep = -notches * 96.0;
            var ptpCap = Math.Max(140.0, viewportHeight * 0.42);
            return Math.Clamp(ptpStep, -ptpCap, ptpCap);
        }

        double basePerNotch;
        if (systemScrollLines <= 0)
        {
            basePerNotch = Math.Max(180.0, viewportHeight * 0.72);
        }
        else
        {
            var clampedLines = Math.Clamp(systemScrollLines, 1, 10);
            basePerNotch = clampedLines * DipPerLine;
        }

        var raw = -notches * basePerNotch;
        var cap = Math.Max(120.0, Math.Min(basePerNotch * MaxBurstRatio, viewportHeight * 0.65));
        return Math.Clamp(raw, -cap, cap);
    }

    public static double Advance(double current, double target, double dtSeconds, double rate = 18.0)
    {
        var diff = target - current;
        if (Math.Abs(diff) < 0.35) return target;
        var alpha = 1.0 - Math.Exp(-rate * Math.Clamp(dtSeconds, 0.001, 0.05));
        return current + diff * alpha;
    }
}

/// <summary>
/// Linux/Uno X11 原生平滑滚轮接管引擎（1:1 同签名替代 Win32 版 WinUiWheelScroll）：
/// - 彻底移除 Win32 ScreenToClient / SystemParametersInfo，直接消费客户端 DIP 坐标；
/// - 120Hz CompositionTarget.Rendering 指数平滑追赶，每格 ~96 DIP（3 行）手感对齐 Windows；
/// - 精确处理 Uno 默认 ScrollViewer 步长偏小与设置页闭合 ComboBox/Slider/卡片吞滚轮问题：
///   若子控件已吞掉事件但 ScrollViewer 位移为 0（如设置页控件），补足 100% 步长；
///   若 Uno ScrollViewer 已微移小步长，仅补齐差额避免双重滚动；
///   视频舞台（Excluded）、超级岛下拉、已展开弹窗内的滚轮完全透传不干扰。
/// </summary>
public static class WinUiWheelScroll
{
    public static readonly DependencyProperty ExcludedProperty =
        DependencyProperty.RegisterAttached("Excluded", typeof(bool), typeof(WinUiWheelScroll), new PropertyMetadata(false));

    public static void SetExcluded(DependencyObject element, bool value) => element.SetValue(ExcludedProperty, value);
    public static bool GetExcluded(DependencyObject element) => (bool)element.GetValue(ExcludedProperty);

    private sealed class ScrollTrack
    {
        public required WeakReference<ScrollViewer> Viewer;
        public double Target;
        public double LastObservedOffset;
        public long LastInputTick;
        public bool Active;
    }

    private static readonly List<ScrollTrack> Tracks = new();
    private static bool _renderingHooked;
    private static long _lastRenderTicks;

    public static bool TryHandleWindowWheel(Window window, int delta, Point dipPoint)
        => TryHandleWindowWheelCore(window, delta, dipPoint, originalSource: null, alreadyHandled: false, isTouchpad: false);

    public static bool HandleExternalWheel(ScrollViewer viewer, int rawDelta)
        => rawDelta != 0 && IsVerticallyScrollable(viewer)
           && ApplySmoothStep(viewer, rawDelta, isTouchpad: false, alreadyHandled: false, swallowCheckSource: null);

    internal static bool TryHandleWheelEvent(Window window, PointerRoutedEventArgs e, Point dipPoint, int delta, bool isTouchpad)
    {
        var source = e.OriginalSource as DependencyObject;
        if (IsExcludedBySelfOrAncestor(source))
            return false;
        if (IsInsideIslandHome(source))
            return false;
        return TryHandleWindowWheelCore(window, delta, dipPoint, source, e.Handled, isTouchpad);
    }

    private static bool TryHandleWindowWheelCore(
        Window window,
        int delta,
        Point dipPoint,
        DependencyObject? originalSource,
        bool alreadyHandled,
        bool isTouchpad)
    {
        if (delta == 0 || window.Content is not FrameworkElement root || root.XamlRoot == null)
            return false;

        // 打开中的弹窗（如 ComboBox 下拉、Flyout、Emoji 面板）：
        // 若滚轮落在弹窗内，放行给弹窗自身滚动；若落在弹窗外，不穿透滚背景
        if (HasOpenInteractivePopup(root.XamlRoot, dipPoint, out var popupViewer))
        {
            if (popupViewer == null) return false;
            if (alreadyHandled) return false;
            return ApplySmoothStep(popupViewer, delta, isTouchpad, alreadyHandled: false, swallowCheckSource: originalSource);
        }

        var sv = FindScrollableViewer(root, dipPoint, originalSource, delta, out var hitExcluded);
        if (hitExcluded || sv == null)
            return false;

        return ApplySmoothStep(sv, delta, isTouchpad, alreadyHandled, originalSource);
    }

    private static bool ApplySmoothStep(
        ScrollViewer sv,
        int delta,
        bool isTouchpad,
        bool alreadyHandled,
        DependencyObject? swallowCheckSource)
    {
        var viewportH = sv.ViewportHeight > 1 ? sv.ViewportHeight : (sv.ActualHeight > 1 ? sv.ActualHeight : 600.0);
        var highPrec = isTouchpad || (Math.Abs(delta) < WheelScrollPhysics.WheelDelta && Math.Abs(delta) > 0);
        var fullStep = WheelScrollPhysics.ComputeStep(delta, GetSystemWheelScrollLines(), viewportH, highPrec);
        if (Math.Abs(fullStep) < 0.5) return false;

        var now = Environment.TickCount64;
        var track = GetOrCreateTrack(sv);
        var cur = sv.VerticalOffset;

        double effectiveStep = fullStep;
        if (alreadyHandled)
        {
            // 若命中了闭合 ComboBox / Slider / ToggleSwitch / Button 等拦截了事件但未滚动容器的控件，补全 100% 步长；
            // 否则说明 Uno 默认 ScrollViewer 已移动了一小步（~24–48 DIP），按实际位移差值补齐到目标步长，杜绝双重滚动。
            if (IsControlThatSwallowsWheelWithoutScrolling(swallowCheckSource, sv))
            {
                effectiveStep = fullStep;
            }
            else
            {
                // 估算 Uno 自身已消费的微小步长（若与滚动方向一致且不足目标步长，则只补差额）
                var unoDelta = cur - track.LastObservedOffset;
                var sameDir = (fullStep > 0 && unoDelta > 0.5) || (fullStep < 0 && unoDelta < -0.5);
                if (sameDir && now - track.LastInputTick < 250)
                {
                    var moved = Math.Abs(unoDelta);
                    var want = Math.Abs(fullStep);
                    if (moved >= want * 0.85)
                    {
                        track.LastObservedOffset = cur;
                        track.LastInputTick = now;
                        return false;
                    }
                    effectiveStep = Math.Sign(fullStep) * Math.Max(0, want - moved);
                }
                else
                {
                    // 首格已被 Uno 移动约 ~28 DIP，补齐其余 70% 平滑步长
                    effectiveStep = fullStep * 0.70;
                }
            }
        }

        if (Math.Abs(effectiveStep) < 1.0)
        {
            track.LastObservedOffset = cur;
            track.LastInputTick = now;
            return false;
        }

        // 若外部（触屏拖拽/代码跳转）把位置拉偏较远，或空闲超过 220ms，从当前实际位置重新起算
        if (!track.Active || now - track.LastInputTick > 220 || Math.Abs(cur - track.Target) > viewportH * 0.9)
            track.Target = cur;

        var nextTarget = Math.Clamp(track.Target + effectiveStep, 0, sv.ScrollableHeight);
        if (Math.Abs(nextTarget - cur) < 0.5 && Math.Abs(nextTarget - track.Target) < 0.5)
        {
            track.LastObservedOffset = cur;
            track.LastInputTick = now;
            return false;
        }

        track.Target = nextTarget;
        track.LastInputTick = now;
        track.LastObservedOffset = cur;
        track.Active = true;
        EnsureRenderingHook();
        return true;
    }

    private static bool IsControlThatSwallowsWheelWithoutScrolling(DependencyObject? source, ScrollViewer container)
    {
        for (var cur = source; cur != null && !ReferenceEquals(cur, container); cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ComboBox { IsDropDownOpen: false } or Slider or ToggleSwitch or NumberBox)
                return true;
        }
        return false;
    }

    private static bool IsInsideIslandHome(DependencyObject? source)
    {
        for (var cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is FrameworkElement fe && string.Equals(fe.Name, "IslandHome", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsExcludedBySelfOrAncestor(DependencyObject? d)
    {
        for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (GetExcluded(cur)) return true;
        }
        return false;
    }

    private static bool HasOpenInteractivePopup(XamlRoot xamlRoot, Point dipPoint, out ScrollViewer? popupScrollViewer)
    {
        popupScrollViewer = null;
        try
        {
            var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
            if (popups == null || popups.Count == 0) return false;
            var anyInteractive = false;
            for (var i = popups.Count - 1; i >= 0; i--)
            {
                var p = popups[i];
                if (!p.IsOpen || p.Child == null || p.Child is ToolTip) continue;
                anyInteractive = true;
                if (p.Child is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                {
                    try
                    {
                        var bounds = fe.TransformToVisual(null).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                        if (bounds.Contains(dipPoint))
                        {
                            popupScrollViewer = FindDeepestScrollViewerByBounds(fe, dipPoint, delta: 0);
                            return true;
                        }
                    }
                    catch { }
                }
            }
            return anyInteractive;
        }
        catch { return false; }
    }

    private static ScrollViewer? FindScrollableViewer(
        FrameworkElement root,
        Point dipPt,
        DependencyObject? originalSource,
        int delta,
        out bool hitExcluded)
    {
        hitExcluded = false;

        // 1. 优先从原始命中元素一路向上找最近的可用垂直 ScrollViewer
        if (originalSource != null)
        {
            ScrollViewer? fallbackSameViewer = null;
            for (var cur = originalSource; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (GetExcluded(cur)) { hitExcluded = true; return null; }
                if (cur is ScrollViewer sv && IsVerticallyScrollable(sv))
                {
                    if (CanMove(sv, delta)) return sv;
                    fallbackSameViewer ??= sv;
                }
            }
            if (fallbackSameViewer != null) return fallbackSameViewer;
        }

        // 2. 用坐标命中列表补充（覆盖透明容器/面板间隙）
        try
        {
            ScrollViewer? fallback = null;
            foreach (var hit in VisualTreeHelper.FindElementsInHostCoordinates(dipPt, root, includeAllElements: true))
            {
                for (var cur = (DependencyObject?)hit; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (GetExcluded(cur)) { hitExcluded = true; return null; }
                    if (cur is ScrollViewer sv && IsVerticallyScrollable(sv))
                    {
                        if (CanMove(sv, delta)) return sv;
                        fallback ??= sv;
                    }
                }
            }
            if (fallback != null) return fallback;
        }
        catch { }

        // 3. 最终边界兜底：按视觉树深度找包含当前坐标的最深可见垂直 ScrollViewer
        return FindDeepestScrollViewerByBounds(root, dipPt, delta);
    }

    private static ScrollViewer? FindDeepestScrollViewerByBounds(DependencyObject node, Point dipPt, int delta)
    {
        ScrollViewer? best = null;
        int bestDepth = -1;
        Walk(node, 0);
        return best;

        void Walk(DependencyObject cur, int depth)
        {
            if (GetExcluded(cur)) return;
            if (cur is UIElement ue && ue.Visibility != Visibility.Visible) return;

            if (cur is ScrollViewer sv && IsVerticallyScrollable(sv) && sv.ActualWidth > 1 && sv.ActualHeight > 1)
            {
                try
                {
                    var rect = sv.TransformToVisual(null).TransformBounds(new Rect(0, 0, sv.ActualWidth, sv.ActualHeight));
                    if (rect.Contains(dipPt) && (delta == 0 || CanMove(sv, delta) || best == null))
                    {
                        if (depth >= bestDepth)
                        {
                            best = sv;
                            bestDepth = depth;
                        }
                    }
                }
                catch { }
            }

            var count = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(cur, i), depth + 1);
        }
    }

    private static bool IsVerticallyScrollable(ScrollViewer sv)
    {
        if (sv.Visibility != Visibility.Visible || !sv.IsLoaded) return false;
        if (sv.VerticalScrollMode == ScrollMode.Disabled) return false;
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled) return false;
        return sv.ScrollableHeight > 0.5;
    }

    private static bool CanMove(ScrollViewer sv, int delta)
    {
        if (delta == 0) return sv.ScrollableHeight > 0.5;
        // delta < 0 表示向下滚动（VerticalOffset 增大）
        return delta < 0
            ? sv.VerticalOffset < sv.ScrollableHeight - 0.5
            : sv.VerticalOffset > 0.5;
    }

    private static ScrollTrack GetOrCreateTrack(ScrollViewer sv)
    {
        for (var i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!Tracks[i].Viewer.TryGetTarget(out var existing))
            {
                Tracks.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(existing, sv))
                return Tracks[i];
        }

        var track = new ScrollTrack
        {
            Viewer = new WeakReference<ScrollViewer>(sv),
            Target = sv.VerticalOffset,
            LastObservedOffset = sv.VerticalOffset,
            LastInputTick = Environment.TickCount64,
            Active = false
        };
        Tracks.Add(track);
        return track;
    }

    private static void EnsureRenderingHook()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        _lastRenderTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    private static void OnRendering(object? sender, object e)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_lastRenderTicks, nowTicks).TotalSeconds;
        _lastRenderTicks = nowTicks;

        var anyActive = false;
        for (var i = Tracks.Count - 1; i >= 0; i--)
        {
            var t = Tracks[i];
            if (!t.Viewer.TryGetTarget(out var sv) || !sv.IsLoaded)
            {
                Tracks.RemoveAt(i);
                continue;
            }
            if (!t.Active) continue;

            var maxOffset = sv.ScrollableHeight;
            t.Target = Math.Clamp(t.Target, 0, maxOffset);
            var cur = sv.VerticalOffset;
            var next = WheelScrollPhysics.Advance(cur, t.Target, dt, rate: 18.0);
            try
            {
                sv.ChangeView(null, next, null, disableAnimation: true);
            }
            catch
            {
                t.Active = false;
                continue;
            }

            t.LastObservedOffset = next;
            if (Math.Abs(next - t.Target) < 0.4)
                t.Active = false;
            else
                anyActive = true;
        }

        if (!anyActive)
        {
            _renderingHooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private static int GetSystemWheelScrollLines() => 3;
}
