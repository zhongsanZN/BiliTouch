using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vortice.DXGI;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 1:1 完整复刻原版 WPF SettingsPage + SettingsTabs.xaml（通用 / 播放 / 数据管理 / 关于 四段页签，零删减）：
/// - HSV 二维调色盘（WinUiColorPaletteControl）+ 三段主题色 + 装扮预览卡 + 4 种 DWM 材质 + 亚克力透明度
/// - 软件缩放 + 卡片列数 + 视频详情布局（并排 / 网页）+ 竖屏优化 + 默认最大化 + 平板模式 + 系统托盘 + 屏蔽内容管理
/// - DXGI 显卡枚举（界面/解码）+ 实验性画质增强 + 缓冲策略 + CDN 线路选择/测速 + 弹幕完整过滤与 5 档速度 + SponsorBlock 多选
/// - 账户管理 + 缓存位置打开/更改/恢复默认 + 封面/短视频缓存实时占用与清理 + 双栏关于页与完整免责声明
/// </summary>
public sealed partial class SettingsPage : Page
{
    private async void OnShortcutsClick(object sender, RoutedEventArgs e) =>
        await WinUiDialogService.ShowAsync(PlayerShortcutDialog.Create(), XamlRoot);

    private const long BiliTouchAuthorMid = 349921038; // 中三
    private const long UpstreamAuthorMid = 697238372;  // ABing

    private readonly List<(string Id, CheckBox Box)> _sponsorCheckBoxes = new();
    private readonly List<CoreUpdateInfo> _rollbackReleases = new();
    private readonly List<MigrationBackupInfo> _backupSnapshots = new();
    private bool _rollbackListLoaded;
    private bool _rollbackBusy;
    private bool _loading = true;
    private bool _syncingTabs;
    private int _activeTab;
    private WinUiHorizontalSwipe? _swipe;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;

    public SettingsPage()
    {
        InitializeComponent();
        SyncPins();
        if (!OperatingSystem.IsWindows())
            RollbackArea.Visibility = AutoUpdateRow.Visibility = Visibility.Collapsed;
        _syncingTabs = true;
        TabGeneral.IsChecked = true;
        _syncingTabs = false;

        LoadSkinPreviews();
        PopulateGpuAdapters();
        PopulateCdnOptions();
        BuildSponsorCategoryCheckBoxes();
        BuildAccentSwatches();

        ColorPalette.ColorChanged += OnPaletteColorChanged;
        ColorPalette.ColorCommitted += OnPaletteColorCommitted;

        Loaded += (_, _) =>
        {
            WinUiThemeManager.ThemeChanged -= OnExternalThemeOrSkinChanged;
            WinUiThemeManager.SkinChanged -= OnExternalThemeOrSkinChanged;
            CoreFilterService.Instance.Changed -= RefreshFilterRulesUi;
            CoreSvc.Session.AccountChanged -= OnAccountChanged;
            WinUiThemeManager.ThemeChanged += OnExternalThemeOrSkinChanged;
            WinUiThemeManager.SkinChanged += OnExternalThemeOrSkinChanged;
            CoreFilterService.Instance.Changed += RefreshFilterRulesUi;
            CoreSvc.Session.AccountChanged += OnAccountChanged;

            if (_swipe == null)
            {
                _swipe = WinUiHorizontalSwipe.Install(
                    PanesHost,
                    new UIElement[] { PaneGeneral, PanePlayback, PaneData, PaneAbout },
                    () => _activeTab,
                    SelectTab,
                    TabBarHost,
                    OnSwipeProgress);
            }

            LoadSettingsIntoUi();
            SelectTab(_activeTab);
            _ = RefreshAccountAndCacheStatsAsync();
        };

        Unloaded += (_, _) =>
        {
            WinUiThemeManager.ThemeChanged -= OnExternalThemeOrSkinChanged;
            WinUiThemeManager.SkinChanged -= OnExternalThemeOrSkinChanged;
            CoreFilterService.Instance.Changed -= RefreshFilterRulesUi;
            CoreSvc.Session.AccountChanged -= OnAccountChanged;
        };
    }

    private bool _suppressExternalThemeReload;

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => _ = RefreshAccountAndCacheStatsAsync());
    }

    private void OnExternalThemeOrSkinChanged()
    {
        if (!_loading && !_suppressExternalThemeReload) LoadSettingsIntoUi();
    }

    private void LoadSkinPreviews()
    {
        SkinPreviewStarParty.Source = WinUiThemeManager.GetSkinImage("head_bg", WinUiThemeManager.SkinStarParty)
            ?? WinUiThemeManager.GetSkinImage("head_myself_bg", WinUiThemeManager.SkinStarParty);
        SkinPreviewPhantom.Source = WinUiThemeManager.GetSkinImage("head_myself_bg", WinUiThemeManager.SkinPhantomBlade)
            ?? WinUiThemeManager.GetSkinImage("duelist", WinUiThemeManager.SkinPhantomBlade);
        SkinPreviewHsr.Source = WinUiThemeManager.GetSkinImage("head_myself_bg", WinUiThemeManager.SkinHonkaiStarRail)
            ?? WinUiThemeManager.GetSkinImage("head_bg", WinUiThemeManager.SkinHonkaiStarRail);
    }

    private void PopulateGpuAdapters()
    {
        var list = new List<(string Id, string Label)> { ("auto", "自动选择（推荐）") };
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var desc = adapter.Description1;
                    if ((desc.Flags & AdapterFlags.Software) != 0) continue;
                    var id = $"{desc.VendorId:X4}:{desc.DeviceId:X4}";
                    var vramGb = desc.DedicatedVideoMemory / (1024.0 * 1024.0 * 1024.0);
                    var label = vramGb >= 0.5 ? $"{desc.Description} ({vramGb:F1} GB)" : desc.Description;
                    if (!list.Any(x => x.Id == id))
                        list.Add((id, label));
                }
            }
        }
        catch { }

        UiAdapterBox.Items.Clear();
        DecoderAdapterBox.Items.Clear();
        foreach (var (id, label) in list)
        {
            UiAdapterBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
            DecoderAdapterBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        }
    }

    private void PopulateCdnOptions()
    {
        CdnManualBox.Items.Clear();
        foreach (var opt in CdnOption.All)
            CdnManualBox.Items.Add(new ComboBoxItem { Content = $"{opt.Name} ({opt.Host})", Tag = opt.Id });
    }

    private void BuildSponsorCategoryCheckBoxes()
    {
        _sponsorCheckBoxes.Clear();
        SponsorCheckRow1.Children.Clear();
        SponsorCheckRow2.Children.Clear();

        for (var i = 0; i < SponsorCategories.All.Length; i++)
        {
            var (id, label) = SponsorCategories.All[i];
            var cb = new CheckBox { Content = label, Tag = id, MinWidth = 0 };
            cb.Click += OnSponsorBlockChanged;
            _sponsorCheckBoxes.Add((id, cb));
            (i < 3 ? SponsorCheckRow1 : SponsorCheckRow2).Children.Add(cb);
        }
    }

    private void BuildAccentSwatches()
    {
        AccentSwatchesPanel.Children.Clear();
        var currentHex = CoreSvc.Settings.AccentColor?.Trim() ?? "";
        var isSystem = WinUiThemeManager.IsAccentSystem;

        foreach (var (name, hex) in WinUiThemeManager.AccentSwatches)
        {
            WinUiThemeManager.TryParseHex(hex, out var col);
            var h = hex;
            var selected = !isSystem && (string.Equals(currentHex, hex, StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(currentHex) && string.Equals(hex, "#FB7299", StringComparison.OrdinalIgnoreCase)));

            var btn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(col),
                BorderThickness = new Thickness(selected ? 2.5 : 1),
                BorderBrush = selected
                    ? Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
                    : Application.Current.Resources["BiliCardBorderBrush"] as Brush
            };
            if (selected)
            {
                btn.Content = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
                };
            }
            ToolTipService.SetToolTip(btn, $"{name} ({hex})");
            btn.Click += (_, _) =>
            {
                WinUiThemeManager.SetAccentHex(h);
                LoadAccentControls();
            };
            AccentSwatchesPanel.Children.Add(btn);
        }
    }

    private void LoadSettingsIntoUi()
    {
        _loading = true;
        var s = CoreSvc.Settings;

        // ---- 通用：外观 ----
        SkinAccentToggle.IsOn = s.SkinUseAccent;
        SkinEffectsToggle.IsOn = s.SkinEffects;
        BrandModeBox.SelectedIndex = (int)s.BrandMotionMode;
        UpdateBrandHint();
        UpdateSkinCardBorders();

        ThemeSystemBtn.IsChecked = s.ThemeMode == AppTheme.System;
        ThemeLightBtn.IsChecked = s.ThemeMode == AppTheme.Light;
        ThemeDarkBtn.IsChecked = s.ThemeMode == AppTheme.Dark;

        LoadAccentControls();

        MatNoneBtn.IsChecked = s.AcrylicMaterial == BackdropMaterial.None;
        MatAcrylicBtn.IsChecked = s.AcrylicMaterial == BackdropMaterial.Acrylic;
        MatMicaBtn.IsChecked = s.AcrylicMaterial == BackdropMaterial.Mica;
        MatMicaAltBtn.IsChecked = s.AcrylicMaterial == BackdropMaterial.MicaAlt;
        AcrylicOpacityPanel.Visibility = s.AcrylicMaterial == BackdropMaterial.Acrylic ? Visibility.Visible : Visibility.Collapsed;
        AcrylicLightSlider.Value = Math.Clamp(s.AcrylicOpacityLight, SettingsStore.AcrylicOpacityLightMin, SettingsStore.AcrylicOpacityLightMax);
        AcrylicLightSlider.Header = $"浅色亚克力不透明度 ({(int)AcrylicLightSlider.Value}%)";
        AcrylicDarkSlider.Value = Math.Clamp(s.AcrylicOpacityDark, SettingsStore.AcrylicOpacityDarkMin, SettingsStore.AcrylicOpacityDarkMax);
        AcrylicDarkSlider.Header = $"深色亚克力不透明度 ({(int)AcrylicDarkSlider.Value}%)";

        UiScaleSlider.Value = Math.Clamp(s.UiScalePercent, 80, 150);
        UiScaleSlider.Header = $"软件缩放 ({(int)UiScaleSlider.Value}%)";

        HoverPreviewCheck.IsChecked = s.HoverPreview;
        CardColumnsSlider.Value = Math.Clamp(s.CardColumns, 0, 8);
        CardColumnsSlider.Header = s.CardColumns <= 0 ? "卡片列数（自动）" : $"卡片列数（固定 {s.CardColumns} 列）";

        // ---- 通用：视频详情 / 平板 / 托盘 / 字体 / 触控板 / 显卡 / 屏蔽 ----
        LayoutSplitBtn.IsChecked = !s.UseWebPlayerLayout;
        LayoutWebBtn.IsChecked = s.UseWebPlayerLayout;
        PortraitOptToggle.IsOn = s.PortraitVideoOptimization;
        PlayerMaxToggle.IsOn = s.PlayerDefaultMaximized;

        TabletOffBtn.IsChecked = s.TabletMode == TabletMode.Off;
        TabletAutoBtn.IsChecked = s.TabletMode == TabletMode.Auto;
        TabletAlwaysBtn.IsChecked = s.TabletMode == TabletMode.Always;

        CloseToTrayToggle.IsOn = s.CloseToTray;

        SelectByTag(FontBox, s.FontId == "BoBoHei" ? "JingNan" : s.FontId);
        TouchpadSensSlider.Value = Math.Clamp(s.TouchpadFeedSensitivity, SettingsStore.TouchpadSensitivityMin, SettingsStore.TouchpadSensitivityMax);
        TouchpadSensSlider.Header = $"触控板 / 滚轮滚动灵敏度 ({(int)TouchpadSensSlider.Value}%)";
        TouchpadEnhancedBtn.IsChecked = !s.PlayerTouchpadWebStyle;
        TouchpadWebBtn.IsChecked = s.PlayerTouchpadWebStyle;
        HoldSpeedCheck.IsChecked = s.HoldToSpeed ?? !s.PlayerTouchpadWebStyle;
        ReverseWheelCheck.IsChecked = s.ReverseVolumeWheel;
        VolumeStepBox.SelectedIndex = s.VolumeWheelStep switch { 1=>0, 2=>1, _=>2 };
        ResumeBox.SelectedIndex = s.ResumeMode;
        MouseClickPauseBtn.IsChecked = !s.PlayerMouseClickTogglesControls;
        MouseClickControlsBtn.IsChecked = s.PlayerMouseClickTogglesControls;
        SelectByTag(UiAdapterBox, s.UiAdapterId);

        FilterTitleBox.Text = CoreFilterService.Instance.TitleKeyword;
        FilterUpBox.Text = CoreFilterService.Instance.UpKeyword;
        RefreshFilterRulesUi();

        // ---- 播放：解码 / 增强 / HDR与色彩 / 画质 / 全景声 / 缓冲 / CDN / 弹幕 / SponsorBlock ----
        SelectByTag(DecoderAdapterBox, s.DecoderAdapterId);
        VideoEnhExpToggle.IsOn = s.ExperimentalVideoEnhancement;
        VideoEnhSubPanel.Visibility = s.ExperimentalVideoEnhancement ? Visibility.Visible : Visibility.Collapsed;
        VideoEnhActiveToggle.IsOn = s.VideoEnhancementActive;
        var normEnhMode = SettingsStore.NormalizeVideoEnhancementMode(s.VideoEnhancementMode);
        EnhHwAutoBtn.IsChecked = normEnhMode == "显卡硬件VSR";
        EnhNvidiaVsrBtn.IsChecked = normEnhMode == "NVIDIA_VSR";
        EnhIntelVsrBtn.IsChecked = normEnhMode == "INTEL_VSR";
        EnhAutoVendorBtn.IsChecked = normEnhMode == "自动厂商增强";
        EnhScalerBtn.IsChecked = normEnhMode == "视频处理器缩放";
        EnhEwaOnlyBtn.IsChecked = normEnhMode == "仅EWA超分";
        EnhSplineOnlyBtn.IsChecked = normEnhMode == "仅Spline36超分";
        EnhCustomBtn.IsChecked = normEnhMode == "自定义超分";
        VideoEnhHwVsrPanel.Visibility = normEnhMode is "显卡硬件VSR" or "NVIDIA_VSR" or "INTEL_VSR" ? Visibility.Visible : Visibility.Collapsed;
        var normVsrScale = SettingsStore.NormalizeHardwareVsrScale(s.HardwareVsrScale);
        HwVsrScale15Btn.IsChecked = normVsrScale < 1.75;
        HwVsrScale20Btn.IsChecked = normVsrScale >= 1.75;
        VideoEnhCustomPanel.Visibility = normEnhMode == "自定义超分" ? Visibility.Visible : Visibility.Collapsed;
        SelectByTag(CustomScalerBox, SettingsStore.NormalizeScalerAlgorithm(s.VideoScalerAlgorithm));
        CustomCasToggle.IsOn = s.VideoCasSharpen;
        CustomDebandToggle.IsOn = s.VideoDeband;

        SelectByTag(HdrOutputModeBox, SettingsStore.NormalizeHdrOutputMode(s.HdrOutputMode));
        SelectByTag(ToneMapAlgoBox, SettingsStore.NormalizeToneMappingAlgorithm(s.HdrToneMappingAlgorithm));
        HdrComputePeakToggle.IsOn = s.HdrComputePeak;
        NvidiaTrueHdrToggle.IsOn = s.NvidiaTrueHdrEnabled;
        HdrPeakNitsSlider.Value = s.HdrTargetPeakNits <= 0 ? 0 : Math.Clamp(s.HdrTargetPeakNits, 100, 1500);
        UpdateHdrPeakSliderHeader();
        var iccMode = SettingsStore.NormalizeIccProfileMode(s.IccProfileMode);
        IccOffBtn.IsChecked = iccMode == "Off";
        IccAutoBtn.IsChecked = iccMode == "Auto";
        IccCustomBtn.IsChecked = iccMode == "Custom";
        IccCustomRow.Visibility = iccMode == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        PopulateSystemIccProfiles(s.IccProfilePath);
        RefreshDisplayColorStatus();

        SelectByTag(QualityBox, s.PreferredQualityQn.ToString());
        SelectByTag(CodecBox, s.PreferredVideoCodec.ToString());
        SelectByTag(AudioBox, s.PreferredAudioQuality.ToString());
        SelectByTag(AudioOutputModeBox, SettingsStore.NormalizeAudioOutputMode(s.AudioOutputMode));
        RefreshAudioDiagnosticsUi();
        BufAutoBtn.IsChecked = s.AutoBufferPolicy;
        BufManualBtn.IsChecked = !s.AutoBufferPolicy;
        NetworkCachingSlider.Value = Math.Clamp(s.NetworkCachingMs, SettingsStore.NetworkCachingMinMs, SettingsStore.NetworkCachingMaxMs);
        NetworkCachingSlider.Header = s.AutoBufferPolicy
            ? $"网络缓冲（自动策略接管，手动兜底 {(int)NetworkCachingSlider.Value} ms）"
            : $"网络缓冲 ({(int)NetworkCachingSlider.Value} ms)";
        NetworkCachingSlider.IsEnabled = !s.AutoBufferPolicy;

        NoLogin1080Toggle.IsOn = s.NoLogin1080P;
        HwAccelToggle.IsOn = s.HardwareAccelerationEnabled;

        CdnAutoBtn.IsChecked = s.CdnMode == CdnSelectMode.Auto;
        CdnManualBtn.IsChecked = s.CdnMode == CdnSelectMode.Manual;
        CdnServerBtn.IsChecked = s.CdnMode == CdnSelectMode.ServerDefault;
        CdnManualRow.Visibility = s.CdnMode == CdnSelectMode.Manual ? Visibility.Visible : Visibility.Collapsed;
        SelectByTag(CdnManualBox, string.IsNullOrEmpty(s.CdnManualId) ? CdnOption.Fallback.Id : s.CdnManualId);
        BlockPcdnToggle.IsOn = s.BlockPcdn;
        PreferIpv4Toggle.IsOn = s.PreferIpv4;

        DmEnabledToggle.IsOn = s.DanmakuEnabled;
        DmColorfulToggle.IsOn = s.DanmakuColorful;
        DmOutlineToggle.IsOn = s.DanmakuOutline;
        DmSmartFilterToggle.IsOn = s.DanmakuSmartFilter;
        DmScrollToggle.IsChecked = s.DanmakuFilterScroll;
        DmFixedToggle.IsChecked = s.DanmakuFilterFixed;
        DmColorFilterToggle.IsChecked = s.DanmakuFilterColorful;
        DmAdvancedToggle.IsChecked = s.DanmakuFilterAdvanced;

        DmAreaSlider.Value = Math.Clamp(s.DanmakuAreaPercent, 25, 100);
        DmOpacitySlider.Value = Math.Clamp(s.DanmakuOpacityPercent, 20, 100);
        DmFontScaleSlider.Value = Math.Clamp(s.DanmakuFontScalePercent, 50, 300);
        UpdateDanmakuSliderHeaders();

        RadioButton[] spdBtns = [DmSpd0, DmSpd1, DmSpd2, DmSpd3, DmSpd4];
        var spdIdx = Math.Clamp(s.DanmakuSpeedLevel, 0, 4);
        for (var i = 0; i < spdBtns.Length; i++) spdBtns[i].IsChecked = i == spdIdx;

        DmKeywordsBox.Text = s.DanmakuBlockKeywords;
        UpdateDanmakuRuleCount();

        SponsorBlockToggle.IsOn = s.SponsorBlockEnabled;
        SponsorCategoriesPanel.Opacity = s.SponsorBlockEnabled ? 1.0 : 0.45;
        SponsorCategoriesPanel.IsHitTestVisible = s.SponsorBlockEnabled;
        var sbSet = SponsorBlockService.SplitCsv(s.SponsorBlockCategories);
        foreach (var (id, cb) in _sponsorCheckBoxes) cb.IsChecked = sbSet.Contains(id);
        UpdateSponsorSummary(sbSet);

        SubtitleEnabledToggle.IsOn = s.SubtitleEnabled;
        SelectByTag(SubtitleLangBox, s.PreferredSubtitleLang ?? "");
        SubtitleFontScaleSlider.Value = Math.Clamp(s.SubtitleFontScalePercent, 75, 200);
        SubtitleFontScaleSlider.Header = $"字幕字号缩放 ({(int)SubtitleFontScaleSlider.Value}%)";

        // ---- 数据管理 & 关于 ----
        CacheLocationText.Text = AppPaths.DownloadDir;
        DataDirText.Text = AppPaths.DataDir;
        AutoUpdateToggle.IsOn = s.AutoCheckUpdate;
        PreferUpdateMirrorToggle.IsOn = s.PreferUpdateMirror;
        ToolTipService.SetToolTip(AppVersionSubtitleText, $"{App.BuildIdentity}\n{AppContext.BaseDirectory}");
        AppVersionSubtitleText.Text = OperatingSystem.IsWindows() ? $"{App.VersionText} · WinUI 3 原生版" : $"{App.VersionText} · Linux 实验版";
        RuntimeInfoText.Text = $"{RuntimeInformation.FrameworkDescription} · {RuntimeInformation.ProcessArchitecture} · Windows App SDK 自包含 · libmpv D3D11 + Win2D";

        _loading = false;
    }

    private void LoadAccentControls()
    {
        var prev = _loading;
        _loading = true;
        var s = CoreSvc.Settings;
        var isSystem = WinUiThemeManager.IsAccentSystem;
        var isDefaultBili = !isSystem && (string.IsNullOrWhiteSpace(s.AccentColor)
            || string.Equals(s.AccentColor.Trim(), "#FB7299", StringComparison.OrdinalIgnoreCase));

        AccentBiliBtn.IsChecked = isDefaultBili;
        AccentSystemBtn.IsChecked = isSystem;
        AccentCustomBtn.IsChecked = !isDefaultBili && !isSystem;

        var activeColor = WinUiThemeManager.CurrentAccent;
        ColorPalette.SetColor(activeColor);
        ColorPalette.IsEnabled = !isSystem;
        CustomHexBox.IsEnabled = !isSystem;
        CustomHexBox.Text = $"#{activeColor.R:X2}{activeColor.G:X2}{activeColor.B:X2}";
        AccentPreviewBox.Background = new SolidColorBrush(activeColor);
        BuildAccentSwatches();
        _loading = prev;
    }

    private void UpdateSkinCardBorders()
    {
        var id = CoreSvc.Settings.SkinId;
        var accent = Application.Current.Resources["BiliAccentBrush"] as Brush;
        var normal = Application.Current.Resources["BiliCardBorderBrush"] as Brush;
        SkinCardDefault.BorderBrush = string.IsNullOrEmpty(id) ? accent : normal;
        SkinCardStarParty.BorderBrush = id == WinUiThemeManager.SkinStarParty ? accent : normal;
        SkinCardPhantom.BorderBrush = id == WinUiThemeManager.SkinPhantomBlade ? accent : normal;
        SkinCardHsr.BorderBrush = id == WinUiThemeManager.SkinHonkaiStarRail ? accent : normal;
    }

    private void UpdateDanmakuSliderHeaders()
    {
        DmAreaSlider.Header = $"显示区域 ({(int)DmAreaSlider.Value}%)";
        DmOpacitySlider.Header = $"不透明度 ({(int)DmOpacitySlider.Value}%)";
        DmFontScaleSlider.Header = $"字号缩放 ({(int)DmFontScaleSlider.Value}%)";
    }

    private void UpdateDanmakuRuleCount()
    {
        var raw = DmKeywordsBox.Text ?? "";
        var count = raw.Split(['\r', '\n', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        DmRuleCountText.Text = count > 0 ? $"已生效 {count} 条关键词/正则屏蔽规则" : "当前无屏蔽关键词";
    }

    private void UpdateSponsorSummary(HashSet<string> enabled)
    {
        if (enabled.Count == 0)
        {
            SponsorSummaryText.Text = "未勾选任何类别（不会触发自动跳过）";
            return;
        }
        var labels = SponsorCategories.All.Where(x => enabled.Contains(x.Id)).Select(x => x.Label);
        SponsorSummaryText.Text = "将自动跳过：" + string.Join("、", labels);
    }

    private void RefreshFilterRulesUi()
    {
        FilterRulesWrap.Children.Clear();
        var rules = CoreFilterService.Instance.Rules;
        FilterEmptyText.Visibility = rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterRulesLabel.Text = rules.Count > 0 ? $"已屏蔽条目 ({rules.Count})" : "已屏蔽条目";

        foreach (var r in rules.Take(20))
        {
            var rule = r;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new TextBlock { Text = rule.Display, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var x = new TextBlock { Text = "×", FontSize = 13, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(x);

            var chip = new Button
            {
                Content = row,
                Style = Application.Current.Resources["BiliTagChipStyle"] as Style,
                Padding = new Thickness(10, 4, 10, 4)
            };
            ToolTipService.SetToolTip(chip, "点击撤销该屏蔽规则");
            chip.Click += (_, _) => CoreFilterService.Instance.RemoveRule(rule);
            FilterRulesWrap.Children.Add(chip);
        }
    }

    private async Task RefreshAccountAndCacheStatsAsync()
    {
        if (CoreSvc.Session.HasLogin)
        {
            AccountLoggedInRow.Visibility = Visibility.Visible;
            AccountLoggedOutRow.Visibility = Visibility.Collapsed;
            var cur = CoreSvc.Session.Current;
            AccountNameText.Text = $"UID {cur.DedeUserID}";
            AccountMetaText.Text = "正在读取账号资料…";
            WinUiImageCache.SetDecodeWidth(AccountAvatar, 128);

            var (ok, _, info) = await CoreSvc.Api.GetUserStateAsync();
            if (ok && info != null)
            {
                AccountNameText.Text = info.Name;
                AccountMetaText.Text = $"Lv.{info.Level} · {info.Coins:0.#} 硬币";
                WinUiImageCache.SetUrl(AccountAvatar, info.Face);
            }
        }
        else
        {
            AccountLoggedInRow.Visibility = Visibility.Collapsed;
            AccountLoggedOutRow.Visibility = Visibility.Visible;
        }

        var (imgCount, imgBytes) = await Task.Run(WinUiImageCache.GetStats);
        ImgCacheSizeText.Text = imgCount > 0 ? $"{FormatBytes(imgBytes)}（共 {imgCount} 张缓存封面）" : "0 MB（暂无缓存）";

        var (vidCount, vidBytes) = await Task.Run(() =>
        {
            var (sc, sb) = ShortVideoCache.GetStats();
            var (rc, rb) = GetExternalRemuxCacheStats();
            return (sc + rc, sb + rb);
        });
        VideoCacheSizeText.Text = vidCount > 0 ? $"{FormatBytes(vidBytes)}（共 {vidCount} 条合流缓存）" : "0 MB（暂无缓存）";
    }

    private static (int count, long bytes) GetExternalRemuxCacheStats()
    {
        try
        {
            var dir = Path.Combine(AppPaths.CacheDir, "external-remux");
            if (!Directory.Exists(dir)) return (0, 0);
            var files = Directory.GetFiles(dir, "*.mp4");
            long total = 0;
            foreach (var f in files)
                try { total += new FileInfo(f).Length; } catch { }
            return (files.Length, total);
        }
        catch { return (0, 0); }
    }

    private static long ClearExternalRemuxCache()
    {
        long freed = 0;
        try
        {
            var dir = Path.Combine(AppPaths.CacheDir, "external-remux");
            if (!Directory.Exists(dir)) return 0;
            foreach (var f in Directory.GetFiles(dir))
            {
                try
                {
                    var len = new FileInfo(f).Length;
                    File.Delete(f);
                    freed += len;
                }
                catch { }
            }
        }
        catch { }
        return freed;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private static void SelectByTag(ComboBox box, string? tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0 && box.SelectedIndex < 0) box.SelectedIndex = 0;
    }

    // ---- 页签切换与滑动 ----

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SelectTab(idx);
    }

    public void ScrollGeneralForAudit(double offsetY)
    {
        PaneGeneral.UpdateLayout();
        PaneGeneral.ChangeView(null, offsetY, null, disableAnimation: true);
    }

    internal FrameworkElement GuideViewport => PanesHost;
    internal bool GuidePaging => _swipe?.IsPaging == true;
    internal (int Tab, double General, double Playback) GuidePosition =>
        (_activeTab, PaneGeneral.VerticalOffset, PanePlayback.VerticalOffset);

    internal void RestoreGuidePosition((int Tab, double General, double Playback) saved)
    {
        PaneGeneral.ChangeView(null, saved.General, null, true);
        PanePlayback.ChangeView(null, saved.Playback, null, true);
        SelectTab(saved.Tab);
    }

    internal (FrameworkElement Target, ScrollViewer Pane) GuideTarget(int step)
    {
        var tab = step < 3 ? 0 : 1;
        if (_activeTab != tab) SelectTab(tab);
        FrameworkElement target = step switch
        {
            0 => GuideTheme, 1 => GuidePins, 2 => GuideLayout, 3 => GuideGesture, _ => GuideResume
        };
        return (target, tab == 0 ? PaneGeneral : PanePlayback);
    }

    internal void SyncPins()
    {
        FavoritePin.IsChecked = (CoreSvc.Settings.LibraryPins & 1) != 0;
        LaterPin.IsChecked = (CoreSvc.Settings.LibraryPins & 2) != 0;
    }

    private void OnPinClick(object sender, RoutedEventArgs args) =>
        App.MainWindow?.SetLibraryPin(ReferenceEquals(sender, FavoritePin) ? 1 : 2, ((CheckBox)sender).IsChecked == true);

    public void SelectTab(int idx)
    {
        _activeTab = Math.Clamp(idx, 0, 3);
        if (_activeTab != 0) StopBrandPreview();
        else UpdateBrandHint();
        if (_activeTab == 1) SelectByTag(CodecBox, CoreSvc.Settings.PreferredVideoCodec.ToString());
        _syncingTabs = true;
        RadioButton[] tabs = [TabGeneral, TabPlayback, TabData, TabAbout];
        ScrollViewer[] panes = [PaneGeneral, PanePlayback, PaneData, PaneAbout];
        for (var i = 0; i < tabs.Length; i++)
            tabs[i].IsChecked = i == _activeTab;
        _syncingTabs = false;
        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_activeTab);
        }
        else
        {
            for (var i = 0; i < panes.Length; i++)
            {
                panes[i].Visibility = i == _activeTab ? Visibility.Visible : Visibility.Collapsed;
                panes[i].Translation = Vector3.Zero;
            }
        }
        UpdateTabIndicator(animate: true);
        if (_activeTab == 2) _ = RefreshAccountAndCacheStatsAsync();
        else if (_activeTab == 3)
        {
            RefreshBackupSnapshotsUi();
            if (!_rollbackListLoaded) _ = LoadRollbackReleasesAsync(forceRefresh: false);
        }
    }

    public void ScrollAboutForAudit(double offsetY)
    {
        PaneAbout.UpdateLayout();
        PaneAbout.ChangeView(null, offsetY, null, disableAnimation: true);
    }

    public async Task EnsureAboutRollbackReadyForAuditAsync()
    {
        // 在隔离审计目录中也生成一份真实配置快照，完整呈现备份列表与真实 GitHub 历史版本列表
        if (MigrationBackupService.ListBackups().Count == 0)
            MigrationBackupService.CreateBackup("升级至 v0.4.0 前自动备份", "0.3.16", App.VersionText, isPreMigration: true, customPrefix: "pre-0.4.0");
        RefreshBackupSnapshotsUi();
        await LoadRollbackReleasesAsync(forceRefresh: false);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabIndicator(animate: false);

    private void OnSwipeProgress(int fromIdx, int toIdx, double progress)
    {
        RadioButton[] tabs = [TabGeneral, TabPlayback, TabData, TabAbout];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabBarHost, progress);
    }

    private void UpdateTabIndicator(bool animate)
    {
        RadioButton[] tabs = [TabGeneral, TabPlayback, TabData, TabAbout];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    // ---- 通用事件处理器 ----

    private void OnSkinCardDefaultTapped(object sender, TappedRoutedEventArgs e) => ApplySkinCard("");
    private void OnSkinCardStarPartyTapped(object sender, TappedRoutedEventArgs e) => ApplySkinCard(WinUiThemeManager.SkinStarParty);
    private void OnSkinCardPhantomTapped(object sender, TappedRoutedEventArgs e) => ApplySkinCard(WinUiThemeManager.SkinPhantomBlade);
    private void OnSkinCardHsrTapped(object sender, TappedRoutedEventArgs e) => ApplySkinCard(WinUiThemeManager.SkinHonkaiStarRail);

    private void ApplySkinCard(string skinId)
    {
        _suppressExternalThemeReload = true;
        try
        {
            WinUiThemeManager.SetSkin(skinId, SkinEffectsToggle.IsOn, SkinAccentToggle.IsOn);
            UpdateSkinCardBorders();
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    internal void SyncBrandSample()
    {
        if (_activeTab == 0 && IsLoaded && Visibility == Visibility.Visible)
            BrandSample.SetMode(CoreSvc.Settings.BrandMotionMode, true);
    }

    private int _previewIndex;

    private void UpdateBrandHint()
    {
        var mode = CoreSvc.Settings.BrandMotionMode;
        BrandSample.SetMode(mode, IsLoaded && Visibility == Visibility.Visible && _activeTab == 0);
        PreviewBrandButton.Visibility = mode == BrandMode.Lively && Controls.BrandMark.CanAnimate
            ? Visibility.Visible : Visibility.Collapsed;
        BrandModeHint.Text = mode switch
        {
            BrandMode.Static => "固定显示原版 BiliTouch 图标，关闭角色动画。",
            _ when !Controls.BrandMark.CanAnimate => "系统动画已关闭，暂时显示当前时段的静止画面。",
            BrandMode.Period => "按时段循环播放动图，不插入入场或互动动画。",
            _ => "启动时探头一次，平时按时段循环，操作时播放对应表情。"
        };
    }

    private void OnBrandModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || BrandModeBox.SelectedIndex < 0) return;
        CoreSvc.Settings.BrandMotionMode = (BrandMode)BrandModeBox.SelectedIndex;
        App.MainWindow?.SyncBrandMotion();
        CoreSvc.Settings.Save();
        StopBrandPreview();
        UpdateBrandHint();
    }

    internal void StopBrandPreview()
    {
        BrandSample.Reset();
        BrandSample.SetResting(false);
        PreviewBrandButton.Content = "预览表情";
    }

    private void OnPreviewBrand(object sender, RoutedEventArgs e)
    {
        var clips = Enum.GetValues<BrandClip>();
        var clip = clips[_previewIndex];
        _previewIndex = (_previewIndex + 1) % clips.Length;
        BrandSample.Play(clip);
        PreviewBrandButton.Content = $"{Controls.BrandMark.Describe(clip).Name} · 换一个";
    }

    private void OnSkinOptionToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _suppressExternalThemeReload = true;
        try
        {
            WinUiThemeManager.SetSkin(CoreSvc.Settings.SkinId, SkinEffectsToggle.IsOn, SkinAccentToggle.IsOn);
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnThemeSegChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (Enum.TryParse<AppTheme>(tag, out var mode))
        {
            _suppressExternalThemeReload = true;
            try { WinUiThemeManager.SetThemeMode(mode); }
            finally { _suppressExternalThemeReload = false; }
        }
    }

    private void OnAccentModeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        _suppressExternalThemeReload = true;
        try
        {
            if (tag == "bili") WinUiThemeManager.SetAccentHex("");
            else if (tag == "system") WinUiThemeManager.SetAccentHex(WinUiThemeManager.AccentSystemSentinel);
            else
            {
                var c = ColorPalette.SelectedColor;
                WinUiThemeManager.SetAccentHex($"#{c.R:X2}{c.G:X2}{c.B:X2}");
            }
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnPaletteColorChanged(Color color)
    {
        if (_loading) return;
        var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        AccentPreviewBox.Background = new SolidColorBrush(color);
        CustomHexBox.Text = hex;
        // 拖动期间禁止重入 LoadSettingsIntoUi（避免 120Hz 重建色块并抹掉 HSV 色相），且仅内存预览、松手再落盘
        _suppressExternalThemeReload = true;
        try { WinUiThemeManager.SetAccentHex(hex, persist: false); }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnPaletteColorCommitted(Color color)
    {
        if (_loading) return;
        var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        _suppressExternalThemeReload = true;
        try
        {
            WinUiThemeManager.SetAccentHex(hex, persist: true);
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnApplyCustomHexClick(object sender, RoutedEventArgs e)
    {
        var raw = CustomHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (!WinUiThemeManager.TryParseHex(raw, out _))
        {
            AppShell.ShowToast("请输入有效的 6 位十六进制颜色，如 #FB7299");
            return;
        }
        _suppressExternalThemeReload = true;
        try
        {
            WinUiThemeManager.SetAccentHex(raw.ToUpperInvariant());
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnResetAccentClick(object sender, RoutedEventArgs e)
    {
        _suppressExternalThemeReload = true;
        try
        {
            WinUiThemeManager.SetAccentHex("");
            LoadAccentControls();
        }
        finally { _suppressExternalThemeReload = false; }
        AppShell.ShowToast("已恢复默认 B 站粉主题色");
    }

    private void OnBackdropSegChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (Enum.TryParse<BackdropMaterial>(tag, out var mat))
        {
            _suppressExternalThemeReload = true;
            try { WinUiThemeManager.SetBackdrop(mat); }
            finally { _suppressExternalThemeReload = false; }
            AcrylicOpacityPanel.Visibility = mat == BackdropMaterial.Acrylic ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnAcrylicOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        _suppressExternalThemeReload = true;
        try
        {
            CoreSvc.Settings.SetAcrylicOpacityLight((int)AcrylicLightSlider.Value);
            CoreSvc.Settings.SetAcrylicOpacityDark((int)AcrylicDarkSlider.Value);
            AcrylicLightSlider.Header = $"浅色亚克力不透明度 ({CoreSvc.Settings.AcrylicOpacityLight}%)";
            AcrylicDarkSlider.Header = $"深色亚克力不透明度 ({CoreSvc.Settings.AcrylicOpacityDark}%)";
            WinUiThemeManager.ApplyAll();
        }
        finally { _suppressExternalThemeReload = false; }
    }

    private void OnUiScaleChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        var v = (int)UiScaleSlider.Value;
        UiScaleSlider.Header = $"软件缩放 ({v}%)";
        CoreSvc.Settings.SetUiScalePercent(v);
        BiliTouch.WinUI.Helpers.WinUiScale.SetPercent(v);
    }

    private void OnHoverPreviewClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.HoverPreview = HoverPreviewCheck.IsChecked == true;
        CoreSvc.Settings.Save();
    }

    private void OnCardColumnsSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        var v = (int)CardColumnsSlider.Value;
        // 1 列不是有效档位：0 = 自动，2~8 = 固定列数
        if (v == 1) v = 2;
        CardColumnsSlider.Header = v <= 0 ? "卡片列数（自动）" : $"卡片列数（固定 {v} 列）";
        CoreSvc.Settings.SetCardColumns(v);
        App.MainWindow?.RefreshFeedMetrics();
    }

    private void OnPlayerLayoutSegChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        CoreSvc.Settings.SetWebPlayerLayout(tag == "web");
    }

    private void OnGeneralPlayerToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetPortraitVideoOptimization(PortraitOptToggle.IsOn);
        CoreSvc.Settings.SetPlayerDefaultMaximized(PlayerMaxToggle.IsOn);
    }

    private void OnTabletModeSegChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (Enum.TryParse<TabletMode>(tag, out var mode))
        {
            CoreSvc.Settings.SetTabletMode(mode);
            App.MainWindow?.ApplyResponsiveLayout(force: true);
        }
    }

    private void OnCloseToTrayToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetCloseToTray(CloseToTrayToggle.IsOn);
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e) => WinUiTrayService.Instance.MinimizeToTray();

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || FontBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        CoreSvc.Settings.SetFont(tag);
    }

    private void OnTouchpadSensChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        var val = (int)TouchpadSensSlider.Value;
        TouchpadSensSlider.Header = $"触控板 / 滚轮滚动灵敏度 ({val}%)";
        CoreSvc.Settings.SetTouchpadFeedSensitivity(val);
    }

    private void OnPlaybackOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || VolumeStepBox.SelectedIndex < 0 || ResumeBox.SelectedIndex < 0) return;
        var settings = CoreSvc.Settings;
        settings.HoldToSpeed = HoldSpeedCheck.IsChecked == true;
        settings.ReverseVolumeWheel = ReverseWheelCheck.IsChecked == true;
        settings.VolumeWheelStep = VolumeStepBox.SelectedIndex switch { 0=>1, 1=>2, _=>5 };
        settings.ResumeMode = ResumeBox.SelectedIndex;
        settings.Save();
    }

    private void OnTouchpadPlayerStyleChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        CoreSvc.Settings.UpdatePlayerPointerPreferences(touchpadWebStyle: tag == "web");
    }

    private void OnMouseClickBehaviorChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        CoreSvc.Settings.UpdatePlayerPointerPreferences(mouseClickTogglesControls: tag == "controls");
    }

    private void OnUiAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UiAdapterBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        CoreSvc.Settings.SetUiAdapter(tag);
    }

    private void OnFilterKeywordLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreFilterService.Instance.TitleKeyword = FilterTitleBox.Text;
        CoreFilterService.Instance.UpKeyword = FilterUpBox.Text;
    }

    private void OnClearFiltersClick(object sender, RoutedEventArgs e)
    {
        CoreFilterService.Instance.ClearAll();
        FilterTitleBox.Text = "";
        FilterUpBox.Text = "";
        RefreshFilterRulesUi();
        AppShell.ShowToast("已清除所有屏蔽规则");
    }

    // ---- 播放事件处理器 ----

    private void OnDecoderAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DecoderAdapterBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        CoreSvc.Settings.SetDecoderAdapter(tag);
    }

    private void OnVideoEnhChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        VideoEnhSubPanel.Visibility = VideoEnhExpToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        CoreSvc.Settings.UpdateVideoEnhancement(
            experimental: VideoEnhExpToggle.IsOn,
            active: VideoEnhActiveToggle.IsOn);
    }

    private void OnVideoEnhModeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        VideoEnhHwVsrPanel.Visibility = tag is "显卡硬件VSR" or "NVIDIA_VSR" or "INTEL_VSR" ? Visibility.Visible : Visibility.Collapsed;
        VideoEnhCustomPanel.Visibility = tag == "自定义超分" ? Visibility.Visible : Visibility.Collapsed;
        CoreSvc.Settings.UpdateVideoEnhancement(mode: tag);
    }

    private void OnHwVsrScaleChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale))
            CoreSvc.Settings.UpdateVideoEnhancement(hardwareVsrScale: scale);
    }

    private void OnVideoEnhCustomChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CustomScalerBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        CoreSvc.Settings.UpdateVideoEnhancement(scaler: tag);
    }

    private void OnVideoEnhCustomToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.UpdateVideoEnhancement(
            casSharpen: CustomCasToggle.IsOn,
            deband: CustomDebandToggle.IsOn);
    }

    // ---- 独立 HDR / 杜比视界与显示器 ICC 色彩管理 ----

    private void RefreshDisplayColorStatus()
    {
        try
        {
            var hwnd = App.MainWindow != null ? WindowNative.GetWindowHandle(App.MainWindow) : IntPtr.Zero;
            var info = WinUiDisplayColorHelper.QueryDisplayForWindow(hwnd);
            DisplayColorStatusText.Text = info.SummaryText;
        }
        catch
        {
            DisplayColorStatusText.Text = "无法读取显示器 DXGI 色彩状态";
        }
    }

    private void PopulateSystemIccProfiles(string selectedPath)
    {
        var prevLoading = _loading;
        _loading = true;
        try
        {
            IccProfileBox.Items.Clear();
            var profiles = WinUiDisplayColorHelper.EnumerateSystemIccProfiles();
            ComboBoxItem? matched = null;
            foreach (var p in profiles)
            {
                var item = new ComboBoxItem { Content = p.DisplayName, Tag = p.FilePath };
                IccProfileBox.Items.Add(item);
                if (!string.IsNullOrWhiteSpace(selectedPath) && string.Equals(p.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase))
                    matched = item;
            }
            if (matched == null && !string.IsNullOrWhiteSpace(selectedPath) && File.Exists(selectedPath))
            {
                matched = new ComboBoxItem { Content = $"{Path.GetFileName(selectedPath)}（外部文件）", Tag = selectedPath };
                IccProfileBox.Items.Insert(0, matched);
            }
            IccProfileBox.SelectedItem = matched;
            UpdateIccActivePathLabel(selectedPath);
        }
        finally
        {
            _loading = prevLoading;
        }
    }

    private void UpdateIccActivePathLabel(string? path)
    {
        var show = CoreSvc.Settings.IccProfileMode == "Custom" && !string.IsNullOrWhiteSpace(path);
        IccActivePathText.Text = show ? $"当前色彩文件：{path}" : "";
        IccActivePathText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHdrPeakSliderHeader()
    {
        var v = (int)HdrPeakNitsSlider.Value;
        HdrPeakNitsSlider.Header = v <= 0
            ? "目标峰值亮度（自动读取显示器峰值）"
            : $"目标峰值亮度（手动 {v} nits）";
    }

    private void OnRefreshDisplayColorClick(object sender, RoutedEventArgs e)
    {
        RefreshDisplayColorStatus();
        PopulateSystemIccProfiles(CoreSvc.Settings.IccProfilePath);
        AppShell.ShowToast("已刷新显示器色彩状态与系统 ICC 列表");
    }

    private void OnColorSettingSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var mode = (HdrOutputModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var algo = (ToneMapAlgoBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        CoreSvc.Settings.UpdateColorSettings(hdrOutputMode: mode, toneMapAlgo: algo);
    }

    private void OnColorSettingToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.UpdateColorSettings(computePeak: HdrComputePeakToggle.IsOn, nvidiaTrueHdr: NvidiaTrueHdrToggle.IsOn);
    }

    private void OnHdrPeakSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        UpdateHdrPeakSliderHeader();
        var v = (int)HdrPeakNitsSlider.Value;
        CoreSvc.Settings.UpdateColorSettings(targetPeakNits: v);
    }

    private void OnIccModeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        IccCustomRow.Visibility = tag == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        CoreSvc.Settings.UpdateColorSettings(iccMode: tag);
        UpdateIccActivePathLabel(CoreSvc.Settings.IccProfilePath);
    }

    private void OnIccProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || IccProfileBox.SelectedItem is not ComboBoxItem { Tag: string path }) return;
        CoreSvc.Settings.UpdateColorSettings(iccMode: "Custom", iccPath: path);
        UpdateIccActivePathLabel(path);
    }

    private async void OnBrowseIccClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".icc");
            picker.FileTypeFilter.Add(".icm");
            if (App.MainWindow != null)
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file == null || string.IsNullOrWhiteSpace(file.Path)) return;
            CoreSvc.Settings.UpdateColorSettings(iccMode: "Custom", iccPath: file.Path);
            IccCustomBtn.IsChecked = true;
            IccCustomRow.Visibility = Visibility.Visible;
            PopulateSystemIccProfiles(file.Path);
            AppShell.ShowToast($"已应用色彩文件：{Path.GetFileName(file.Path)}");
        }
        catch (Exception ex)
        {
            AppShell.ShowToast($"选择色彩文件失败：{ex.Message}");
        }
    }

    // ---- 音频输出模式与杜比全景声链路诊断 ----

    private void OnAudioOutputModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AudioOutputModeBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        CoreSvc.Settings.UpdateAudioOutputSettings(mode: tag);
    }

    private void RefreshAudioDiagnosticsUi()
    {
        try
        {
            var report = WinUiAudioDiagnostics.InspectAudioChain();
            AudioDiagHeadlineText.Text = report.SummaryHeadline;
            AudioDiagDetailText.Text = report.DetailedReport;
        }
        catch (Exception ex)
        {
            AudioDiagHeadlineText.Text = "音频诊断失败";
            AudioDiagDetailText.Text = ex.Message;
        }
    }

    private void OnRefreshAudioDiagClick(object sender, RoutedEventArgs e)
    {
        RefreshAudioDiagnosticsUi();
        AppShell.ShowToast("已完成本机杜比全景声链路检测");
    }

    private void OnCopyAudioDiagClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText($"{AudioDiagHeadlineText.Text}\r\n{AudioDiagDetailText.Text}");
            Clipboard.SetContent(dp);
            AppShell.ShowToast("已复制音频链路诊断报告");
        }
        catch { }
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || QualityBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var qn)) CoreSvc.Settings.SetPreferredQuality(qn);
    }

    private void OnCodecChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CodecBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (!Enum.TryParse<VideoCodecPreference>(tag, out var codec) || codec == CoreSvc.Settings.PreferredVideoCodec) return;
        CoreSvc.Settings.PreferredVideoCodec = codec;
        CoreSvc.Settings.Save();
    }

    private void OnAudioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || AudioBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (Enum.TryParse<AudioQuality>(tag, out var aq)) { CoreSvc.Settings.PreferredAudioQuality = aq; CoreSvc.Settings.Save(); }
    }

    private void OnBufferPolicyChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        var auto = tag == "auto";
        CoreSvc.Settings.SetAutoBufferPolicy(auto);
        NetworkCachingSlider.IsEnabled = !auto;
        NetworkCachingSlider.Header = auto
            ? $"网络缓冲（自动策略接管，手动兜底 {(int)NetworkCachingSlider.Value} ms）"
            : $"网络缓冲 ({(int)NetworkCachingSlider.Value} ms)";
    }

    private void OnNetworkCachingChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        var ms = (int)NetworkCachingSlider.Value;
        CoreSvc.Settings.SetNetworkCaching(ms);
        NetworkCachingSlider.Header = $"网络缓冲 ({ms} ms)";
    }

    private void OnPlaybackToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetNoLogin1080P(NoLogin1080Toggle.IsOn);
        CoreSvc.Settings.SetHardwareAcceleration(HwAccelToggle.IsOn);
    }

    private void OnCdnModeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (Enum.TryParse<CdnSelectMode>(tag, out var mode))
        {
            CdnManualRow.Visibility = mode == CdnSelectMode.Manual ? Visibility.Visible : Visibility.Collapsed;
            var manualId = (CdnManualBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? CdnOption.Fallback.Id;
            CoreSvc.Settings.SetCdn(mode, manualId, BlockPcdnToggle.IsOn);
        }
    }

    private void OnCdnManualChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CdnManualBox.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        CoreSvc.Settings.SetCdn(CoreSvc.Settings.CdnMode, id, BlockPcdnToggle.IsOn);
    }

    private void OnBlockPcdnToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetCdn(CoreSvc.Settings.CdnMode, CoreSvc.Settings.CdnManualId, BlockPcdnToggle.IsOn);
    }

    private void OnPreferIpv4Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetPreferIpv4(PreferIpv4Toggle.IsOn);
        AppShell.ShowToast(PreferIpv4Toggle.IsOn
            ? "已开启「优先使用 IPv4」，新连接将立即走 IPv4"
            : "已切换为双栈自动竞速 (Happy Eyeballs)");
    }

    private async void OnTestCdnClick(object sender, RoutedEventArgs e)
    {
        BtnCdnTest.IsEnabled = false;
        CdnStatusText.Text = "正在获取样本流并并发测速 B 站视频 CDN 节点…";
        try
        {
            var (sample, sampleErr, _, _) = await CoreSvc.Api.ResolveCdnSampleUrlsAsync();
            if (sample.Count == 0)
            {
                CdnStatusText.Text = string.IsNullOrWhiteSpace(sampleErr)
                    ? "未获取到测速样本流，将沿用默认 CDN"
                    : $"未能获取测速样本流：{sampleErr}";
                return;
            }
            CoreSvc.Cdn.InvalidateCache();
            var ranked = await CoreSvc.Cdn.RankAsync(sample);
            var report = CoreSvc.Cdn.LastReport;
            CdnStatusText.Text = !string.IsNullOrWhiteSpace(report)
                ? report
                : (ranked.Count > 0 ? $"测速完成 · 最快节点 {ranked[0].BytesPerSecond / 1024} KB/s" : "测速完成");
            AppShell.ShowToast("CDN 测速完成");
        }
        catch (Exception ex)
        {
            CdnStatusText.Text = $"测速失败：{ex.Message}";
        }
        finally
        {
            BtnCdnTest.IsEnabled = true;
        }
    }

    private async void OnRunNetworkDiagnosticClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot == null) return;
        await NetworkDiagnosticDialog.ShowAsync(
            XamlRoot,
            onCompleted: report =>
            {
                if (NetDiagStatusText != null)
                    NetDiagStatusText.Text = $"最近检测 ({report.Timestamp.ToLocalTime():HH:mm:ss})：{report.OverallTitle} · {report.OverallConclusion}";
            });
    }

    // ---- 弹幕与 SponsorBlock 事件处理器 ----

    private void OnDanmakuSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveDanmakuSettings();
    }

    private void OnDanmakuSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        UpdateDanmakuSliderHeaders();
        SaveDanmakuSettings();
    }

    private void OnDmSpeedSegChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string tag }) return;
        if (int.TryParse(tag, out var level))
            SaveDanmakuSettings(speedOverride: level);
    }

    private void OnRestoreDanmakuTypesClick(object sender, RoutedEventArgs e)
    {
        CoreSvc.Settings.RestoreDanmakuTypes();
        LoadSettingsIntoUi();
        AppShell.ShowToast("已恢复显示全部弹幕类型");
    }

    private void OnDmKeywordsTextChanged(object sender, TextChangedEventArgs e) => UpdateDanmakuRuleCount();

    private void OnSubtitleSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.UpdateSubtitleSettings(enabled: SubtitleEnabledToggle.IsOn);
    }

    private void OnSubtitleLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SubtitleLangBox.SelectedItem is not ComboBoxItem item) return;
        CoreSvc.Settings.UpdateSubtitleSettings(preferredLang: item.Tag?.ToString() ?? "");
    }

    private void OnSubtitleFontScaleChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        var pct = (int)Math.Round(e.NewValue);
        SubtitleFontScaleSlider.Header = $"字幕字号缩放 ({pct}%)";
        CoreSvc.Settings.UpdateSubtitleSettings(fontScalePercent: pct);
    }

    private void OnDmKeywordsLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveDanmakuSettings();
    }

    private void SaveDanmakuSettings(int? speedOverride = null)
    {
        var speed = speedOverride ?? CoreSvc.Settings.DanmakuSpeedLevel;
        CoreSvc.Settings.UpdateDanmakuSettings(
            enabled: DmEnabledToggle.IsOn,
            areaPercent: (int)DmAreaSlider.Value,
            smartFilter: DmSmartFilterToggle.IsOn,
            blockKeywords: DmKeywordsBox.Text,
            colorful: DmColorfulToggle.IsOn,
            filterScroll: DmScrollToggle.IsChecked == true,
            filterFixed: DmFixedToggle.IsChecked == true,
            filterColorful: DmColorFilterToggle.IsChecked == true,
            filterAdvanced: DmAdvancedToggle.IsChecked == true,
            opacityPercent: (int)DmOpacitySlider.Value,
            fontScalePercent: (int)DmFontScaleSlider.Value,
            speedLevel: speed,
            outline: DmOutlineToggle.IsOn);
    }

    private void OnSponsorBlockChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = SponsorBlockToggle.IsOn;
        SponsorCategoriesPanel.Opacity = enabled ? 1.0 : 0.45;
        SponsorCategoriesPanel.IsHitTestVisible = enabled;
        var selected = _sponsorCheckBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Id).ToHashSet();
        CoreSvc.Settings.SetSponsorBlock(enabled, string.Join(",", selected));
        UpdateSponsorSummary(selected);
    }

    // ---- 数据管理事件处理器 ----

    private void OnLoginClick(object sender, RoutedEventArgs e) => AppShell.OpenLogin();

    private void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        CoreSvc.Session.Clear();
        _ = RefreshAccountAndCacheStatsAsync();
        AppShell.ShowToast("已退出登录");
    }

    private void OnOpenDownloadDirClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DownloadDir);
        LinkLauncher.OpenInExplorer(AppPaths.DownloadDir);
    }

    private async void OnChangeDownloadDirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (App.MainWindow != null)
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            var effective = CoreSvc.Settings.SetDownloadDir(folder.Path);
            CacheLocationText.Text = effective;
            AppShell.ShowToast($"缓存位置已更改为：{effective}");
        }
        catch (Exception ex)
        {
            AppShell.ShowToast("更改目录失败：" + ex.Message);
        }
    }

    private void OnResetDownloadDirClick(object sender, RoutedEventArgs e)
    {
        var effective = CoreSvc.Settings.SetDownloadDir("");
        CacheLocationText.Text = effective;
        AppShell.ShowToast("已恢复默认缓存位置");
    }

    private async void OnClearImgCacheClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var freed = await Task.Run(WinUiImageCache.ClearAll);
            await RefreshAccountAndCacheStatsAsync();
            AppShell.ShowToast($"已清理封面图片缓存，释放 {FormatBytes(freed)}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"清理失败：{ex.Message}"); }
    }

    private async void OnClearVideoCacheClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var freed = await Task.Run(() => ShortVideoCache.ClearAll() + ClearExternalRemuxCache());
            await RefreshAccountAndCacheStatsAsync();
            AppShell.ShowToast($"已清理视频合流缓存，释放 {FormatBytes(freed)}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"清理失败：{ex.Message}"); }
    }

    private void OnOpenDataDirClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        LinkLauncher.OpenInExplorer(AppPaths.DataDir);
    }

    // ---- 关于与更新事件处理器 ----

    private void OnOpenBiliTouchAuthorClick(object sender, RoutedEventArgs e) => AppShell.OpenUserSpace(BiliTouchAuthorMid, "中三");
    private void OnOpenUpstreamAuthorClick(object sender, RoutedEventArgs e) => AppShell.OpenUserSpace(UpstreamAuthorMid, "ABing");

    private void OnAutoUpdateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetAutoCheckUpdate(AutoUpdateToggle.IsOn);
    }

    private void OnPreferUpdateMirrorToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CoreSvc.Settings.SetPreferUpdateMirror(PreferUpdateMirrorToggle.IsOn);
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows())
        {
            await global::Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/zhongsanZN/BiliTouch/releases"));
            return;
        }
        BtnCheckUpdate.IsEnabled = false;
        UpdateStatusText.Text = "正在向 GitHub Releases 查询最新版本…";
        try
        {
            var info = await CoreUpdateService.CheckLatestAsync(App.VersionText);
            if (info == null)
            {
                UpdateStatusText.Text = $"当前已是最新版本 ({App.VersionText})";
                return;
            }
            UpdateStatusText.Text = $"发现新版本 v{info.Version}：{info.Title}";
            if (App.MainWindow != null)
                await App.MainWindow.ShowUpdatePromptAsync(info, allowSkip: false);
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private async void OnShowDisclaimerClick(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var line in DisclaimerText.Lines)
        {
            panel.Children.Add(new TextBlock
            {
                Text = line.Text,
                FontSize = line.Level == 0 ? 17 : line.Level == 1 ? 14 : 12.5,
                FontWeight = line.Level <= 1 ? FontWeights.Bold : FontWeights.Normal,
                Margin = new Thickness(line.Level == 3 ? 8 : 0, line.Level == 1 ? 8 : 0, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.Resources[line.Level <= 1 ? "BiliTextPrimaryBrush" : "BiliTextSecondaryBrush"] as Brush
            });
        }
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "免责声明",
            Content = new ScrollViewer { MaxHeight = 420, Content = panel },
            CloseButtonText = "我知道了"
        };
        await WinUiDialogService.ShowAsync(dlg, XamlRoot);
    }

    private void OnPlayLocalProbeClick(object sender, RoutedEventArgs e)
    {
        var path = HomePage.FindLocalProbeVideo();
        if (path != null) AppShell.OpenLocalVideo(path, "本地 1080P 硬件解码测试片 (motion-1080.mp4)");
        else AppShell.ShowToast("未找到本地测试片 artifacts/vmem-probe/motion-1080.mp4");
    }

    // ---- v0.4.0 迁移备份与历史版本回退接口 ----

    private void RefreshBackupSnapshotsUi()
    {
        _backupSnapshots.Clear();
        _backupSnapshots.AddRange(MigrationBackupService.ListBackups());
        BackupSnapshotBox.Items.Clear();
        foreach (var b in _backupSnapshots)
            BackupSnapshotBox.Items.Add(new ComboBoxItem { Content = b.DisplayTitle, Tag = b.BackupId });

        var pre040 = MigrationBackupService.GetLatestPreMigrationBackup();
        if (_backupSnapshots.Count > 0)
        {
            BackupSnapshotBox.SelectedIndex = 0;
            BtnRestoreBackup.IsEnabled = true;
            BackupSummaryText.Text = pre040 != null
                ? $"已保留升级前自动备份（{pre040.BackupId} · {pre040.Files.Count} 个文件），当前共有 {_backupSnapshots.Count} 个本地配置快照。"
                : $"当前共有 {_backupSnapshots.Count} 个本地配置快照，可随时一键还原（还原前会自动保护当前状态）。";
        }
        else
        {
            BtnRestoreBackup.IsEnabled = false;
            BackupSummaryText.Text = "当前暂无本地配置快照；点击「立即备份当前配置」即可保存设置、账号会话与屏蔽规则。";
        }

        RollbackRestoreBackupCheck.Visibility = pre040 == null ? Visibility.Collapsed : Visibility.Visible;
        RollbackRestoreBackupCheck.IsEnabled = pre040 != null;
        if (pre040 != null)
        {
            if (RollbackRestoreBackupCheck.IsChecked != true)
                RollbackRestoreBackupCheck.IsChecked = true;
            RollbackRestoreBackupCheck.Content = $"回退安装前自动还原升级前备份 ({pre040.BackupId})";
        }
        else
        {
            RollbackRestoreBackupCheck.IsChecked = false;
            RollbackRestoreBackupCheck.Content = "回退安装前自动还原升级前备份（暂无旧版快照）";
        }
    }

    private void OnCreateBackupClick(object sender, RoutedEventArgs e)
    {
        var info = MigrationBackupService.CreateBackup($"手动备份 (v{App.VersionText})", App.VersionText);
        RefreshBackupSnapshotsUi();
        if (info != null)
            AppShell.ShowToast($"配置快照已创建：{info.BackupId}（{info.Files.Count} 个文件）");
        else
            AppShell.ShowToast("配置备份失败，请确认数据目录可写");
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        if (BackupSnapshotBox.SelectedItem is not ComboBoxItem { Tag: string backupId })
        {
            AppShell.ShowToast("请先选择一个要还原的备份快照");
            return;
        }

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "还原本地配置快照",
            Content = $"确定将配置还原至快照「{backupId}」？\n\n还原前系统会自动将当前配置另存为一份保护快照，确保不会丢失任何数据。还原完成后建议重启应用以使全部设置生效。",
            PrimaryButtonText = "确认还原",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

        var (ok, _, msg) = MigrationBackupService.RestoreBackup(backupId, App.VersionText);
        if (ok)
        {
            CoreSvc.Settings.ReloadFromDisk();
            CoreSvc.Session.Load();
            CoreSvc.SearchHistory.Load();
            DynamicSeenStore.Reload();
            CoreFilterService.Instance.Reload();
            WinUiScale.SetPercent(CoreSvc.Settings.UiScalePercent);
            WinUiThemeManager.ApplyAll();
            WinUiThemeManager.NotifySkinChanged();
            LoadSettingsIntoUi();
        }
        RefreshBackupSnapshotsUi();
        AppShell.ShowToast(msg);
    }

    private void OnOpenBackupsDirClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(MigrationBackupService.BackupsRootDir);
        LinkLauncher.OpenInExplorer(MigrationBackupService.BackupsRootDir);
    }

    private async void OnOpenGuideClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow != null)
                await App.MainWindow.ShowGuideAsync();
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void OnRefreshRollbackListClick(object sender, RoutedEventArgs e) =>
        _ = LoadRollbackReleasesAsync(forceRefresh: true);

    private void OnOpenAllReleasesClick(object sender, RoutedEventArgs e) =>
        LinkLauncher.OpenInSystemBrowser(CoreUpdateService.AllReleasesPageUrl);

    private async Task LoadRollbackReleasesAsync(bool forceRefresh)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_rollbackBusy || (_rollbackListLoaded && !forceRefresh)) return;
        BtnLoadRollbackList.IsEnabled = false;
        BtnRollbackInstall.IsEnabled = false;
        RollbackStatusText.Text = "正在从 GitHub Releases 拉取可回退的历史版本列表…";

        try
        {
            var releases = await CoreUpdateService.FetchReleasesAsync(20);
            _rollbackReleases.Clear();
            CoreUpdateService.TryParseVersion(App.VersionText, out var currentVer);

            // 优先展示低于当前版本（如 0.3.16 / 0.3.15 等）以及所有携带安装包的 Release
            var candidates = releases.Where(r => r.Version != currentVer).ToList();
            if (candidates.Count == 0) candidates = releases;
            _rollbackReleases.AddRange(candidates);

            RollbackVersionBox.Items.Clear();
            foreach (var r in _rollbackReleases)
                RollbackVersionBox.Items.Add(new ComboBoxItem { Content = r.DisplayLabel, Tag = r.TagName });

            _rollbackListLoaded = true;
            if (_rollbackReleases.Count > 0)
            {
                // 默认选中最近一个低于当前版本的稳定版（如 v0.3.16）
                var preferredIdx = _rollbackReleases.FindIndex(r => r.Version < currentVer && r.HasSetup && !r.IsPrerelease);
                RollbackVersionBox.SelectedIndex = preferredIdx >= 0 ? preferredIdx : 0;
                RollbackStatusText.Text = $"已获取 {_rollbackReleases.Count} 个可自选历史版本（当前架构：{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "ARM64" : "x64")}）";
            }
            else
            {
                RollbackStatusText.Text = "暂未找到可回退的历史 Release，请点击「全部历史版本」手动查看";
            }
        }
        catch (Exception ex)
        {
            RollbackStatusText.Text = $"获取历史版本失败：{ex.Message}（可点击「刷新列表」重试或打开 GitHub Releases）";
        }
        finally
        {
            BtnLoadRollbackList.IsEnabled = true;
            UpdateRollbackSelectionUi();
        }
    }

    private void OnRollbackVersionChanged(object sender, SelectionChangedEventArgs e) => UpdateRollbackSelectionUi();

    private CoreUpdateInfo? GetSelectedRollbackRelease()
    {
        var idx = RollbackVersionBox.SelectedIndex;
        return idx >= 0 && idx < _rollbackReleases.Count ? _rollbackReleases[idx] : null;
    }

    private void UpdateRollbackSelectionUi()
    {
        var sel = GetSelectedRollbackRelease();
        if (sel == null)
        {
            BtnRollbackInstall.IsEnabled = false;
            RollbackNotesText.Visibility = Visibility.Collapsed;
            return;
        }
        BtnRollbackInstall.IsEnabled = !_rollbackBusy;
        BtnRollbackInstall.Content = sel.HasSetup ? $"下载并回退至 {sel.TagName}" : $"前往下载 {sel.TagName} ↗";
        var summary = string.IsNullOrWhiteSpace(sel.Notes)
            ? sel.Title
            : sel.Notes.Replace("\r\n", " ").Replace("\n", " ").Trim();
        RollbackNotesText.Text = summary;
        RollbackNotesText.Visibility = string.IsNullOrWhiteSpace(summary) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnRollbackInstallClick(object sender, RoutedEventArgs e)
    {
        if (_rollbackBusy) return;
        var target = GetSelectedRollbackRelease();
        if (target == null) return;

        if (!target.HasSetup)
        {
            LinkLauncher.OpenInSystemBrowser(target.ReleaseUrl);
            return;
        }

        var restoreBackup = RollbackRestoreBackupCheck.IsChecked == true ? MigrationBackupService.GetLatestPreMigrationBackup() : null;
        var confirmText = $"准备将 BiliTouch 回退安装至 {target.TagName}（{target.SetupFileName}）：\n\n"
            + $"• 回退前会自动备份当前 v{App.VersionText} 配置快照，不会丢失数据；\n"
            + (restoreBackup != null
                ? $"• 将自动还原升级前配置快照「{restoreBackup.BackupId}」；\n"
                : "• 保留当前配置目录（不覆写用户数据）；\n")
            + "• 下载完成后校验 SHA-256 并静默运行目标版本安装程序，完成后自动重启。\n\n确认继续回退吗？";

        _rollbackBusy = true;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"确认回退至 {target.TagName}",
            Content = confirmText,
            PrimaryButtonText = "确认下载并回退",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary)
        {
            _rollbackBusy = false;
            return;
        }

        BtnRollbackInstall.IsEnabled = false;
        BtnLoadRollbackList.IsEnabled = false;
        RollbackVersionBox.IsEnabled = false;
        RollbackProgressBar.Value = 0;
        RollbackProgressBar.Visibility = Visibility.Visible;

        try
        {
            // 1. 先自动留存一份当前版本状态快照
            RollbackStatusText.Text = $"正在备份当前 v{App.VersionText} 配置状态…";
            MigrationBackupService.CreateBackup($"回退至 {target.TagName} 前自动备份", App.VersionText, target.TagName, isPreMigration: false, customPrefix: "pre-rollback");
            RefreshBackupSnapshotsUi();

            // 2. 下载目标版本安装包并校验 SHA-256（支持国内镜像加速与自动多源容灾）
            var activeEndpoint = CoreSvc.Settings.PreferUpdateMirror ? "国内镜像" : "GitHub 直连";
            RollbackStatusText.Text = $"正在通过 {activeEndpoint} 下载 {target.TagName} 安装包…";
            var installerPath = await CoreUpdateService.DownloadInstallerAsync(
                target,
                new Progress<double>(p => DispatcherQueue.TryEnqueue(() =>
                {
                    RollbackProgressBar.Value = p * 100.0;
                    RollbackStatusText.Text = $"正在通过 {activeEndpoint} 下载 {target.TagName} 安装包：{p * 100:0}%";
                })),
                CancellationToken.None,
                preferMirror: CoreSvc.Settings.PreferUpdateMirror,
                onEndpointChanged: label =>
                {
                    activeEndpoint = label;
                    DispatcherQueue.TryEnqueue(() => RollbackStatusText.Text = $"正在连接 {label} 下载 {target.TagName} 安装包…");
                });

            // 3. 如勾选，在启动安装器前还原 pre-0.4.0 备份配置并冻结写盘（防止退出 Flush 把 0.4.0 配置覆盖回去）
            if (restoreBackup != null)
            {
                RollbackStatusText.Text = $"正在还原升级前备份 {restoreBackup.BackupId}…";
                var restoreRes = MigrationBackupService.RestoreBackup(restoreBackup.BackupId, App.VersionText, createSafetyBackup: false);
                if (!restoreRes.ok)
                    throw new InvalidOperationException($"升级前配置还原失败：{restoreRes.message}");
                CoreSvc.Settings.FreezeForExit();
            }

            RollbackStatusText.Text = $"校验通过，正在启动 {target.TagName} 安装程序…";
            var isLegacy = target.Version < new Version(0, 4, 0);
            CoreUpdateService.LaunchSilentUpgradeAndExit(installerPath, () => WinUiTrayService.Instance.RequestExit(), isRollbackToLegacy: isLegacy);
        }
        catch (Exception ex)
        {
            RollbackStatusText.Text = $"回退失败：{ex.Message}";
            AppShell.ShowToast("版本回退失败：" + ex.Message);
        }
        finally
        {
            _rollbackBusy = false;
            BtnLoadRollbackList.IsEnabled = true;
            RollbackVersionBox.IsEnabled = true;
            RollbackProgressBar.Visibility = Visibility.Collapsed;
            UpdateRollbackSelectionUi();
        }
    }
}
