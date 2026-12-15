using System;

namespace BiliTouch.Helpers;

/// <summary>
/// 竖向滚轮 / 老式非精密触控板（Synaptics / ELAN / Alps）平滑滚动物理模型（纯函数，供 WinUI 3 与单元测试共享）：
/// - 现代精密触控板（PTP）在 WinUI 3 中直走原生 120Hz DirectManipulation，不经过 WM_MOUSEWHEEL；
/// - 老式非精密触控板与高分辨率滚轮通过 WM_MOUSEWHEEL 发送高频小增量（delta % 120 != 0）或高频连发 ±120；
/// - 微增量按 delta 严格线性换算；连发 ±120 采用连续平滑 EMA 包间隔阻尼（无阶跃断崖，滑速严格单调递增），
///   统一受设置页 TouchpadFeedSensitivity (25%~175%) 线性缩放。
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

    /// <summary>连续 ±120 流的包间隔上限（毫秒）：>= 110ms 视为普通离散鼠标滚轮，&lt; 110ms 平滑进入连发阻尼区间。</summary>
    public const double ContinuousNotchUpperIntervalMs = 110.0;

    /// <summary>高频 ±120 连发下限（毫秒，对应 ~62.5Hz），在该区间阻尼平滑收敛至 0.48。</summary>
    public const double ContinuousNotchLowerIntervalMs = 16.0;

    /// <summary>单条滚轮流的会话状态（按 ScrollViewer 实例隔离）。</summary>
    public sealed class StreamState
    {
        public long LastPacketTickMs;
        public int LastDirection;
        public long PrecisionStreamUntilMs;
        public double SmoothedIntervalMs = ContinuousNotchUpperIntervalMs;
        public int ConsecutiveRapidPackets;

        public void Reset()
        {
            LastPacketTickMs = 0;
            LastDirection = 0;
            PrecisionStreamUntilMs = 0;
            SmoothedIntervalMs = ContinuousNotchUpperIntervalMs;
            ConsecutiveRapidPackets = 0;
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
            state.SmoothedIntervalMs = ContinuousNotchUpperIntervalMs;
            state.ConsecutiveRapidPackets = 0;
            isContinuous = true;

            var rawPixels = -rawDelta * (PrecisionPixelsPerDeltaUnit * sens);
            var maxStep = Math.Max(140.0, viewportHeight > 0 ? viewportHeight * 0.45 : 320.0) * sens;
            pixelDelta = Math.Clamp(rawPixels, -maxStep, maxStep);
        }
        else
        {
            if (reversed || state.LastDirection != direction || dtMs >= ContinuousNotchUpperIntervalMs)
            {
                state.SmoothedIntervalMs = ContinuousNotchUpperIntervalMs;
                state.ConsecutiveRapidPackets = 0;
            }
            else
            {
                var clampedDt = Math.Clamp((double)dtMs, ContinuousNotchLowerIntervalMs, ContinuousNotchUpperIntervalMs);
                // EMA 平滑包间隔，消除老式驱动偶发抖动导致的逐帧快慢跳变
                state.SmoothedIntervalMs = state.SmoothedIntervalMs * 0.55 + clampedDt * 0.45;
                state.ConsecutiveRapidPackets = Math.Min(state.ConsecutiveRapidPackets + 1, 20);
            }

            var isPageScroll = systemWheelScrollLines < 0;
            var rawLines = Math.Clamp(systemWheelScrollLines <= 0 ? 3 : systemWheelScrollLines, 1, 8);
            // 连续连发态下若系统行数设得极高（>4），平滑收敛上限避免老式触控板二次放大；离散鼠标单格完整保留系统设定
            var effectiveLines = state.ConsecutiveRapidPackets >= 2 && rawLines > 4 ? 4 : rawLines;
            var baseNotch = isPageScroll
                ? Math.Max(120.0, (viewportHeight > 0 ? viewportHeight : 600.0) * 0.85) * sens
                : effectiveLines * NotchPixelsPerSystemLine * sens;

            // 连续平滑阻尼（110ms -> 1.00，16ms -> 0.48）：无任何阈值断崖，总滚动速度随手指滑速严格单调递增
            var t = Math.Clamp(
                (ContinuousNotchUpperIntervalMs - state.SmoothedIntervalMs) /
                (ContinuousNotchUpperIntervalMs - ContinuousNotchLowerIntervalMs),
                0.0, 1.0);
            var burstDamp = 1.0 - 0.52 * t;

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
            isContinuous = state.ConsecutiveRapidPackets >= 2;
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
