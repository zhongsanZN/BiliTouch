using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace BiliTouch;

/// <summary>
/// UI 线程派发抽象。由宿主（WPF 的 Dispatcher 或 WinUI 3 的 DispatcherQueue）在启动时注入，
/// 使 BiliTouch.Core 下的会话、状态总线、后台任务完全脱离具体 UI 框架。
/// </summary>
public interface IUiDispatcher
{
    bool CheckAccess();
    bool IsShuttingDown { get; }
    void BeginInvoke(Action action);
}

/// <summary>
/// Core 层与宿主应用的最小桥接点（UI 线程派发、异常上报、主屏分辨率、设置回调与版本号）。
/// 未注入时默认以无 UI 测试/后台模式安全降级，保证单元测试与无头探针零依赖运行。
/// </summary>
public static partial class CoreHost
{
    public const int CardColumnsMin = 2;
    public const int CardColumnsMax = 8;
    public const int UiScaleMinPercent = 80;
    public const int UiScaleMaxPercent = 150;

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    public static IUiDispatcher? UiDispatcher { get; set; }
    public static Action<Exception>? ErrorReporter { get; set; }
    internal static Services.CoverDiagnostics? VideoCovers { get; set; }
    public static Func<string>? ImageCacheDiagnosticsProvider { get; set; }
    public static string AppVersion { get; set; } = "0.5.3";

    // UI 宿主设置生效回调（由 WPF / WinUI 启动时注入；未注入时静默跳过）
    public static Func<string?, bool> IsKnownSkinId { get; set; } = static id =>
        id is "StarParty" or "PhantomBladeZero" or "HonkaiStarRail";
    public static Func<string?, string> NormalizeFontId { get; set; } = static id =>
        id is "System" or "HarmonyOS" or "JingNan" ? id : "System";
    public static Action<string>? ApplyFontId { get; set; }
    public static Action<int>? ApplyCardColumns { get; set; }
    public static Action<int>? ApplyUiScalePercent { get; set; }

    public static int ClampUiScalePercent(int percent) =>
        Math.Clamp(percent, UiScaleMinPercent, UiScaleMaxPercent);

    public static string NormalizeUiAdapterId(string? id)
        => string.IsNullOrWhiteSpace(id) || string.Equals(id, "auto", StringComparison.OrdinalIgnoreCase)
            ? "auto"
            : IsAdapterLuid(id) ? id.ToUpperInvariant() : "auto";

    public static string NormalizeDecoderAdapterId(string? id)
        => id is "auto" or "software"
            ? id
            : (id != null && IsAdapterLuid(id) ? id.ToUpperInvariant() : "auto");

    private static bool IsAdapterLuid(string id)
        => id.Length == 17 && id[8] == ':'
           && uint.TryParse(id.AsSpan(0, 8), NumberStyles.HexNumber, null, out _)
           && uint.TryParse(id.AsSpan(9, 8), NumberStyles.HexNumber, null, out _);

    public static void ReportError(Exception ex)
    {
        try
        {
            ErrorReporter?.Invoke(ex);
        }
        catch
        {
            // 上报链路自身不抛异常
        }
    }

    public static void PostToUi(Action action)
    {
        var dispatcher = UiDispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (dispatcher.IsShuttingDown) return;
        dispatcher.BeginInvoke(action);
    }

    public static (int Width, int Height) GetPrimaryScreenSize()
    {
        try
        {
            var w = GetSystemMetrics(SM_CXSCREEN);
            var h = GetSystemMetrics(SM_CYSCREEN);
            if (w > 0 && h > 0) return (w, h);
        }
        catch
        {
            // 退回常见桌面值
        }
        return (1920, 1080);
    }
}
