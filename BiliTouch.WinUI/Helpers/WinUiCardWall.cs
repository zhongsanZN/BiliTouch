using System;
using BiliTouch.Services;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/CardWall.cs 的自适应列数与槽位尺寸数学模型：
/// 精确同步 Gap=16、MinItemWidth=220、LargeScreenWidth=1600、MinItemWidthLarge=300、
/// Dead=24 迟滞死区、RoundSlack=1.0 与 TabletPortrait 2/3 列规则。
/// </summary>
public static class WinUiCardWall
{
    public const double Gap = 16.0;
    public const double MinItemWidth = 220.0;
    public const double LargeScreenWidth = 1600.0;
    public const double MinItemWidthLarge = 300.0;
    public const double Dead = 24.0;
    public const double RoundSlack = 1.0;

    public const int FixedColumnsMin = 2;
    public const int FixedColumnsMax = 8;

    public static int ColumnsFor(double avail, int current, WinUiLayoutPosture posture)
    {
        var fixedCols = CoreSvc.Settings.CardColumns;
        if (fixedCols > 0)
            return Math.Clamp(fixedCols, FixedColumnsMin, FixedColumnsMax);

        if (posture == WinUiLayoutPosture.TabletPortrait)
        {
            if (avail < 760) return 2;
            if (avail < 1040) return 3;
        }

        var minItem = avail >= LargeScreenWidth ? MinItemWidthLarge : MinItemWidth;
        var n = current > 0
            ? current
            : (int)Math.Floor((avail + Gap) / (minItem + Gap));
        if (n < 1) n = 1;

        while (n > 1 && (avail + Gap) / n - Gap < minItem - Dead) n--;
        while ((avail + Gap) / (n + 1) - Gap >= minItem + Dead) n++;
        return n;
    }

    public static (int Columns, double SlotWidth, double ItemWidth, double CoverHeight) Compute(
        double avail, int currentColumns, WinUiLayoutPosture posture, double aspect = 16.0 / 9.0)
    {
        if (double.IsNaN(aspect) || aspect <= 0.01) aspect = 16.0 / 9.0;
        var cols = ColumnsFor(avail, currentColumns, posture);
        var slot = Math.Floor((avail - cols * RoundSlack) / cols);
        var item = Math.Max(80.0, slot - Gap);
        var cover = Math.Round(item / aspect);
        return (cols, Math.Max(96.0, slot), item, cover);
    }
}
