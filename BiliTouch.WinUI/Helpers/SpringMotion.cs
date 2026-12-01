using System;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 1:1 复刻原版 WPF SpringMotion（澎湃 OS 4 解析物理弹簧与等比共享元素几何内核，帧率无关闭式解）。
/// </summary>
internal static class SpringMotion
{
    internal const double HyperOmegaContainer = 18.5;
    internal const double HyperOmegaInterrupt = 20.5;
    internal const double HyperOmegaMicro = 28.0;

    internal static (double Position, double Velocity) Advance(
        double position, double velocity, double target, double seconds, double omega)
    {
        if (seconds <= 0) return (position, velocity);
        var displacement = position - target;
        var coefficient = velocity + omega * displacement;
        var decay = Math.Exp(-omega * seconds);
        var next = target + (displacement + coefficient * seconds) * decay;
        var nextVelocity = (velocity - omega * coefficient * seconds) * decay;
        if (next <= 0) return (0, Math.Max(0, nextVelocity));
        if (next >= 1) return (1, Math.Min(0, nextVelocity));
        return (next, nextVelocity);
    }

    internal static double StageProgress(double p, double start, double end)
    {
        if (end <= start) return p >= end ? 1.0 : 0.0;
        return Math.Clamp((p - start) / (end - start), 0.0, 1.0);
    }

    internal static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    internal static Rect InterpolateRect(Rect from, Rect to, double p)
    {
        var t = Math.Clamp(p, 0.0, 1.0);
        return new Rect(
            from.X + (to.X - from.X) * t,
            from.Y + (to.Y - from.Y) * t,
            Math.Max(1.0, from.Width + (to.Width - from.Width) * t),
            Math.Max(1.0, from.Height + (to.Height - from.Height) * t));
    }

    internal static double InterpolateRadius(double from, double to, double p)
    {
        var t = Math.Clamp(p, 0.0, 1.0);
        return Math.Max(0.0, from + (to - from) * t);
    }

    /// <summary>
    /// 等比补偿缩放（1:1 复刻 WPF SpringMotion）：
    /// 当外层容器沿非等比 (sx, sy) 变形时（如 16:9 横卡 ↔ 9:16 竖屏优化舞台），
    /// 对内层封面图施加 UniformToFill 补偿因子，保证动画全程零拉伸变形。
    /// </summary>
    internal static (double ArtScaleX, double ArtScaleY) ComputeAspectPreservingInnerScale(double containerSx, double containerSy)
    {
        var sx = Math.Max(0.02, containerSx);
        var sy = Math.Max(0.02, containerSy);
        var maxS = Math.Max(sx, sy);
        return (Math.Clamp(maxS / sx, 0.5, 4.0), Math.Clamp(maxS / sy, 0.5, 4.0));
    }
}
