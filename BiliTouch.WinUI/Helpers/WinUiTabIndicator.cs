using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 全站统一底部/侧边粉色指示条物理弹簧引擎（1:1 复刻原版 WPF HyperMotion.TabIndicator）：
/// - 全站所有页面（首页 / 动态 / 我的 / 设置 / 消息 / 个人空间 / 播放器侧栏 / 主导航栏）共享同一套精确解析解欠阻尼弹簧
///   （ω = 23.0 rad/s, ζ = 0.80，约 2% 呼吸感轻柔过冲，帧率无关，60Hz/120Hz/240Hz 速率与手感完全一致）；
/// - 中途连续点击或从触控横滑松手接管时，自动继承当前瞬时位置与速度向量平滑转向，零跳变；
/// - 全部通道收敛后自动解绑 CompositionTarget.Rendering，空闲零 CPU 占用。
/// </summary>
public static class WinUiTabIndicator
{
    private const double Omega = 23.0;
    private const double Zeta = 0.80;
    private const double Alpha = Omega * Zeta; // 18.4
    private static readonly double OmegaD = Omega * Math.Sqrt(1.0 - Zeta * Zeta); // 13.8
    private const double PosEpsilon = 0.12;
    private const double VelEpsilon = 0.80;

    private sealed class Track
    {
        public required WeakReference<FrameworkElement> Indicator;
        public bool Vertical;
        public double Position;
        public double Velocity;
        public double Target;
        public bool HasPlaced;
        public bool Active;
    }

    private static readonly List<Track> Tracks = new();
    private static bool _clockAttached;
    private static long _lastTicks;

    /// <summary>将横向指示条对齐到目标页签中心（带统一澎湃 OS 弹簧动画或即时落位）。</summary>
    public static void MoveToTab(FrameworkElement indicator, FrameworkElement? targetTab, FrameworkElement host, bool animate)
    {
        if (indicator == null || targetTab == null || host == null) return;
        if (!TryComputeHorizontalCenterX(indicator, targetTab, host, out var targetX)) return;
        MoveAxis(indicator, vertical: false, targetX, animate);
    }

    /// <summary>将纵向指示条（如主侧栏选中竖条）对齐到目标导航项中心。</summary>
    public static void MoveVerticalToItem(FrameworkElement indicator, FrameworkElement? targetItem, FrameworkElement host, bool animate)
    {
        if (indicator == null || targetItem == null || host == null) return;
        if (!TryComputeVerticalCenterY(indicator, targetItem, host, out var targetY)) return;
        MoveAxis(indicator, vertical: true, targetY, animate);
    }

    /// <summary>触控/触控板横滑期间 1:1 实时跟手驱动指示条位置，取消弹簧避免拖拽滞后。</summary>
    public static void TrackSwipe(FrameworkElement indicator, FrameworkElement? fromTab, FrameworkElement? toTab, FrameworkElement host, double progress)
    {
        if (indicator == null || fromTab == null || toTab == null || host == null) return;
        if (!TryComputeHorizontalCenterX(indicator, fromTab, host, out var x0)) return;
        if (!TryComputeHorizontalCenterX(indicator, toTab, host, out var x1)) return;
        var p = Math.Clamp(progress, 0.0, 1.0);
        var x = x0 + (x1 - x0) * p;
        MoveAxis(indicator, vertical: false, x, animate: false);
    }

    /// <summary>直接移动到指定轴坐标（如底栏居中计算坐标）。</summary>
    public static void MoveAxis(FrameworkElement indicator, bool vertical, double target, bool animate)
    {
        if (double.IsNaN(target) || double.IsInfinity(target)) return;
        var track = GetOrCreateTrack(indicator, vertical);

        // 首次定位或非动画模式直接落位，绝不从 X=0 飞入
        if (!animate || !track.HasPlaced)
        {
            track.Position = target;
            track.Target = target;
            track.Velocity = 0;
            track.HasPlaced = true;
            track.Active = false;
            ApplyTrack(track);
            CleanupIfIdle();
            return;
        }

        if (Math.Abs(track.Position - target) < PosEpsilon && Math.Abs(track.Velocity) < VelEpsilon)
        {
            track.Position = target;
            track.Target = target;
            track.Velocity = 0;
            track.Active = false;
            ApplyTrack(track);
            CleanupIfIdle();
            return;
        }

        track.Target = target;
        track.Active = true;
        EnsureClockAttached();
    }

    private static bool TryComputeHorizontalCenterX(FrameworkElement indicator, FrameworkElement tab, FrameworkElement host, out double x)
    {
        x = 0;
        if (!tab.IsLoaded || tab.ActualWidth <= 0) return false;
        try
        {
            var pt = tab.TransformToVisual(host).TransformPoint(new Point(0, 0));
            var indW = indicator.ActualWidth > 0 ? indicator.ActualWidth : (double.IsFinite(indicator.Width) ? indicator.Width : 20.0);
            var val = pt.X + (tab.ActualWidth - indW) * 0.5;
            if (double.IsNaN(val) || double.IsInfinity(val) || val < -4) return false;
            x = Math.Max(0, val);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryComputeVerticalCenterY(FrameworkElement indicator, FrameworkElement item, FrameworkElement host, out double y)
    {
        y = 0;
        if (!item.IsLoaded || item.ActualHeight <= 0) return false;
        try
        {
            var pt = item.TransformToVisual(host).TransformPoint(new Point(0, 0));
            var indH = indicator.ActualHeight > 0 ? indicator.ActualHeight : (double.IsFinite(indicator.Height) ? indicator.Height : 20.0);
            var val = pt.Y + (item.ActualHeight - indH) * 0.5;
            if (double.IsNaN(val) || double.IsInfinity(val) || val < -4) return false;
            y = Math.Max(0, val);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Track GetOrCreateTrack(FrameworkElement indicator, bool vertical)
    {
        for (var i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!Tracks[i].Indicator.TryGetTarget(out var el))
            {
                Tracks.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(el, indicator))
            {
                Tracks[i].Vertical = vertical;
                return Tracks[i];
            }
        }

        // 清掉遗留的 XAML Vector3Transition，完全由统一物理弹簧驱动纯 GPU Composition Translation（不碰 RenderTransform，永不触发 WinUI 3 互斥异常）
        indicator.TranslationTransition = null;

        var cur = indicator.Translation;
        var track = new Track
        {
            Indicator = new WeakReference<FrameworkElement>(indicator),
            Vertical = vertical,
            Position = vertical ? cur.Y : cur.X,
            Target = vertical ? cur.Y : cur.X,
            HasPlaced = false,
            Active = false
        };
        Tracks.Add(track);
        return track;
    }

    private static void ApplyTrack(Track track)
    {
        if (!track.Indicator.TryGetTarget(out var el)) return;
        el.Translation = track.Vertical
            ? new System.Numerics.Vector3(0f, (float)track.Position, 0f)
            : new System.Numerics.Vector3((float)track.Position, 0f, 0f);
    }

    private static void EnsureClockAttached()
    {
        if (_clockAttached) return;
        _clockAttached = true;
        _lastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    private static void CleanupIfIdle()
    {
        if (!_clockAttached) return;
        for (var i = 0; i < Tracks.Count; i++)
            if (Tracks[i].Active) return;
        _clockAttached = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private static void OnRendering(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTicks, now).TotalSeconds, 0.001, 0.033);
        _lastTicks = now;

        var exp = Math.Exp(-Alpha * dt);
        var cos = Math.Cos(OmegaD * dt);
        var sin = Math.Sin(OmegaD * dt);
        var anyActive = false;

        for (var i = Tracks.Count - 1; i >= 0; i--)
        {
            var t = Tracks[i];
            if (!t.Indicator.TryGetTarget(out _))
            {
                Tracks.RemoveAt(i);
                continue;
            }
            if (!t.Active) continue;

            var x0 = t.Position - t.Target;
            var v0 = t.Velocity;
            var x1 = exp * (x0 * cos + ((v0 + Alpha * x0) / OmegaD) * sin);
            var v1 = exp * (v0 * cos - ((Alpha * v0 + Omega * Omega * x0) / OmegaD) * sin);

            t.Position = t.Target + x1;
            t.Velocity = v1;

            if (Math.Abs(x1) < PosEpsilon && Math.Abs(v1) < VelEpsilon)
            {
                t.Position = t.Target;
                t.Velocity = 0;
                t.Active = false;
            }
            else
            {
                anyActive = true;
            }
            ApplyTrack(t);
        }

        if (!anyActive)
        {
            _clockAttached = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }
}
