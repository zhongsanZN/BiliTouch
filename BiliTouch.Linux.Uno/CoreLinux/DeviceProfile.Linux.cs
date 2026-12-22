using System;
using BiliTouch.Models;

namespace BiliTouch.Helpers;

public static class DeviceProfile
{
    internal static Func<bool>? SurfaceDetectorOverrideForTests { get; set; }

    public static bool IsSurfaceDevice =>
        SurfaceDetectorOverrideForTests != null && SurfaceDetectorOverrideForTests();

    public static bool IsSlatePosture => false;

    public static bool IsSurfaceHardware(string? manufacturer, string? productName)
    {
        if (string.IsNullOrWhiteSpace(productName)) return false;
        if (!productName.Contains("Surface", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(manufacturer)) return false;
        return manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldShowSurfaceTabletHint(bool isSurface, TabletMode currentMode, bool dismissed) =>
        isSurface && currentMode == TabletMode.Off && !dismissed;
}
