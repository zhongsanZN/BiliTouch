using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiliTouch.Models;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 1:1 复刻原版 WPF ThemeService + AppTypography + SkinService：
/// 精确色板（浅/深）、桌面壁纸平均色云母/亚克力反解、WCAG 对比度强调色推导、装扮皮肤与自定义字体。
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
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, System.Runtime.CompilerServices.StrongBox<int>> StampedFontVersions = new();
    private static int _fontVersion = 1;
    private static string _lastFontSource = "";

    public static bool IsDark { get; private set; }
    public static Color CurrentAccent { get; private set; } = DefaultBiliPink;
    public static FontFamily CurrentFontFamily { get; private set; } =
        new("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI, Microsoft YaHei");

    public static event Action? ThemeChanged;
    public static event Action? SkinChanged;

    public static bool IsSkinEnabled => CoreSvc.Settings.SkinId is SkinStarParty or SkinPhantomBlade or SkinHonkaiStarRail;
    public static bool IsStarParty => CoreSvc.Settings.SkinId == SkinStarParty;
    public static bool IsPhantomBlade => CoreSvc.Settings.SkinId == SkinPhantomBlade;
    public static bool IsHonkaiStarRail => CoreSvc.Settings.SkinId == SkinHonkaiStarRail;
    public static bool UsesLargePuzzleArt => IsStarParty || IsHonkaiStarRail;
    public static bool IsAccentSystem => string.Equals(CoreSvc.Settings.AccentColor?.Trim(), AccentSystemSentinel, StringComparison.OrdinalIgnoreCase);

    public static void Init()
    {
        CoreHost.ApplyFontId = _ => ApplyAll();
        SystemUiSettings.ColorValuesChanged += (_, _) =>
        {
            WinUiDesktopTint.Invalidate();
            CoreHost.PostToUi(ApplyAll);
        };
        ApplyAll();
    }

    public static void RegisterWindow(Window window)
    {
        TrackedWindows.RemoveAll(r => !r.TryGetTarget(out _));
        if (!TrackedWindows.Any(r => r.TryGetTarget(out var w) && ReferenceEquals(w, window)))
            TrackedWindows.Add(new WeakReference<Window>(window));
        ApplyToWindow(window);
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
        CoreSvc.Settings.SkinId = skinId is SkinStarParty or SkinPhantomBlade or SkinHonkaiStarRail ? skinId : "";
        CoreSvc.Settings.SkinEffects = effects;
        CoreSvc.Settings.SkinUseAccent = useAccent;
        CoreSvc.Settings.Save();
        if (!IsPhantomBlade || !effects) WinUiThemeAudio.Stop();
        ApplyAll();
        SafeInvoke(SkinChanged);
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
            try
            {
                ((Action)d)();
            }
            catch
            {
                // 单个已销毁次级窗口/控件异常绝不阻断其余存活窗口刷新主题
            }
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
            }

            var mat = CoreSvc.Settings.AcrylicMaterial;
            switch (mat)
            {
                case BackdropMaterial.Mica when MicaController.IsSupported():
                    if (window.SystemBackdrop is not MicaBackdrop mb || mb.Kind != MicaKind.Base)
                        window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                    break;
                case BackdropMaterial.MicaAlt when MicaController.IsSupported():
                    if (window.SystemBackdrop is not MicaBackdrop mbAlt || mbAlt.Kind != MicaKind.BaseAlt)
                        window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                    break;
                case BackdropMaterial.Acrylic when DesktopAcrylicController.IsSupported():
                    if (window.SystemBackdrop is not DesktopAcrylicBackdrop)
                        window.SystemBackdrop = new DesktopAcrylicBackdrop();
                    break;
                default:
                    window.SystemBackdrop = null;
                    break;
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
        var key = $"{folder}/{relativeName}";
        if (SkinImageCache.TryGetValue(key, out var cached)) return cached;

        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", folder);
        var png = Path.Combine(dir, relativeName + ".png");
        var jpg = Path.Combine(dir, relativeName + ".jpg");
        var full = File.Exists(png) ? png : (File.Exists(jpg) ? jpg : null);
        if (full == null) return null;
        var bmp = new BitmapImage(new Uri(full));
        SkinImageCache[key] = bmp;
        return bmp;
    }

    private static bool ResolveIsDark(AppTheme mode)
    {
        if (mode == AppTheme.Dark) return true;
        if (mode == AppTheme.Light) return false;
        var bg = SystemUiSettings.GetColorValue(UIColorType.Background);
        return (bg.R * 299 + bg.G * 587 + bg.B * 114) < 128000;
    }

    /// <summary>1:1 对齐 Colors.Light.xaml / Colors.Dark.xaml 精确色值。</summary>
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

    /// <summary>1:1 对齐 ThemeService.ApplyAcrylicSurfaces（含云母壁纸色调 + 亚克力通透度反解）。</summary>
    private static void ApplyBackdropSurfaceOverrides(bool dark, BackdropMaterial material)
    {
        if (material == BackdropMaterial.None)
        {
            // 纯色模式：与 WPF WindowSolid + Colors.*.xaml 合成结果一致（页面与侧栏干净实色）
            var appBase = dark ? Color.FromArgb(255, 0x20, 0x20, 0x20) : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
            var railBase = dark ? Color.FromArgb(255, 0x1D, 0x1D, 0x1D) : Color.FromArgb(255, 0xEF, 0xEF, 0xEF);
            SetBrush("BiliAppBackgroundBrush", appBase);
            SetBrush("BiliSideBarBackgroundBrush", railBase);
            return;
        }

        if (material is BackdropMaterial.Mica or BackdropMaterial.MicaAlt)
        {
            var alt = material == BackdropMaterial.MicaAlt;
            var target = alt ? 0.66 : 0.74;
            var chroma = dark ? WinUiDesktopTint.DarkChroma : WinUiDesktopTint.LightChroma;
            var tinted = dark
                ? WinUiDesktopTint.TintedBase(0.13, alt ? chroma * 0.8 : chroma)
                : WinUiDesktopTint.TintedBase(0.93, alt ? chroma * 0.8 : chroma);
            SetBrush("BiliAppBackgroundBrush", WithAlpha(tinted, (byte)Math.Round(target * 255)));

            var railTinted = dark
                ? WinUiDesktopTint.TintedBase(0.13, chroma)
                : WinUiDesktopTint.TintedBase(0.93, chroma);
            SetBrush("BiliSideBarBackgroundBrush", WithAlpha(railTinted, (byte)Math.Round((alt ? 0.50 : 0.58) * 255)));
            return;
        }

        // Acrylic
        var targetOpacity = Math.Clamp(
            (dark ? CoreSvc.Settings.AcrylicOpacityDark : CoreSvc.Settings.AcrylicOpacityLight) / 100.0, 0, 1);
        var acrylicBase = dark
            ? WinUiDesktopTint.TintedBase(0.30, 0.055)
            : WinUiDesktopTint.TintedBase(0.985, 0.030);
        var alpha = (byte)Math.Round(targetOpacity * 255);
        var sideAlpha = (byte)Math.Round(Math.Clamp(targetOpacity * 0.75, 0.12, 0.96) * 255);

        SetBrush("BiliAppBackgroundBrush", WithAlpha(acrylicBase, alpha));
        SetBrush("BiliSideBarBackgroundBrush", WithAlpha(acrylicBase, sideAlpha));
        SetBrush("BiliCardBackgroundBrush", dark ? Color.FromArgb(255, 0x2A, 0x2A, 0x2A) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliInfoBarBackgroundBrush", dark ? Color.FromArgb(255, 0x2A, 0x2A, 0x2A) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliInputBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xF6, 0xF7, 0xF9));
        SetBrush("BiliFlyoutBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xFC, 0xFC, 0xFD));
        SetBrush("BiliToastBackgroundBrush", dark ? Color.FromArgb(255, 0x2E, 0x2E, 0x2E) : Color.FromArgb(255, 0xF6, 0xF7, 0xF9));
        SetBrush("BiliFloatingFillBrush", dark ? Color.FromArgb(0xC7, 0x2A, 0x2A, 0x2A) : Color.FromArgb(0xB3, 0xEC, 0xED, 0xEF));
        SetBrush("BiliFloatingFillHoverBrush", dark ? Color.FromArgb(0xD9, 0x33, 0x33, 0x33) : Color.FromArgb(0xC7, 0xE2, 0xE4, 0xE7));
        SetBrush("BiliFloatingFillPressedBrush", dark ? Color.FromArgb(0xEB, 0x3E, 0x3E, 0x3E) : Color.FromArgb(0xD9, 0xD5, 0xD9, 0xDE));
    }

    /// <summary>1:1 对齐 ThemeService.ApplyAccent（含 WCAG OnAccentFor 与 AccentTextOnCardBrush）。</summary>
    private static void ApplyAccentResources(bool dark)
    {
        Color saved;
        if (IsAccentSystem)
            saved = ReadSystemAccent();
        else
            saved = TryParseHex(CoreSvc.Settings.AccentColor, out var parsed) ? parsed : DefaultBiliPink;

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

        // 同步 WinUI 3 内置强调色
        var res = Application.Current.Resources;
        res["SystemAccentColor"] = accent;
        res["SystemAccentColorLight1"] = hover;
        res["SystemAccentColorLight2"] = Blend(accent, white, 0.25);
        res["SystemAccentColorLight3"] = Blend(accent, white, 0.40);
        res["SystemAccentColorDark1"] = pressed;
        res["SystemAccentColorDark2"] = Blend(accent, black, 0.28);
        res["SystemAccentColorDark3"] = Blend(accent, black, 0.42);
    }

    private static Color ReadSystemAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int raw)
            {
                var v = unchecked((uint)raw);
                if ((v >> 24) != 0)
                    return Color.FromArgb(255, (byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));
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
                return "HarmonyOS Sans SC, Microsoft YaHei UI, Segoe UI";
            }
            case "JingNan":
            case "BoBoHei":
            {
                var file = Path.Combine(baseDir, "Assets", "Fonts", "JingNanBoBoHei-Bold.ttf");
                if (File.Exists(file))
                    return "ms-appx:///Assets/Fonts/JingNanBoBoHei-Bold.ttf#荆南波波黑";
                return "荆南波波黑, Microsoft YaHei UI, Segoe UI";
            }
            default:
                return "Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI, Microsoft YaHei";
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

    /// <summary>
    /// 按字体版本号增量应用字体：未更换自定义字体时 O(1) 跳过整棵视觉树遍历，彻底消除主导航页签切换卡顿。
    /// </summary>
    public static void ApplyFontToSubtree(DependencyObject? root, bool force = false)
    {
        if (root == null) return;
        var isDefaultSystem = string.IsNullOrWhiteSpace(CoreSvc.Settings.FontId)
            || string.Equals(CoreSvc.Settings.FontId.Trim(), "System", StringComparison.OrdinalIgnoreCase);
        var box = StampedFontVersions.GetOrCreateValue(root);
        if (!force && box.Value == _fontVersion)
            return;
        if (!force && box.Value == 0 && isDefaultSystem)
        {
            // 初次加载且使用默认系统字体：XAML 样式已原生绑定系统字体，无需遍历 2000+ 节点
            box.Value = _fontVersion;
            return;
        }
        box.Value = _fontVersion;

        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is Microsoft.UI.Xaml.Controls.FontIcon)
                continue;

            if (node is Microsoft.UI.Xaml.Controls.TextBlock tb)
            {
                if (!IsProtectedFont(tb.FontFamily))
                    tb.FontFamily = CurrentFontFamily;
            }
            else if (node is Microsoft.UI.Xaml.Controls.Control ctrl)
            {
                if (!IsProtectedFont(ctrl.FontFamily))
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

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromArgb(255, Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }
}
