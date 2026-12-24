using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using BiliTouch.Services;
using BiliTouch.WinUI.Pages;
using BiliTouch.WinUI.Playback;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI;

internal sealed class WinUiDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    public bool CheckAccess() => queue.HasThreadAccess;
    public bool IsShuttingDown { get; private set; }
    public void MarkShuttingDown() => IsShuttingDown = true;

    public void BeginInvoke(Action action)
    {
        if (IsShuttingDown) return;
        queue.TryEnqueue(() => action());
    }
}

public partial class App : Application
{
    public static string VersionText { get; } = ResolveVersionText();
    public static bool IsFreshProfile { get; private set; }
    public static bool IsAutomatedMode { get; private set; }
    internal static bool LocalPerformanceAudit { get; private set; }

    internal static string? BuildIdentity => typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private static string ResolveVersionText()
    {
        var asm = typeof(App).Assembly;
        var info = BuildIdentity;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return (plus > 0 ? info[..plus] : info).Trim();
        }
        var v = asm.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.5.3";
    }

    private WinUiDispatcher? _uiDispatcher;
    private MainWindow? _mainWindow;

    public static MainWindow? MainWindow => ((App)Current)._mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            ReportError(e.Exception);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        var smokeMode = cmdArgs.Any(a => string.Equals(a, "--poc-smoke", StringComparison.OrdinalIgnoreCase));
        var uiAuditIdx = Array.FindIndex(cmdArgs, a => string.Equals(a, "--ui-audit", StringComparison.OrdinalIgnoreCase));
        var uiAuditOut = uiAuditIdx >= 0 && uiAuditIdx + 1 < cmdArgs.Length ? cmdArgs[uiAuditIdx + 1] : null;
        IsAutomatedMode = smokeMode || !string.IsNullOrWhiteSpace(uiAuditOut);

        LocalPerformanceAudit = !string.IsNullOrWhiteSpace(uiAuditOut) &&
            (Environment.GetEnvironmentVariable("BILITOUCH_CARD_PROBE") == "1" ||
             Environment.GetEnvironmentVariable("BILITOUCH_MOTION_PROBE") == "1" ||
             Environment.GetEnvironmentVariable("BILITOUCH_DM_BENCH") != null);

        if (!IsAutomatedMode && !SingleInstanceService.Acquire())
        {
            Environment.Exit(0);
            return;
        }

        var queue = DispatcherQueue.GetForCurrentThread();
        _uiDispatcher = new WinUiDispatcher(queue);

        CoreHost.AppVersion = VersionText;
        CoreHost.UiDispatcher = _uiDispatcher;
        CoreHost.ErrorReporter = ReportError;
        CoreHost.VideoCovers = new();
        CoreHost.ImageCacheDiagnosticsProvider = WinUiImageCache.GetDiagnosticSummary;

        AppPaths.Init();
        if (!string.IsNullOrWhiteSpace(uiAuditOut))
        {
            var iso = Path.Combine(uiAuditOut, "_isolated_profile");
            Directory.CreateDirectory(iso);
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, iso);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, iso);
        }

        IsFreshProfile = !IsAutomatedMode
            && !File.Exists(Path.Combine(AppPaths.DataDir, "settings.json"))
            && !File.Exists(Path.Combine(AppPaths.DataDir, "session.json"));
        MigrationBackupService.RunStartupMigrationCheck(VersionText, skipBackupAndPrompt: IsAutomatedMode);

        CoreSvc.Settings.Load();
        if (IsFreshProfile) CoreSvc.Settings.VolumeWheelStep = 2;
        if (!string.IsNullOrWhiteSpace(uiAuditOut))
        {
            CoreSvc.Settings.AcrylicMaterial = BiliTouch.Models.BackdropMaterial.None;
            CoreSvc.Settings.ThemeMode = BiliTouch.Models.AppTheme.Light;
            CoreSvc.Settings.AccentColor = "";
            CoreSvc.Settings.SkinId = "";
            CoreSvc.Settings.TabletMode = BiliTouch.Models.TabletMode.Off;
        }
        CoreSvc.Session.Load();
        CoreSvc.SearchHistory.Load();
        CoreFilterService.Instance.Reload();
        CoreOfflineDownloadService.Instance.Load();
        WinUiThemeManager.Init();
        BiliTouch.WinUI.Helpers.WinUiScale.SetPercent(CoreSvc.Settings.UiScalePercent);

        _mainWindow = new MainWindow();
        _mainWindow.Closed += (_, _) =>
        {
            // 确保防抖未落盘的设置与动态已读状态在正常退出时刷盘（版本回退路径已 FreezeForExit，此处会安全跳过）
            try { CoreSvc.Settings.Flush(); } catch { }
            try { DynamicSeenStore.Flush(); } catch { }
            _uiDispatcher?.MarkShuttingDown();
            SingleInstanceService.Release();
        };
        if (!IsAutomatedMode)
        {
            SingleInstanceService.ShowRequested += () => _uiDispatcher?.BeginInvoke(() => WinUiTrayService.Instance.RestoreFromTray());
        }
        // The isolated audit must not steal focus from another BiliTouch window.
        if (LocalPerformanceAudit || (!string.IsNullOrWhiteSpace(uiAuditOut) && Environment.GetEnvironmentVariable("BILITOUCH_BRAND_DOMAINS_ONLY") == "1"))
            _mainWindow.AppWindow.Show(false);
        else _mainWindow.Activate();

        if (!string.IsNullOrWhiteSpace(uiAuditOut))
        {
            _ = RunUiAuditAsync(uiAuditOut);
        }
        else if (smokeMode)
        {
            var reportOut = cmdArgs.SkipWhile(a => !string.Equals(a, "--report", StringComparison.OrdinalIgnoreCase))
                .Skip(1).FirstOrDefault();
            _ = RunPocSmokeAsync(reportOut);
        }
    }

    private async Task RunUiAuditAsync(string outDir)
    {
        var exitCode = 1;
        try
        {
            if (_mainWindow != null)
            {
                await _mainWindow.RunStageAAuditAsync(outDir);
                exitCode = 0;
            }
        }
        catch (Exception ex)
        {
            ReportError(ex);
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "error.txt"), ex.ToString());
        }
        finally
        {
            _uiDispatcher?.MarkShuttingDown();
            _mainWindow?.Close();
            Environment.Exit(exitCode);
        }
    }

    internal async Task SilentCheckUpdateAsync()
    {
        try
        {
            await Task.Delay(5000);
            var info = await CoreUpdateService.CheckLatestAsync(VersionText);
            if (info != null && !string.Equals(CoreSvc.Settings.SkippedVersion, info.TagName.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
            {
                _uiDispatcher?.BeginInvoke(() =>
                {
                    if (_mainWindow != null)
                        _ = _mainWindow.ShowUpdatePromptAsync(info, allowSkip: true);
                });
            }
        }
        catch { }
    }

    private async Task RunPocSmokeAsync(string? reportOutPath)
    {
        var exitCode = 1;
        try
        {
            var probeVideo = HomePage.FindLocalProbeVideo();
            if (probeVideo == null)
            {
                WriteSmokeReport(reportOutPath, new { passed = false, error = "artifacts/vmem-probe/motion-1080.mp4 not found" });
            }
            else if (_mainWindow != null)
            {
                var imgOut = string.IsNullOrWhiteSpace(reportOutPath)
                    ? null
                    : Path.Combine(Path.GetDirectoryName(reportOutPath)!, "danmaku-verify.bmp");
                var report = await _mainWindow.RunPlayerSmokeProbeAsync(probeVideo, imgOut);
                exitCode = report.Passed ? 0 : 1;
                WriteSmokeReport(reportOutPath, new
                {
                    passed = report.Passed,
                    version = VersionText,
                    arch = RuntimeInformation.ProcessArchitecture.ToString(),
                    os = RuntimeInformation.OSDescription,
                    selfContainedWinAppSdk = File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.ui.xaml.dll")),
                    libmpvPath = LibMpvNative.ResolvedDllPath ?? LibMpvNative.FindLibMpvPath(),
                    engineVersion = report.EngineVersion,
                    videoOutput = report.VideoOutput,
                    hwdecActive = report.HwdecActive,
                    videoWidth = report.VideoWidth,
                    videoHeight = report.VideoHeight,
                    videoRenderedFrames = report.VideoRenderedFrames,
                    win2dDrawFrames = report.Win2DDrawFrames,
                    win2dFps = report.Win2DFps,
                    win2dLastDrawMs = report.Win2DLastDrawMs,
                    activeDanmakuPeak = report.ActiveDanmakuPeak,
                    probeNonBlackPixels = report.ProbeNonBlackPixels,
                    probeDanmakuAccentPixels = report.ProbeDanmakuAccentPixels,
                    probeImagePath = report.ProbeImagePath,
                    enhancementVerified = report.EnhancementVerified,
                    enhancementMeanPixelDelta = report.EnhancementMeanPixelDelta,
                    enhancementChangedPixelRatio = report.EnhancementChangedPixelRatio,
                    enhancementGpuAdapter = report.EnhancementGpuAdapter,
                    enhancementSummary = report.EnhancementSummary,
                    initialDetailedEnhancement = report.InitialDetailedEnhancement,
                    initialOutputResolution = report.InitialOutputResolution,
                    initialColorInfo = report.InitialColorInfo,
                    error = report.Error
                });
            }
        }
        catch (Exception ex)
        {
            ReportError(ex);
            WriteSmokeReport(reportOutPath, new { passed = false, error = ex.ToString() });
        }
        finally
        {
            _uiDispatcher?.MarkShuttingDown();
            _mainWindow?.Close();
            Environment.Exit(exitCode);
        }
    }

    private static void WriteSmokeReport(string? path, object payload)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        if (!string.IsNullOrWhiteSpace(path))
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, json);
        }
        Console.WriteLine(json);
    }

    public static void ReportError(Exception ex)
    {
        try
        {
            var path = string.IsNullOrEmpty(AppPaths.DataDir)
                ? Path.Combine(Path.GetTempPath(), "bilitouch-winui-errors.txt")
                : Path.Combine(AppPaths.DataDir, "winui-errors.txt");
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n");
        }
        catch { }
    }
}
