using System;
using BiliTouch.Models;

namespace BiliTouch.WinUI.Helpers;

public enum WinUiWidthClass { Compact, Medium, Wide }
public enum WinUiLayoutPosture { Desktop, TabletPortrait }

/// <summary>
/// 1:1 复刻原版 WPF Helpers/Responsive.cs 的迟滞响应式断点计算（纯函数、20px / 40px 迟滞死区）及全局姿态广播。
/// </summary>
public static class WinUiResponsive
{
    public const double CompactEnter = 1200;
    public const double CompactExit = 1180;
    public const double WideEnter = 1540;
    public const double WideExit = 1520;

    public const double PortraitMaxEnterWidth = 1040;
    public const double PortraitMaxExitWidth = 1080;
    public const double PortraitAspectHysteresis = 1.05;

    public static WinUiLayoutPosture CurrentPosture { get; private set; } = WinUiLayoutPosture.Desktop;
    public static WinUiWidthClass CurrentWidthClass { get; private set; } = WinUiWidthClass.Medium;

    public static event Action? PostureChanged;

    public static void UpdateState(WinUiLayoutPosture posture, WinUiWidthClass widthClass)
    {
        var changed = posture != CurrentPosture || widthClass != CurrentWidthClass;
        CurrentPosture = posture;
        CurrentWidthClass = widthClass;
        if (changed) PostureChanged?.Invoke();
    }

    public static WinUiWidthClass ClassifyWidth(double width, WinUiWidthClass current) => current switch
    {
        WinUiWidthClass.Compact => width >= WideEnter ? WinUiWidthClass.Wide
                                 : width >= CompactEnter ? WinUiWidthClass.Medium
                                 : WinUiWidthClass.Compact,

        WinUiWidthClass.Medium => width >= WideEnter ? WinUiWidthClass.Wide
                                : width < CompactExit ? WinUiWidthClass.Compact
                                : WinUiWidthClass.Medium,

        _ => width < CompactExit ? WinUiWidthClass.Compact
           : width < WideExit ? WinUiWidthClass.Medium
           : WinUiWidthClass.Wide,
    };

    public static WinUiLayoutPosture ClassifyPosture(double width, double height, WinUiLayoutPosture current, TabletMode mode)
    {
        if (mode == TabletMode.Off) return WinUiLayoutPosture.Desktop;
        if (mode == TabletMode.Always) return WinUiLayoutPosture.TabletPortrait;
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0)
            return current;

        return current switch
        {
            WinUiLayoutPosture.Desktop =>
                height > width * PortraitAspectHysteresis && width < PortraitMaxEnterWidth
                    ? WinUiLayoutPosture.TabletPortrait
                    : WinUiLayoutPosture.Desktop,

            _ =>
                width > height * PortraitAspectHysteresis || width >= PortraitMaxExitWidth
                    ? WinUiLayoutPosture.Desktop
                    : WinUiLayoutPosture.TabletPortrait
        };
    }
}
