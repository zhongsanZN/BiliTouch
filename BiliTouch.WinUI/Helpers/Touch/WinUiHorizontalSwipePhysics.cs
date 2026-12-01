using System;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// 1:1 复刻原版 WPF HorizontalSwipePhysics，全站横向跟手翻页共用单一物理曲线与阈值：
/// 死区 Slop=12、提交阈值 37.5%（或高速轻拂）、边界非线性橡胶阻尼 35%。
/// </summary>
public static class WinUiHorizontalSwipePhysics
{
    public const double Slop = 12.0;
    public const double CommitRatio = 3.0 / 8.0;
    public const double EdgeResist = 0.35;
    public const int SnapDurationMs = 170;
    public const double FlingVelocityThreshold = 0.45; // DIP/ms
    public const double FlingMinDistance = 44.0;

    public static double RubberBand(double dx, double width)
    {
        if (dx == 0) return 0;
        var w = Math.Max(1.0, width);
        return Math.Sign(dx) * w * EdgeResist * (1.0 - Math.Exp(-Math.Abs(dx) / w));
    }

    public static bool ShouldCommit(double dx, double width, double velocityX = 0)
    {
        if (width <= 0) return false;
        if (Math.Abs(dx) >= width * CommitRatio) return true;
        // WinUI 3 触控增强：允许短距离快速轻拂（方向与位移一致）顺滑翻页
        return Math.Abs(dx) >= FlingMinDistance
               && Math.Abs(velocityX) >= FlingVelocityThreshold
               && Math.Sign(velocityX) == Math.Sign(dx);
    }
}
