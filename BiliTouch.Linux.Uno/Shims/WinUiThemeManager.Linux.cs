using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using BackdropMaterial = BiliTouch.Models.BackdropMaterial;
using Path = System.IO.Path;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// Linux/Skia 1:1 影子实现（严格对齐原版 WinUiThemeManager 全部色值、装扮皮肤、对比度推导与字体系统）：
/// - 消除对 Windows Registry 与 Win11 MicaController 的强依赖；
/// - 自动读取 KDE Plasma 深浅色与系统强调色；
/// - 在 Linux 下将 Segoe Fluent Icons / MDL2 自动映射到 Uno 内置 Fluent 图标字体，杜绝图标方块。
/// </summary>
public static class WinUiThemeManager
{
    public const string SkinStarParty = "StarParty";
    public const string SkinPhantomBlade = "PhantomBladeZero";
    public const string SkinHonkaiStarRail = "HonkaiStarRail";
    public const string AccentSystemSentinel = "system";

    public static readonly Color DefaultBiliPink = Color.FromArgb(255, 0xFB, 0x72, 0x99);

    public static readonly (string Name, string Hex)[] AccentSwatches =
    [
        ("哔哩粉", "#FB7299"),
        ("天依蓝", "#00AEEC"),
        ("樱花桃", "#FF5C8D"),
        ("初音青", "#16B3A3"),
        ("星穹紫", "#7C66FF"),
        ("琥珀橙", "#F08C2E"),
        ("绯红", "#E5484D"),
        ("青翠绿", "#2EB872"),
        ("冷灰蓝", "#4B6CB7"),
        ("蔚蓝", "#0078D4"),
        ("曜石金", "#B68050"),
        ("珊瑚红", "#FF6B6B"),
        ("薰衣草", "#9B7EDE"),
        ("薄荷绿", "#20C997"),
        ("焦糖棕", "#C27D38"),
        ("静谧靛", "#3B5BDB")
    ];

    private static readonly List<WeakReference<Window>> TrackedWindows = new();
    private static readonly UISettings SystemUiSettings = new();
    private static readonly Dictionary<string, BitmapImage> SkinImageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<DependencyObject, StrongBox<int>> StampedFontVersions = new();
    private static int _fontVersion = 1;
    private static string _lastFontSource = "";
    private static DispatcherTimer? _x11TitleSyncTimer;

    public static bool IsDark { get; private set; }
    public static Color CurrentAccent { get; private set; } = DefaultBiliPink;
    public static FontFamily CurrentFontFamily { get; private set; } =
        new("HarmonyOS Sans SC, Noto Sans CJK SC, Segoe UI Variable Text, Microsoft YaHei UI");

    public static event Action? ThemeChanged;
    public static event Action? SkinChanged;

    public static bool IsSkinEnabled => CoreSvc.Settings.SkinId is SkinStarParty or SkinPhantomBlade or SkinHonkaiStarRail;
    public static bool IsStarParty => CoreSvc.Settings.SkinId == SkinStarParty;
    public static bool IsPhantomBlade => CoreSvc.Settings.SkinId == SkinPhantomBlade;
    public static bool IsHonkaiStarRail => CoreSvc.Settings.SkinId == SkinHonkaiStarRail;
    public static bool UsesLargePuzzleArt => IsStarParty || IsHonkaiStarRail;
    public static bool IsAccentSystem => string.Equals(CoreSvc.Settings.AccentColor?.Trim(), AccentSystemSentinel, StringComparison.OrdinalIgnoreCase);

    internal static FontFamily? ResolveLinuxSymbolFont()
    {
        if (Application.Current?.Resources.TryGetValue("SymbolThemeFontFamily", out var v) == true && v is FontFamily ff)
            return ff;
        return new FontFamily("ms-appx:///Uno.Fonts.Fluent/Fonts/uno-fluentui-assets.ttf#Symbols");
    }

    public static void Init()
    {
        CoreHost.ApplyFontId = _ => ApplyAll();
        try
        {
            SystemUiSettings.ColorValuesChanged += (_, _) =>
            {
                WinUiDesktopTint.Invalidate();
                CoreHost.PostToUi(ApplyAll);
            };
        }
        catch { }
        ApplyAll();
    }

    public static void RegisterWindow(Window window)
    {
        TrackedWindows.RemoveAll(r => !r.TryGetTarget(out _));
        var isNew = !TrackedWindows.Any(r => r.TryGetTarget(out var w) && ReferenceEquals(w, window));
        if (isNew)
            TrackedWindows.Add(new WeakReference<Window>(window));
        ApplyToWindow(window);

        if (isNew && RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            AttachLinuxWindowHooks(window);
    }

    private static void AttachLinuxWindowHooks(Window window)
    {
        X11ImeFix.AttachWindow(window);
        X11WindowInterop.SyncWindowTitleAndPid(window, force: true);

        var typeName = window.GetType().Name;
        // 图片预览窗在原版未显式调 ConfigureCustomFramelessChrome，在 Linux KDE 下会出现系统双标题栏；在此统一去边框并补齐 Esc 关闭
        if (string.Equals(typeName, "ImagePreviewWindow", StringComparison.Ordinal))
        {
            WindowChromeHelper.ConfigureCustomFramelessChrome(window);
            X11WindowInterop.AttachWindowKeyDownEscapeClose(window);
        }
        else if (string.Equals(typeName, "LoginWindow", StringComparison.Ordinal))
        {
            X11WindowInterop.AttachWindowKeyDownEscapeClose(window);
        }
        else if (string.Equals(typeName, "BrowserWindow", StringComparison.Ordinal))
        {
            X11WindowInterop.AttachWindowKeyDownEscapeClose(window);
            // 给 BrowserWindow 顶栏 Row 0 显式赋予实色底刷，避免 X11AirspaceRenderHelper 裁切时把透明顶栏与关闭按钮区打洞穿透
            if (window.Content is Grid browserRoot && browserRoot.Children.Count > 0 && browserRoot.Children[0] is Grid topBarGrid)
            {
                topBarGrid.Background ??= Application.Current?.Resources["BiliAppBackgroundBrush"] as Brush;
            }
        }

        window.Activated += (_, _) => X11WindowInterop.SyncWindowTitleAndPid(window);
        window.Closed += (_, _) =>
        {
            if (string.Equals(typeName, "BrowserWindow", StringComparison.Ordinal))
                X11WindowInterop.DisposeHostedWebViews(window);
            X11WindowInterop.WakeWindowEventLoop(window);
            if (string.Equals(typeName, "MainWindow", StringComparison.Ordinal))
            {
                X11ImeFix.ShutdownCleanup();
                WinUiTrayService.Instance.Dispose();
            }
        };

        EnsureX11TitleSyncTimer();
    }

    private static void EnsureX11TitleSyncTimer()
    {
        if (_x11TitleSyncTimer != null) return;
        try
        {
            _x11TitleSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _x11TitleSyncTimer.Tick += (_, _) =>
            {
                for (var i = TrackedWindows.Count - 1; i >= 0; i--)
                {
                    if (TrackedWindows[i].TryGetTarget(out var w))
                        X11WindowInterop.SyncWindowTitleAndPid(w);
                    else
                        TrackedWindows.RemoveAt(i);
                }
            };
            _x11TitleSyncTimer.Start();
        }
        catch { }
    }

    public static void ToggleLightDark()
    {
        var next = IsDark ? AppTheme.Light : AppTheme.Dark;
        CoreSvc.Settings.ThemeMode = next;
        CoreSvc.Settings.Save();
        ApplyAll();
    }

    public static void SetThemeMode(AppTheme mode)
    {
        CoreSvc.Settings.ThemeMode = mode;
        CoreSvc.Settings.Save();
        ApplyAll();
    }

    public static void SetBackdrop(BackdropMaterial material)
    {
        CoreSvc.Settings.AcrylicMaterial = material;
        CoreSvc.Settings.Save();
        ApplyAll();
    }

    public static void SetAccentHex(string hex, bool persist = true)
    {
        CoreSvc.Settings.AccentColor = hex?.Trim() ?? "";
        if (persist) CoreSvc.Settings.Save();
        ApplyAll();
    }

    public static void SetSkin(string skinId, bool effects = true, bool useAccent = true)
    {
        var normalized = skinId is SkinStarParty or SkinPhantomBlade or SkinHonkaiStarRail ? skinId : "";
        var changed = !string.Equals(CoreSvc.Settings.SkinId, normalized, StringComparison.OrdinalIgnoreCase);
        CoreSvc.Settings.SkinId = normalized;
        CoreSvc.Settings.SkinEffects = effects;
        CoreSvc.Settings.SkinUseAccent = useAccent;
        CoreSvc.Settings.Save();
        if (!IsPhantomBlade || !effects) WinUiThemeAudio.Stop();
        if (changed)
        {
            EvictUnusedSkinImages(normalized);
            if (string.IsNullOrEmpty(normalized))
                SkinSurfaceControl.ReleaseSharedTextures();
            WinUiImageCache.TrimMemoryCache();
        }
        ApplyAll();
        SafeInvoke(SkinChanged);
        if (changed)
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }

    private static void EvictUnusedSkinImages(string activeSkinId)
    {
        var toRemove = new List<string>();
        foreach (var key in SkinImageCache.Keys)
        {
            // 保留设置页 3 张小尺寸预览缩略图（@preview），其余旧皮肤全分辨率大图切走立即回收
            if (key.EndsWith("@preview", StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(activeSkinId) || !key.StartsWith(activeSkinId + "/", StringComparison.OrdinalIgnoreCase))
                toRemove.Add(key);
        }
        foreach (var k in toRemove)
            SkinImageCache.Remove(k);
    }

    public static void NotifySkinChanged() => SafeInvoke(SkinChanged);

    public static void ApplyAll()
    {
        IsDark = ResolveIsDark(CoreSvc.Settings.ThemeMode);
        ApplyPaletteResources(IsDark);
        ApplyBackdropSurfaceOverrides(IsDark, CoreSvc.Settings.AcrylicMaterial);
        ApplyAccentResources(IsDark);
        ApplyFontResource();

        foreach (var wr in TrackedWindows.ToArray())
        {
            if (wr.TryGetTarget(out var w))
                ApplyToWindow(w);
        }

        SafeInvoke(ThemeChanged);
    }

    private static void SafeInvoke(Action? evt)
    {
        if (evt == null) return;
        foreach (var d in evt.GetInvocationList())
        {
            try { ((Action)d)(); } catch { }
        }
    }

    public static void ApplyToWindow(Window window)
    {
        try
        {
            if (window.Content is FrameworkElement fe)
            {
                fe.RequestedTheme = IsDark ? ElementTheme.Dark : ElementTheme.Light;
                ApplyFontToSubtree(fe);
                RefreshLiveAccentControls(fe);
            }

            if (window.AppWindow?.TitleBar is { } tb)
            {
                tb.ButtonBackgroundColor = Color.FromArgb(0, 0, 0, 0);
                tb.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
                tb.ButtonForegroundColor = IsDark ? Color.FromArgb(255, 244, 244, 244) : Color.FromArgb(255, 26, 26, 26);
                tb.ButtonHoverForegroundColor = IsDark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 0, 0, 0);
                tb.ButtonHoverBackgroundColor = IsDark ? Color.FromArgb(0x16, 255, 255, 255) : Color.FromArgb(0x14, 0, 0, 0);
            }
        }
        catch { }
    }

    public static BitmapImage? GetSkinImage(string relativeName, string? explicitFolder = null)
    {
        var folder = explicitFolder ?? (IsPhantomBlade ? SkinPhantomBlade : IsHonkaiStarRail ? SkinHonkaiStarRail : SkinStarParty);
        if (explicitFolder == null && !IsSkinEnabled) return null;
        var isPreview = explicitFolder != null;
        var key = isPreview ? $"{folder}/{relativeName}@preview" : $"{folder}/{relativeName}";
        if (SkinImageCache.TryGetValue(key, out var cached)) return cached;

        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", folder);
        var png = Path.Combine(dir, relativeName + ".png");
        var jpg = Path.Combine(dir, relativeName + ".jpg");
        var full = File.Exists(png) ? png : (File.Exists(jpg) ? jpg : null);
        if (full == null) return null;
        var bmp = new BitmapImage
        {
            DecodePixelWidth = isPreview ? 360 : 0,
            UriSource = new Uri(full)
        };
        SkinImageCache[key] = bmp;
        return bmp;
    }

    private static bool ResolveIsDark(AppTheme mode)
    {
        if (mode == AppTheme.Dark) return true;
        if (mode == AppTheme.Light) return false;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var kde = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "kdeglobals");
                if (File.Exists(kde))
                {
                    var inWindow = false;
                    foreach (var rawLine in File.ReadLines(kde))
                    {
                        var line = rawLine.Trim();
                        if (line.StartsWith('[')) { inWindow = line.Equals("[Colors:Window]", StringComparison.OrdinalIgnoreCase); continue; }
                        if (inWindow && line.StartsWith("BackgroundNormal=", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = line["BackgroundNormal=".Length..].Split(',');
                            if (parts.Length >= 3 && int.TryParse(parts[0], out var r) && int.TryParse(parts[1], out var g) && int.TryParse(parts[2], out var b))
                                return (r * 299 + g * 587 + b * 114) < 128000;
                        }
                    }
                }
            }
            var bg = SystemUiSettings.GetColorValue(UIColorType.Background);
            return (bg.R * 299 + bg.G * 587 + bg.B * 114) < 128000;
        }
        catch { return false; }
    }

    private static void ApplyPaletteResources(bool dark)
    {
        if (!dark)
        {
            SetBrush("BiliWindowBaseBrush", Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
            SetBrush("BiliAppBackgroundBrush", Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
            SetBrush("BiliSideBarBackgroundBrush", Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
            SetBrush("BiliCardBackgroundBrush", Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliCardBorderBrush", Color.FromArgb(0x14, 0, 0, 0));
            SetBrush("BiliDividerBrush", Color.FromArgb(0x10, 0, 0, 0));
            SetBrush("BiliTextPrimaryBrush", Color.FromArgb(255, 0x1A, 0x1A, 0x1A));
            SetBrush("BiliTextSecondaryBrush", Color.FromArgb(255, 0x61, 0x61, 0x61));
            SetBrush("BiliTextTertiaryBrush", Color.FromArgb(255, 0x90, 0x90, 0x90));
            SetBrush("BiliControlFillDefaultBrush", Color.FromArgb(0x0A, 0, 0, 0));
            SetBrush("BiliControlFillHoverBrush", Color.FromArgb(0x14, 0, 0, 0));
            SetBrush("BiliControlFillPressedBrush", Color.FromArgb(0x1F, 0, 0, 0));
            SetBrush("BiliNavItemHoverBrush", Color.FromArgb(0x0A, 0, 0, 0));
            SetBrush("BiliFloatingFillBrush", Color.FromArgb(255, 0xE8, 0xEA, 0xED));
            SetBrush("BiliFloatingFillHoverBrush", Color.FromArgb(255, 0xDD, 0xE0, 0xE4));
            SetBrush("BiliFloatingFillPressedBrush", Color.FromArgb(255, 0xCF, 0xD3, 0xD8));
            SetBrush("BiliOverlaySurfaceBrush", Color.FromArgb(255, 0xE8, 0xEA, 0xED));
            SetBrush("BiliInputBackgroundBrush", Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliInputBorderBrush", Color.FromArgb(0x22, 0, 0, 0));
            SetBrush("BiliFlyoutBackgroundBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliFlyoutBorderBrush", Color.FromArgb(0x1A, 0, 0, 0));
            SetBrush("BiliFlyoutItemHoverBrush", Color.FromArgb(0x14, 0, 0, 0));
            SetBrush("BiliInfoBarBackgroundBrush", Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliPlaceholderBrush", Color.FromArgb(0x0D, 0, 0, 0));
            SetBrush("BiliDurationBadgeBrush", Color.FromArgb(0xA6, 0, 0, 0));
            SetBrush("BiliToastBackgroundBrush", Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliToastBorderBrush", Color.FromArgb(0x26, 0, 0, 0));
            SetBrush("BiliScrollThumbBrush", Color.FromArgb(0x33, 0, 0, 0));
            SetBrush("BiliScrollThumbHoverBrush", Color.FromArgb(0x66, 0, 0, 0));
            SetBrush("BiliDangerTextBrush", Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
        }
        else
        {
            SetBrush("BiliWindowBaseBrush", Color.FromArgb(255, 0x20, 0x20, 0x20));
            SetBrush("BiliAppBackgroundBrush", Color.FromArgb(255, 0x20, 0x20, 0x20));
            SetBrush("BiliSideBarBackgroundBrush", Color.FromArgb(255, 0x20, 0x20, 0x20));
            SetBrush("BiliCardBackgroundBrush", Color.FromArgb(255, 0x2E, 0x2E, 0x2E));
            SetBrush("BiliCardBorderBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliDividerBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliTextPrimaryBrush", Color.FromArgb(255, 0xF4, 0xF4, 0xF4));
            SetBrush("BiliTextSecondaryBrush", Color.FromArgb(255, 0xB0, 0xB0, 0xB0));
            SetBrush("BiliTextTertiaryBrush", Color.FromArgb(255, 0x8C, 0x8C, 0x8C));
            SetBrush("BiliControlFillDefaultBrush", Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliControlFillHoverBrush", Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliControlFillPressedBrush", Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliNavItemHoverBrush", Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliFloatingFillBrush", Color.FromArgb(255, 0x2D, 0x2D, 0x2D));
            SetBrush("BiliFloatingFillHoverBrush", Color.FromArgb(255, 0x33, 0x33, 0x33));
            SetBrush("BiliFloatingFillPressedBrush", Color.FromArgb(255, 0x3E, 0x3E, 0x3E));
            SetBrush("BiliOverlaySurfaceBrush", Color.FromArgb(255, 0x2D, 0x2D, 0x2D));
            SetBrush("BiliInputBackgroundBrush", Color.FromArgb(0x8C, 0x32, 0x32, 0x32));
            SetBrush("BiliInputBorderBrush", Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliFlyoutBackgroundBrush", Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B));
            SetBrush("BiliFlyoutBorderBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliFlyoutItemHoverBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliInfoBarBackgroundBrush", Color.FromArgb(0xD9, 0x2E, 0x2E, 0x2E));
            SetBrush("BiliPlaceholderBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliDurationBadgeBrush", Color.FromArgb(0xCC, 0, 0, 0));
            SetBrush("BiliToastBackgroundBrush", Color.FromArgb(0xF0, 0x2C, 0x2C, 0x2C));
            SetBrush("BiliToastBorderBrush", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliScrollThumbBrush", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliScrollThumbHoverBrush", Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF));
            SetBrush("BiliDangerTextBrush", Color.FromArgb(255, 0xFF, 0x7B, 0x6E));
        }
    }

    private static void ApplyBackdropSurfaceOverrides(bool dark, BackdropMaterial material)
    {
        // Linux X11 Skia 窗口为不透明顶层表面：Mica/MicaAlt 保留壁纸色调的实色融合，避免透明背景发黑
        if (material == BackdropMaterial.None)
        {
            var appBase = dark ? Color.FromArgb(255, 0x20, 0x20, 0x20) : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
            var railBase = dark ? Color.FromArgb(255, 0x1D, 0x1D, 0x1D) : Color.FromArgb(255, 0xEF, 0xEF, 0xEF);
            SetBrush("BiliAppBackgroundBrush", appBase);
            SetBrush("BiliSideBarBackgroundBrush", railBase);
            return;
        }

        if (material is BackdropMaterial.Mica or BackdropMaterial.MicaAlt)
        {
            var alt = material == BackdropMaterial.MicaAlt;
            var chroma = dark ? WinUiDesktopTint.DarkChroma : WinUiDesktopTint.LightChroma;
            var tinted = dark
                ? WinUiDesktopTint.TintedBase(0.13, alt ? chroma * 0.8 : chroma)
                : WinUiDesktopTint.TintedBase(0.95, alt ? chroma * 0.8 : chroma);
            var railTinted = dark
                ? WinUiDesktopTint.TintedBase(0.11, chroma)
                : WinUiDesktopTint.TintedBase(0.92, chroma);
            SetBrush("BiliAppBackgroundBrush", tinted);
            SetBrush("BiliSideBarBackgroundBrush", railTinted);
            return;
        }

        var acrylicBase = dark
            ? WinUiDesktopTint.TintedBase(0.16, 0.055)
            : WinUiDesktopTint.TintedBase(0.96, 0.030);
        var sideBase = dark
            ? WinUiDesktopTint.TintedBase(0.14, 0.055)
            : WinUiDesktopTint.TintedBase(0.93, 0.030);
        SetBrush("BiliAppBackgroundBrush", acrylicBase);
        SetBrush("BiliSideBarBackgroundBrush", sideBase);
        SetBrush("BiliCardBackgroundBrush", dark ? Color.FromArgb(255, 0x2A, 0x2A, 0x2A) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliInfoBarBackgroundBrush", dark ? Color.FromArgb(255, 0x2A, 0x2A, 0x2A) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliInputBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xF6, 0xF7, 0xF9));
        SetBrush("BiliFlyoutBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliToastBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xF6, 0xF7, 0xF9));
    }

    private static void ApplyAccentResources(bool dark)
    {
        Color saved = IsAccentSystem
            ? ReadSystemAccent()
            : (TryParseHex(CoreSvc.Settings.AccentColor, out var parsed) ? parsed : DefaultBiliPink);

        var accent = IsSkinEnabled && CoreSvc.Settings.SkinUseAccent
            ? (IsPhantomBlade ? Color.FromArgb(255, 0xB6, 0x80, 0x50)
                : IsHonkaiStarRail ? Color.FromArgb(255, 0x33, 0x88, 0xE6)
                : Color.FromArgb(255, 0xFF, 0x26, 0x82))
            : saved;

        CurrentAccent = accent;
        var white = Color.FromArgb(255, 255, 255, 255);
        var black = Color.FromArgb(255, 0, 0, 0);

        var hover = Blend(accent, white, 0.12);
        var pressed = Blend(accent, black, 0.12);
        var soft = Color.FromArgb(0x1C, accent.R, accent.G, accent.B);
        var softStrong = dark ? Blend(accent, white, 0.30) : Color.FromArgb(0x2E, accent.R, accent.G, accent.B);
        var borderFill = Color.FromArgb(0x66, accent.R, accent.G, accent.B);
        var textStrong = dark ? Blend(accent, white, 0.28) : Blend(accent, black, 0.35);
        var textOnCard = dark ? accent : Blend(accent, black, 0.45);
        var onAccent = OnAccentFor(accent);

        SetBrush("BiliAccentBrush", accent);
        SetBrush("BiliAccentHoverBrush", hover);
        SetBrush("BiliAccentPressedBrush", pressed);
        SetBrush("BiliAccentSoftFillBrush", soft);
        SetBrush("BiliAccentSoftFillStrongBrush", softStrong);
        SetBrush("BiliAccentBorderFillBrush", borderFill);
        SetBrush("BiliAccentTextBrush", accent);
        SetBrush("BiliAccentTextStrongBrush", textStrong);
        SetBrush("BiliAccentTextOnCardBrush", textOnCard);
        SetBrush("BiliTextOnAccentBrush", onAccent);
        SetBrush("BiliTextOnAccentSecondaryBrush", onAccent);

        var res = Application.Current.Resources;
        res["SystemAccentColor"] = accent;
        res["SystemAccentColorLight1"] = hover;
        res["SystemAccentColorLight2"] = Blend(accent, white, 0.25);
        res["SystemAccentColorLight3"] = Blend(accent, white, 0.40);
        res["SystemAccentColorDark1"] = pressed;
        res["SystemAccentColorDark2"] = Blend(accent, black, 0.28);
        res["SystemAccentColorDark3"] = Blend(accent, black, 0.42);

        // 同步刷新 Uno FluentTheme 全套强调色画刷（含 MergedDictionaries 与 Light/Dark ThemeDictionaries），
        // 彻底根治装扮热切后 ToggleSwitch / Slider / CheckBox / ProgressBar 残留旧皮肤强调色
        var accentUpdates = new (string Key, Color Color)[]
        {
            ("AccentFillColorDefaultBrush", accent),
            ("AccentFillColorSecondaryBrush", hover),
            ("AccentFillColorTertiaryBrush", pressed),
            ("AccentFillColorSelectedTextBackgroundBrush", accent),
            ("SystemControlHighlightAccentBrush", accent),
            ("SystemControlHighlightAltAccentBrush", accent),
            ("SystemControlForegroundAccentBrush", accent),
            ("SystemControlBackgroundAccentBrush", accent),
            ("ToggleSwitchFillOn", accent),
            ("ToggleSwitchStrokeOn", accent),
            ("ToggleSwitchFillOnPointerOver", hover),
            ("ToggleSwitchStrokeOnPointerOver", hover),
            ("ToggleSwitchFillOnPressed", pressed),
            ("ToggleSwitchStrokeOnPressed", pressed),
            ("ToggleSwitchKnobFillOn", onAccent),
            ("ToggleSwitchKnobFillOnPointerOver", onAccent),
            ("ToggleSwitchKnobFillOnPressed", onAccent),
            ("SliderTrackValueFill", accent),
            ("SliderTrackValueFillPointerOver", hover),
            ("SliderTrackValueFillPressed", pressed),
            ("SliderTrackDecreaseBackgroundThemeBrush", accent),
            ("SliderThumbBackground", accent),
            ("SliderThumbBackgroundPointerOver", hover),
            ("SliderThumbBackgroundPressed", pressed),
            ("SliderThumbBackgroundThemeBrush", accent),
            ("ProgressBarForeground", accent),
            ("ProgressBarForegroundThemeBrush", accent),
            ("ProgressRingForegroundThemeBrush", accent),
            ("CheckBoxCheckBackgroundFillChecked", accent),
            ("CheckBoxCheckBackgroundStrokeChecked", accent),
            ("CheckBoxCheckBackgroundFillCheckedPointerOver", hover),
            ("CheckBoxCheckBackgroundFillCheckedPressed", pressed),
            ("RadioButtonOuterEllipseCheckedStroke", accent),
            ("RadioButtonOuterEllipseCheckedFill", accent)
        };

        foreach (var (k, c) in accentUpdates)
            SetBrush(k, c);
        UpdateBrushesInDictionaryTree(res, accentUpdates);
    }

    private static void UpdateBrushesInDictionaryTree(ResourceDictionary root, (string Key, Color Color)[] updates)
    {
        var visited = new HashSet<ResourceDictionary>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ResourceDictionary>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dict = stack.Pop();
            if (!visited.Add(dict)) continue;

            foreach (var (k, c) in updates)
            {
                try
                {
                    if (dict.ContainsKey(k) && dict[k] is SolidColorBrush scb)
                        scb.Color = c;
                }
                catch { }
            }

            try
            {
                foreach (var md in dict.MergedDictionaries)
                    if (md != null) stack.Push(md);
            }
            catch { }

            try
            {
                foreach (var td in dict.ThemeDictionaries.Values)
                    if (td is ResourceDictionary tdDict) stack.Push(tdDict);
            }
            catch { }
        }
    }

    /// <summary>直接刷新所有已挂载窗口内现有 ToggleSwitch 与 Slider 的模板视觉画刷，消除 Uno 缓存旧刷导致的强调色残留。</summary>
    private static void RefreshLiveAccentControls(DependencyObject root)
    {
        try
        {
            var accent = CurrentAccent;
            var white = Color.FromArgb(255, 255, 255, 255);
            var black = Color.FromArgb(255, 0, 0, 0);
            var hover = Blend(accent, white, 0.12);
            var pressed = Blend(accent, black, 0.12);
            var onAccent = OnAccentFor(accent);

            var stack = new Stack<DependencyObject>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is ToggleSwitch ts)
                {
                    SetLocalBrush(ts.Resources, "ToggleSwitchFillOn", accent);
                    SetLocalBrush(ts.Resources, "ToggleSwitchStrokeOn", accent);
                    SetLocalBrush(ts.Resources, "ToggleSwitchFillOnPointerOver", hover);
                    SetLocalBrush(ts.Resources, "ToggleSwitchFillOnPressed", pressed);
                    SetLocalBrush(ts.Resources, "ToggleSwitchKnobFillOn", onAccent);
                    UpdateToggleSwitchTemplateParts(ts, accent, onAccent);
                }
                else if (node is Slider sl)
                {
                    SetLocalBrush(sl.Resources, "SliderTrackValueFill", accent);
                    SetLocalBrush(sl.Resources, "SliderTrackValueFillPointerOver", hover);
                    SetLocalBrush(sl.Resources, "SliderTrackValueFillPressed", pressed);
                    SetLocalBrush(sl.Resources, "SliderThumbBackground", accent);
                    SetLocalBrush(sl.Resources, "SliderThumbBackgroundPointerOver", hover);
                    SetLocalBrush(sl.Resources, "SliderThumbBackgroundPressed", pressed);
                    UpdateSliderTemplateParts(sl, accent);
                }

                var count = VisualTreeHelper.GetChildrenCount(node);
                for (var i = 0; i < count; i++)
                    stack.Push(VisualTreeHelper.GetChild(node, i));
            }
        }
        catch { }
    }

    private static void SetLocalBrush(ResourceDictionary dict, string key, Color color)
    {
        try
        {
            if (dict.TryGetValue(key, out var val) && val is SolidColorBrush scb)
                scb.Color = color;
            else
                dict[key] = new SolidColorBrush(color);
        }
        catch { }
    }

    private static void UpdateToggleSwitchTemplateParts(ToggleSwitch ts, Color accent, Color onAccent)
    {
        try
        {
            var accentBrush = new SolidColorBrush(accent);
            var knobBrush = new SolidColorBrush(onAccent);
            var stack = new Stack<DependencyObject>();
            stack.Push(ts);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur is FrameworkElement fe)
                {
                    if (string.Equals(fe.Name, "SwitchKnobBounds", StringComparison.Ordinal))
                    {
                        if (fe is Rectangle r) { r.Fill = accentBrush; r.Stroke = accentBrush; }
                        else if (fe is Border b) { b.Background = accentBrush; b.BorderBrush = accentBrush; }
                    }
                    else if (string.Equals(fe.Name, "SwitchKnobOn", StringComparison.Ordinal))
                    {
                        if (fe is Shape sh) sh.Fill = knobBrush;
                        else if (fe is Border b) b.Background = knobBrush;
                    }
                }
                var count = VisualTreeHelper.GetChildrenCount(cur);
                for (var i = 0; i < count; i++)
                    stack.Push(VisualTreeHelper.GetChild(cur, i));
            }
        }
        catch { }
    }

    private static void UpdateSliderTemplateParts(Slider sl, Color accent)
    {
        try
        {
            var accentBrush = new SolidColorBrush(accent);
            var stack = new Stack<DependencyObject>();
            stack.Push(sl);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur is FrameworkElement fe)
                {
                    if (fe.Name is "HorizontalDecreaseRect" or "VerticalDecreaseRect")
                    {
                        if (fe is Shape sh) sh.Fill = accentBrush;
                        else if (fe is Border b) b.Background = accentBrush;
                    }
                    else if (fe.Name is "HorizontalThumb" or "VerticalThumb" && fe is Thumb thumb)
                    {
                        thumb.Background = accentBrush;
                        var tStack = new Stack<DependencyObject>();
                        tStack.Push(thumb);
                        while (tStack.Count > 0)
                        {
                            var tc = tStack.Pop();
                            if (tc is FrameworkElement tfe && tfe.Name is "SliderInnerThumb" or "ThumbInner")
                            {
                                if (tfe is Shape sh) sh.Fill = accentBrush;
                                else if (tfe is Border b) b.Background = accentBrush;
                            }
                            var tcCount = VisualTreeHelper.GetChildrenCount(tc);
                            for (var j = 0; j < tcCount; j++)
                                tStack.Push(VisualTreeHelper.GetChild(tc, j));
                        }
                    }
                }
                var count = VisualTreeHelper.GetChildrenCount(cur);
                for (var i = 0; i < count; i++)
                    stack.Push(VisualTreeHelper.GetChild(cur, i));
            }
        }
        catch { }
    }

    private static Color ReadSystemAccent()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var kde = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "kdeglobals");
                if (File.Exists(kde))
                {
                    foreach (var rawLine in File.ReadLines(kde))
                    {
                        var line = rawLine.Trim();
                        if (!line.StartsWith("AccentColor=", StringComparison.OrdinalIgnoreCase)) continue;
                        var parts = line["AccentColor=".Length..].Split(',');
                        if (parts.Length >= 3 && byte.TryParse(parts[0], out var r) && byte.TryParse(parts[1], out var g) && byte.TryParse(parts[2], out var b))
                            return Color.FromArgb(255, r, g, b);
                    }
                }
            }
        }
        catch { }
        return DefaultBiliPink;
    }

    private static Color OnAccentFor(Color accent)
    {
        static double Lin(double v) => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        var lum = 0.2126 * Lin(accent.R / 255.0) + 0.7152 * Lin(accent.G / 255.0) + 0.0722 * Lin(accent.B / 255.0);
        return lum > 0.6 ? Color.FromArgb(255, 0x20, 0x20, 0x20) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
    }

    public static string ResolveFontFamilySource(string? id)
    {
        var normalized = (id ?? "System").Trim();
        var baseDir = AppContext.BaseDirectory;
        switch (normalized)
        {
            case "HarmonyOS":
            {
                var file = Path.Combine(baseDir, "Assets", "Fonts", "HarmonyOS_Sans_SC_Regular.ttf");
                if (File.Exists(file))
                    return "ms-appx:///Assets/Fonts/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans SC";
                return "HarmonyOS Sans SC, Noto Sans CJK SC, Microsoft YaHei UI";
            }
            case "JingNan":
            case "BoBoHei":
            {
                var file = Path.Combine(baseDir, "Assets", "Fonts", "JingNanBoBoHei-Bold.ttf");
                if (File.Exists(file))
                    return "ms-appx:///Assets/Fonts/JingNanBoBoHei-Bold.ttf#荆南波波黑";
                return "荆南波波黑, HarmonyOS Sans SC, Noto Sans CJK SC";
            }
            default:
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    var bundled = Path.Combine(baseDir, "Assets", "Fonts", "HarmonyOS_Sans_SC_Regular.ttf");
                    if (File.Exists(bundled))
                        return "ms-appx:///Assets/Fonts/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans SC";
                    return "Microsoft YaHei UI, HarmonyOS Sans SC, Noto Sans CJK SC, Sans";
                }
                return "Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI, Microsoft YaHei";
            }
        }
    }

    private static void ApplyFontResource()
    {
        var family = ResolveFontFamilySource(CoreSvc.Settings.FontId);
        if (!string.Equals(family, _lastFontSource, StringComparison.Ordinal))
        {
            _lastFontSource = family;
            _fontVersion++;
        }
        CurrentFontFamily = new FontFamily(family);
        if (Application.Current?.Resources is { } res)
        {
            res["BiliAppFontFamily"] = CurrentFontFamily;
            res["ContentControlThemeFontFamily"] = CurrentFontFamily;
        }
    }

    private static bool IsIconFont(FontFamily? ff)
    {
        var src = ff?.Source;
        if (string.IsNullOrEmpty(src)) return false;
        return src.Contains("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase)
            || src.Contains("Segoe MDL2 Assets", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtectedFont(FontFamily? ff)
    {
        var src = ff?.Source;
        if (string.IsNullOrEmpty(src)) return false;
        return src.Contains("Icons", StringComparison.OrdinalIgnoreCase)
            || src.Contains("MDL2", StringComparison.OrdinalIgnoreCase)
            || src.Contains("Symbol", StringComparison.OrdinalIgnoreCase)
            || src.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
            || src.Contains("Cascadia", StringComparison.OrdinalIgnoreCase)
            || src.Contains("Courier", StringComparison.OrdinalIgnoreCase);
    }

    public static void ApplyFontToSubtree(DependencyObject? root, bool force = false)
    {
        if (root == null) return;
        var box = StampedFontVersions.GetOrCreateValue(root);
        if (!force && box.Value == _fontVersion)
            return;
        box.Value = _fontVersion;

        var symbolFont = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? ResolveLinuxSymbolFont() : null;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is Microsoft.UI.Xaml.Controls.FontIcon fi)
            {
                if (symbolFont != null && IsIconFont(fi.FontFamily))
                    fi.FontFamily = symbolFont;
                continue;
            }

            if (node is Microsoft.UI.Xaml.Controls.TextBlock tb)
            {
                if (symbolFont != null && IsIconFont(tb.FontFamily))
                    tb.FontFamily = symbolFont;
                else if (!IsProtectedFont(tb.FontFamily))
                    tb.FontFamily = CurrentFontFamily;
            }
            else if (node is Microsoft.UI.Xaml.Controls.Control ctrl)
            {
                if (symbolFont != null && IsIconFont(ctrl.FontFamily))
                    ctrl.FontFamily = symbolFont;
                else if (!IsProtectedFont(ctrl.FontFamily))
                    ctrl.FontFamily = CurrentFontFamily;
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    private static void SetBrush(string key, Color color)
    {
        if (Application.Current?.Resources.TryGetValue(key, out var val) == true && val is SolidColorBrush scb)
            scb.Color = color;
        else if (Application.Current != null)
            Application.Current.Resources[key] = new SolidColorBrush(color);
    }

    public static bool TryParseHex(string? hex, out Color color)
    {
        color = DefaultBiliPink;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            color = Color.FromArgb(255, r, g, b);
            return true;
        }
        return false;
    }

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromArgb(255, Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }
}
