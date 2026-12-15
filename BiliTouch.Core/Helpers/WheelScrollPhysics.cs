using System;

namespace BiliTouch.Helpers;

/// <summary>
/// 竖向滚轮 / 老式非精密触控板（Synaptics / ELAN / Alps）平滑滚动物理模型（纯函数，供 WinUI 3 与单元测试共享）：
/// - 现代精密触控板（PTP）在 WinUI 3 中直走原生 120Hz DirectManipulation，不经过 WM_MOUSEWHEEL；
/// - 老式非精密触控板与高分辨率滚轮通过 WM_MOUSEWHEEL 发送高频小增量（delta % 120 != 0）或高频连发 ±120，
///   WinUI 3 原生 ScrollViewer 会将其放大叠加导致“轻轻一滑飞到底”；
/// - 本模型严格按 delta 线性换算微增量，对老式驱动的高频连发 ±120 施加柔和自适应阻尼，
///   并统一受设置页 TouchpadFeedSensitivity (25%~175%) 线性缩放。
/// </summary>
public static class WheelScrollPhysics
{
    /// <summary>微增量/精密包每单位 delta 对应的逻辑像素（与原版 WPF TrackpadScroll 校准值 0.45 对齐：120 单位 = 54 DIP @ 100%）。</summary>
    public const double PrecisionPixelsPerDeltaUnit = 0.45;

    /// <summary>离散单格滚轮每系统行对应的逻辑像素（默认 3 行 × 26 = 78 DIP / 格 @ 100%）。</summary>
    public const double NotchPixelsPerSystemLine = 26.0;

    /// <summary>连续平滑流（老式触控板 / 高分辨率自由滚轮）的指数逼近时间常数（秒）：跟手且抹平包率阶梯。</summary>
    public const double ContinuousTauSeconds = 0.05;

    /// <summary>普通离散鼠标滚轮的指数逼近时间常数（秒）：顺滑有质感、不生硬跳帧。</summary>
    public const double NotchTauSeconds = 0.095;

    /// <summary>精密微增量手势尾随缓冲窗口（毫秒）：避免同一手势末尾偶发一个 ±120 包突然跳档。</summary>
    public const long PrecisionGestureTailMs = 750;

    /// <summary>判定“老式驱动高频连发 ±120”的同向最大包间隔（毫秒，对应 >= ~24Hz 连续滚动包）。</summary>
    public const long RapidNotchIntervalMs = 42;

    /// <summary>单条滚轮流的会话状态（按 ScrollViewer 实例隔离）。</summary>
    public sealed class StreamState
    {
        public long LastPacketTickMs;
        public int LastDirection;
        public long PrecisionStreamUntilMs;
        public int RapidNotchBurstCount;

        public void Reset()
        {
            LastPacketTickMs = 0;
            LastDirection = 0;
            PrecisionStreamUntilMs = 0;
            RapidNotchBurstCount = 0;
        }
    }

    public readonly record struct StepResult(double PixelDelta, bool IsContinuous, bool DirectionReversed);

    /// <summary>
    /// 将单条 WM_MOUSEWHEEL / WM_POINTERWHEEL 增量换算为目标逻辑像素位移。
    /// 正 rawDelta 表示向上滚动（VerticalOffset 减小，PixelDelta 为负）；负 rawDelta 表示向下滚动（PixelDelta 为正）。
    /// </summary>
    public static StepResult ComputeStep(
        StreamState state,
        int rawDelta,
        long nowMs,
        int sensitivityPercent,
        int systemWheelScrollLines,
        double viewportHeight,
        bool isReportedTouchpad = false)
    {
        if (rawDelta == 0) return default;

        var sens = Math.Clamp(sensitivityPercent <= 0 ? 100 : sensitivityPercent, 25, 175) / 100.0;
        var direction = rawDelta > 0 ? -1 : 1; // offset 增减方向：向下滚为 +1，向上滚为 -1
        var dtMs = state.LastPacketTickMs > 0 ? Math.Max(0L, nowMs - state.LastPacketTickMs) : 1000L;
        var reversed = state.LastDirection != 0 && direction != state.LastDirection && dtMs < 500;

        var isPrecisionPacket =
            isReportedTouchpad ||
            (rawDelta % 120) != 0 ||
            (nowMs <= state.PrecisionStreamUntilMs && !reversed);

        double pixelDelta;
        bool isContinuous;

        if (isPrecisionPacket)
        {
            state.PrecisionStreamUntilMs = nowMs + PrecisionGestureTailMs;
            state.RapidNotchBurstCount = 0;
            isContinuous = true;

            var rawPixels = -rawDelta * (PrecisionPixelsPerDeltaUnit * sens);
            var maxStep = Math.Max(140.0, viewportHeight > 0 ? viewportHeight * 0.45 : 320.0) * sens;
            pixelDelta = Math.Clamp(rawPixels, -maxStep, maxStep);
        }
        else
        {
            if (!reversed && state.LastDirection == direction && dtMs <= RapidNotchIntervalMs)
                state.RapidNotchBurstCount = Math.Min(state.RapidNotchBurstCount + 1, 20);
            else if (reversed || dtMs > 120)
                state.RapidNotchBurstCount = 0;

            var isPageScroll = systemWheelScrollLines < 0;
            var baseNotch = isPageScroll
                ? Math.Max(120.0, (viewportHeight > 0 ? viewportHeight : 600.0) * 0.85) * sens
                : Math.Clamp(systemWheelScrollLines <= 0 ? 3 : systemWheelScrollLines, 1, 8) * NotchPixelsPerSystemLine * sens;

            // 老式 Synaptics/ELAN 兼容驱动会在双指滚动时以 40~100Hz 狂发 ±120，
            // 对高频连发施加柔和阻尼使其回到接近 Chrome/精密触控板的线性可控速度，不影响单格鼠标拨轮。
            var burstDamp = state.RapidNotchBurstCount switch
            {
                <= 1 => 1.0,
                2 => 0.72,
                3 => 0.55,
                _ => 0.42
            };

            var notches = -rawDelta / 120.0;
            var rawPixels = notches * baseNotch * burstDamp;
            if (!isPageScroll)
            {
                var maxStep = Math.Max(220.0, viewportHeight > 0 ? viewportHeight * 0.65 : 460.0) * sens;
                pixelDelta = Math.Clamp(rawPixels, -maxStep, maxStep);
            }
            else
            {
                pixelDelta = rawPixels;
            }
            isContinuous = state.RapidNotchBurstCount >= 2;
        }

        state.LastPacketTickMs = nowMs;
        state.LastDirection = direction;
        return new StepResult(pixelDelta, isContinuous, reversed);
    }

    /// <summary>计算单帧指数平滑逼近的新偏移（残余不足 0.5px 直接吸附到目标避免无限空转）。</summary>
    public static double AdvanceOffset(double currentOffset, double targetOffset, double dtSeconds, bool isContinuous)
    {
        var remaining = targetOffset - currentOffset;
        if (Math.Abs(remaining) < 0.5) return targetOffset;
        var dt = Math.Clamp(dtSeconds, 0.0, 0.1);
        var tau = isContinuous ? ContinuousTauSeconds : NotchTauSeconds;
        return currentOffset + remaining * (1.0 - Math.Exp(-dt / tau));
    }
}
