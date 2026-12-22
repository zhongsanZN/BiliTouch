using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BiliTouch.WinUI.Playback;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// Linux/Uno Skia 轻量 120Hz 隐式动效与设置页 Linux 文案/控件适配器：
/// - 弥补 Uno Skia 缺失 UIElement.Scale / ScaleTransition / OpacityTransition 的缺口，
///   在共享单时钟 CompositionTarget.Rendering 上平滑驱动卡片悬停放大、按压回弹、角标/播控栏淡入淡出，空闲 0% CPU；
/// - 为 SettingsPage 自动替换残留的 Windows 专属文案（DWM/DXGI/D3D11VA/WASAPI）并修复 ComboBox 下拉框宽度偏窄问题。
/// </summary>
internal static class LinuxMotionHelper
{
    private sealed class ScaleTrack
    {
        public required WeakReference<FrameworkElement> Element;
        public required ScaleTransform Transform;
        public double From;
        public double To;
        public long StartTicks;
        public double DurationSec;
    }

    private sealed class OpacityTrack
    {
        public required WeakReference<UIElement> Element;
        public double From;
        public double To;
        public long StartTicks;
        public double DurationSec;
    }

    private static readonly List<ScaleTrack> ScaleTracks = new();
    private static readonly List<OpacityTrack> OpacityTracks = new();
    private static bool _clockAttached;

    public static void AnimateScale(FrameworkElement? el, double targetScale, double durationMs = 180)
    {
        if (el == null) return;
        var st = EnsureScaleTransform(el);
        UpdateScaleCenter(el, st);

        var cur = st.ScaleX;
        if (Math.Abs(cur - targetScale) < 0.002 || durationMs <= 1)
        {
            RemoveScaleTrack(el);
            st.ScaleX = targetScale;
            st.ScaleY = targetScale;
            CleanupClockIfIdle();
            return;
        }

        var existing = FindScaleTrack(el);
        if (existing != null)
        {
            existing.From = cur;
            existing.To = targetScale;
            existing.StartTicks = Stopwatch.GetTimestamp();
            existing.DurationSec = durationMs / 1000.0;
        }
        else
        {
            ScaleTracks.Add(new ScaleTrack
            {
                Element = new WeakReference<FrameworkElement>(el),
                Transform = st,
                From = cur,
                To = targetScale,
                StartTicks = Stopwatch.GetTimestamp(),
                DurationSec = durationMs / 1000.0
            });
        }
        EnsureClockAttached();
    }

    public static void SnapScale(FrameworkElement? el, double scale)
    {
        if (el == null) return;
        RemoveScaleTrack(el);
        if (el.RenderTransform is ScaleTransform st)
        {
            st.ScaleX = scale;
            st.ScaleY = scale;
        }
        else if (el.RenderTransform is TransformGroup tg)
        {
            foreach (var child in tg.Children)
            {
                if (child is ScaleTransform s)
                {
                    s.ScaleX = scale;
                    s.ScaleY = scale;
                }
            }
        }
        CleanupClockIfIdle();
    }

    public static void AnimateOpacity(UIElement? el, double targetOpacity, double durationMs = 160)
    {
        if (el == null) return;
        targetOpacity = Math.Clamp(targetOpacity, 0.0, 1.0);
        var cur = el.Opacity;
        if (Math.Abs(cur - targetOpacity) < 0.005 || durationMs <= 1)
        {
            RemoveOpacityTrack(el);
            el.Opacity = targetOpacity;
            CleanupClockIfIdle();
            return;
        }

        var existing = FindOpacityTrack(el);
        if (existing != null)
        {
            existing.From = cur;
            existing.To = targetOpacity;
            existing.StartTicks = Stopwatch.GetTimestamp();
            existing.DurationSec = durationMs / 1000.0;
        }
        else
        {
            OpacityTracks.Add(new OpacityTrack
            {
                Element = new WeakReference<UIElement>(el),
                From = cur,
                To = targetOpacity,
                StartTicks = Stopwatch.GetTimestamp(),
                DurationSec = durationMs / 1000.0
            });
        }
        EnsureClockAttached();
    }

    public static void SnapOpacity(UIElement? el, double opacity)
    {
        if (el == null) return;
        RemoveOpacityTrack(el);
        el.Opacity = Math.Clamp(opacity, 0.0, 1.0);
        CleanupClockIfIdle();
    }

    private static ScaleTransform EnsureScaleTransform(FrameworkElement el)
    {
        if (el.RenderTransform is ScaleTransform existing)
            return existing;
        if (el.RenderTransform is TransformGroup tg)
        {
            foreach (var child in tg.Children)
                if (child is ScaleTransform s) return s;
            var added = new ScaleTransform();
            tg.Children.Add(added);
            return added;
        }
        if (el.RenderTransform != null)
        {
            var group = new TransformGroup();
            group.Children.Add(el.RenderTransform);
            var added = new ScaleTransform();
            group.Children.Add(added);
            el.RenderTransform = group;
            return added;
        }
        var st = new ScaleTransform();
        el.RenderTransform = st;
        return st;
    }

    private static void UpdateScaleCenter(FrameworkElement el, ScaleTransform st)
    {
        var w = el.ActualWidth;
        var h = el.ActualHeight;
        if (w > 0) st.CenterX = w * 0.5;
        if (h > 0) st.CenterY = h * 0.5;
    }

    private static ScaleTrack? FindScaleTrack(FrameworkElement el)
    {
        for (var i = ScaleTracks.Count - 1; i >= 0; i--)
        {
            if (!ScaleTracks[i].Element.TryGetTarget(out var target)) { ScaleTracks.RemoveAt(i); continue; }
            if (ReferenceEquals(target, el)) return ScaleTracks[i];
        }
        return null;
    }

    private static void RemoveScaleTrack(FrameworkElement el)
    {
        for (var i = ScaleTracks.Count - 1; i >= 0; i--)
            if (!ScaleTracks[i].Element.TryGetTarget(out var target) || ReferenceEquals(target, el))
                ScaleTracks.RemoveAt(i);
    }

    private static OpacityTrack? FindOpacityTrack(UIElement el)
    {
        for (var i = OpacityTracks.Count - 1; i >= 0; i--)
        {
            if (!OpacityTracks[i].Element.TryGetTarget(out var target)) { OpacityTracks.RemoveAt(i); continue; }
            if (ReferenceEquals(target, el)) return OpacityTracks[i];
        }
        return null;
    }

    private static void RemoveOpacityTrack(UIElement el)
    {
        for (var i = OpacityTracks.Count - 1; i >= 0; i--)
            if (!OpacityTracks[i].Element.TryGetTarget(out var target) || ReferenceEquals(target, el))
                OpacityTracks.RemoveAt(i);
    }

    private static void EnsureClockAttached()
    {
        if (_clockAttached) return;
        _clockAttached = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void CleanupClockIfIdle()
    {
        if (_clockAttached && ScaleTracks.Count == 0 && OpacityTracks.Count == 0)
        {
            _clockAttached = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private static void OnRendering(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();

        for (var i = ScaleTracks.Count - 1; i >= 0; i--)
        {
            var t = ScaleTracks[i];
            if (!t.Element.TryGetTarget(out var el) || !el.IsLoaded)
            {
                ScaleTracks.RemoveAt(i);
                continue;
            }
            var raw = Math.Clamp(Stopwatch.GetElapsedTime(t.StartTicks, now).TotalSeconds / Math.Max(0.001, t.DurationSec), 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - raw, 3.0);
            var v = t.From + (t.To - t.From) * eased;
            UpdateScaleCenter(el, t.Transform);
            t.Transform.ScaleX = v;
            t.Transform.ScaleY = v;
            if (raw >= 1.0) ScaleTracks.RemoveAt(i);
        }

        for (var i = OpacityTracks.Count - 1; i >= 0; i--)
        {
            var t = OpacityTracks[i];
            if (!t.Element.TryGetTarget(out var el))
            {
                OpacityTracks.RemoveAt(i);
                continue;
            }
            var raw = Math.Clamp(Stopwatch.GetElapsedTime(t.StartTicks, now).TotalSeconds / Math.Max(0.001, t.DurationSec), 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - raw, 3.0);
            el.Opacity = t.From + (t.To - t.From) * eased;
            if (raw >= 1.0) OpacityTracks.RemoveAt(i);
        }

        CleanupClockIfIdle();
    }

    private static readonly (string Old, string New)[] SettingsLinuxCopyMap =
    [
        ("切换浅色、深色或跟随 Windows 系统主题", "切换浅色、深色或跟随 KDE / Linux 系统主题"),
        ("Windows 11 原生 DWM 云母 / 亚克力透明合成材质", "Linux 桌面壁纸取色融合材质（云母 / 亚克力色调）"),
        ("选择应用界面合成使用的 DXGI 图形适配器（下次启动生效）", "Linux 下由 OpenGL / EGL / Skia 自动匹配系统图形设备"),
        ("libmpv D3D11VA 硬解零拷贝直出（可与界面显卡分别指定）", "libmpv Linux 硬件解码自动探测（Qualcomm Iris V4L2 M2M / VAAPI）"),
        ("在 libmpv D3D11 GPU 管线中启用显卡硬件 AI 超分（NVIDIA RTX VSR / Intel VSR）或着色器超分（EWA / Spline36 / FidelityFX CAS / 去色带），支持热切换", "显卡超分增强管线（Windows D3D11 专有项，Linux 版自动保持原生直出）"),
        ("硬件 AI 超分倍率（d3d11vpp · 4K 源自动跳过倍增）", "硬件 AI 超分倍率（Windows D3D11 专有项）"),
        ("Windows 11", "Linux 桌面"),
        ("D3D11VA", "V4L2 M2M / VAAPI"),
        ("WASAPI 独占", "PipeWire / PulseAudio 直出"),
        ("WASAPI", "PipeWire / PulseAudio"),
        ("DXGI", "Linux EGL / Skia")
    ];

    private static readonly HashSet<ComboBox> HookedComboBoxes = new(ReferenceEqualityComparer.Instance);

    /// <summary>适配 SettingsPage 在 Linux 下的说明文案、运行环境摘要与 ComboBox 下拉框最小宽度。</summary>
    public static void AdaptSettingsPageForLinux(FrameworkElement page)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        try
        {
            var stack = new Stack<DependencyObject>();
            stack.Push(page);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur is TextBlock tb)
                {
                    if (string.Equals(tb.Name, "AppVersionSubtitleText", StringComparison.Ordinal))
                    {
                        tb.Text = $"{App.VersionText} · Linux 原生版 (Uno Skia)";
                    }
                    else if (string.Equals(tb.Name, "RuntimeInfoText", StringComparison.Ordinal))
                    {
                        tb.Text = $"{RuntimeInformation.FrameworkDescription} · {RuntimeInformation.ProcessArchitecture} · Uno Skia X11 · {MpvSwapChainEngine.ActiveLinuxBackendSummary}";
                    }
                    else if (!string.IsNullOrEmpty(tb.Text))
                    {
                        var text = tb.Text;
                        var changed = false;
                        foreach (var (oldVal, newVal) in SettingsLinuxCopyMap)
                        {
                            if (text.Contains(oldVal, StringComparison.Ordinal))
                            {
                                text = text.Replace(oldVal, newVal, StringComparison.Ordinal);
                                changed = true;
                            }
                        }
                        if (changed) tb.Text = text;
                    }
                }
                else if (cur is ComboBox cb && HookedComboBoxes.Add(cb))
                {
                    cb.DropDownOpened += OnComboBoxDropDownOpened;
                    cb.Unloaded += (_, _) => HookedComboBoxes.Remove(cb);
                }

                var count = VisualTreeHelper.GetChildrenCount(cur);
                for (var i = 0; i < count; i++)
                    stack.Push(VisualTreeHelper.GetChild(cur, i));
            }
        }
        catch { }
    }

    private static void OnComboBoxDropDownOpened(object? sender, object e)
    {
        if (sender is not ComboBox cb || cb.XamlRoot == null) return;
        var minW = cb.ActualWidth > 10 ? cb.ActualWidth : (double.IsFinite(cb.Width) && cb.Width > 10 ? cb.Width : 0);
        if (minW <= 10) return;

        void ApplyWidth()
        {
            try
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(cb.XamlRoot))
                {
                    if (!popup.IsOpen || popup.Child is not FrameworkElement fe || popup.Child is ToolTip) continue;
                    if (fe.MinWidth < minW) fe.MinWidth = minW;
                }
            }
            catch { }
        }

        ApplyWidth();
        cb.DispatcherQueue?.TryEnqueue(ApplyWidth);
    }
}
