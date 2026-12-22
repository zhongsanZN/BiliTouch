using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Playback;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace BiliTouch.WinUI.AppWindows;

/// <summary>
/// 1:1 复刻原版 WPF LiveRoomWindow.xaml/.cs（结合 WinUI 3 libmpv D3D11 零拷贝 + Win2D 硬件弹幕）：
/// - 44px 自定义顶栏（在线人数徽标 + 弹幕栏开关 + 铺满窗口 + 统一三键 + 皮肤底图）
/// - 直播间头部（标题 + 直播状态胶囊 + 主播跳转 + 分区 + 房间号 + 头像 + 关注 + 浏览器打开）
/// - 与播放页完全对齐的底部渐变播控栏（播放/暂停、重连实时、音量滑块、真实可选清晰度+画质增强、弹幕开关、弹幕设置、全屏）
/// - 自动隐藏控制栏 + 触屏单击显隐（无 PointerExited 瞬收 Bug）+ 双击全屏 + 双指捏合全屏 + 左右上下滑亮度/音量 + 滚轮音量
/// - 右侧实时弹幕栏（清屏、可折叠直播公告、SC 醒目留言置顶倒计时、历史弹幕预加载、自动滚底 + 回到最新弹幕悬浮胶囊、发弹幕）
/// </summary>
public sealed partial class LiveRoomWindow : Window
{
    private long _roomId;
    private long _anchorUid;
    private string _anchorName = "";
    private bool _followed;
    private bool _followingBusy;
    private int _liveStatus = 1;
    private int _qn;
    private List<(int qn, string label)> _qualityOptions = new();

    private readonly ObservableCollection<LiveChatEntry> _chats = new();
    private readonly List<LiveChatEntry> _superChats = new();
    private MpvSwapChainEngine? _engine;
    private CoreLiveDanmakuClient? _wsClient;
    private WinUiPrecisionTouchpadInput? _precisionTouchpad;
    private WinUiSmtcBridge? _smtc;

    private bool _dmEnabled = true;
    private bool _isPaused;
    private bool _isFullscreen;
    private bool _isPip;
    private bool _isFillWindow;
    private bool _isPinnedTop;
    private bool _chatVisible = true;
    private bool _controlsVisible = true;
    private bool _pointerOverControls;
    private bool _flyoutOpen;
    private readonly LiveChatAutoScrollController _chatAutoScroll = new();
    private bool _chatScrollScheduled;
    private bool _chatScrollEventsHooked;
    private double _lastSnapAttemptTarget = -1;
    private long _lastSnapAttemptTick;
    private ScrollViewer? _chatScrollViewer;
    private PointerEventHandler? _chatWheelHandler;
    private PointerEventHandler? _chatPointerPressedHandler;
    private PointerEventHandler? _chatPointerReleasedHandler;
    private bool _disposed;
    private bool _auditMode;

    // 直播发弹幕样式、表情与 @回复状态
    private uint _dmColor = 0xFFFFFFu;
    private int _dmMode = 1;
    private int _dmFontSize = 25;
    private int _maxChatLength = 20;
    private long _replyMid;
    private string _replyUserName = "";
    private bool _sendingChat;
    private Flyout? _chatEmoteFlyout;
    private LiveEmotePickerControl? _chatEmotePicker;
    private Flyout? _chatStyleFlyout;
    private readonly Queue<(string Key, long Tick)> _recentSelfEchoes = new();

    // 直播流多线路选择、自动故障切换与弱网断流自动重连看门狗状态
    private readonly List<LiveStreamLine> _streamLines = new();
    private readonly HashSet<int> _failedLineIndices = new();
    private int _activeLineIndex = -1;
    private int _streamLinesGen;
    private string? _preferredLineKey;
    private readonly LiveStreamWatchdog _streamWatchdog = new();
    private readonly DispatcherTimer _autoReconnectTimer = new();
    private bool _autoReconnectPending;
    private int _autoReconnectAttemptPending;
    private int _autoReconnectExpectedGen;

    // 触控手势与防误触状态
    private readonly Dictionary<uint, Windows.Foundation.Point> _activeTouches = new();
    private bool _touchActive;
    private uint _touchPointerId;
    private double _touchStartX, _touchStartY;
    private int _touchAxis; // 0=未定, 1=左亮度, 2=右音量
    private double _touchStartVal;
    private double _brightness = 1.0;
    private long _touchLastTapTick;
    private long _lastTouchInputTick;
    private Windows.Foundation.Point _touchLastTapPt;
    private long _suppressMouseMoveUntil;
    private bool _pinchActive;
    private double _pinchStartDist;
    private bool _pinchTriggered;
    private long _pinchVolumeSuppressUntil;
    private long _mouseLastClickTick;
    private DispatcherTimer? _singleTapTimer;

    private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    private readonly DispatcherTimer _controlsAutoHideTimer = new() { Interval = TimeSpan.FromMilliseconds(2400) };
    private readonly DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _scClockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<TextBlock> _scRemainingLabels = new();
    private int _streamGen;
    private Action<string>? _engineErrorHandler;

    public FrameworkElement AuditRoot => RootGrid;

    public LiveRoomWindow(long roomId, string? initialTitle = null, bool auditMode = false)
    {
        InitializeComponent();
        _roomId = roomId;
        _auditMode = auditMode;
        _dmEnabled = CoreSvc.Settings.DanmakuEnabled;

        RoomTitleText.Text = string.IsNullOrWhiteSpace(initialTitle) ? $"直播间 {roomId}" : initialTitle;
        RoomIdText.Text = $"房间 {roomId}";
        Title = $"{RoomTitleText.Text} - BiliTouch 直播";

        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        WinUiThemeManager.RegisterWindow(this);
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        WinButtons.AttachWindow(this);
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 1280, 780);
        WindowChromeHelper.SetMinDipSize(this, 760, 560);
        WinUiScale.Register(ChatScaleHost);

        DmIconPath.Data = BiliIcons.ParseGeometry(BiliIcons.DanmakuPath);
        DmSlashLine.Data = BiliIcons.ParseGeometry(BiliIcons.DanmakuOffSlashPath);
        _dmColor = CoreSvc.Settings.DanmakuSendColor;
        _dmMode = CoreSvc.Settings.DanmakuSendMode;
        _dmFontSize = CoreSvc.Settings.DanmakuSendFontSize;
        UpdateDanmakuIconVisual();
        UpdateVolumeIconVisual();
        UpdateChatStyleButtonVisual();
        UpdateChatCharCounter();

        _precisionTouchpad = new WinUiPrecisionTouchpadInput(
            this,
            _ => null,
            OnLegacyHorizontalWheel,
            OnMouseXButtonDown);

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            AppWindow.Changed += (_, args) =>
            {
                if (args.DidPresenterChange && _isPip && AppWindow.Presenter?.Kind != AppWindowPresenterKind.CompactOverlay)
                {
                    _isPip = false;
                    if (AppWindow.Presenter is OverlappedPresenter opRestored)
                        opRestored.IsAlwaysOnTop = _isPinnedTop;
                    ApplyChromeAndPipLayout();
                }
                if (args.DidPositionChange || args.DidSizeChange)
                    _engine?.RefreshDisplayMetrics();
            };
        }

        _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); TouchOsd.Visibility = Visibility.Collapsed; };
        _controlsAutoHideTimer.Tick += (_, _) =>
        {
            _controlsAutoHideTimer.Stop();
            if (!_pointerOverControls && !_flyoutOpen && !_isPaused && _engine?.State == PlaybackState.Playing)
                SetControlsVisible(false);
        };
        _healthTimer.Tick += (_, _) => { if (!_disposed && !_auditMode) _ = RefreshRoomMetadataAsync(); };
        _scClockTimer.Tick += (_, _) =>
        {
            if (_disposed) return;
            RefreshSuperChatClocks();
            UpdateLiveStatsBadgeIfVisible();
            TickStreamWatchdog();
        };
        _autoReconnectTimer.Tick += OnAutoReconnectTimerTick;

        ChatList.ItemsSource = _chats;
        WinUiQuickCopyHelper.Attach(
            AnnouncementHost,
            () => AnnouncementText.PlainText,
            label: "直播公告",
            onFeedback: msg => ShowOsd(msg, "\uE8C8"));
        RootGrid.Loaded += OnLoaded;
        Activated += (_, _) => _precisionTouchpad?.RefreshChildHooks();
        WinUiThemeManager.ThemeChanged += OnThemeOrSkinChanged;
        WinUiThemeManager.SkinChanged += OnThemeOrSkinChanged;
        CoreSvc.Settings.VideoEnhancementChanged += OnVideoEnhancementSettingChanged;
        CoreSvc.Settings.ColorSettingsChanged += OnColorSettingsChanged;
        CoreSvc.Settings.AudioSettingsChanged += OnAudioSettingsChanged;
        LiveChatItemControl.ReplyRequested += OnChatItemReplyRequested;
        LiveChatItemControl.BlockKeywordRequested += OnChatItemBlockKeywordRequested;
        Closed += OnWindowClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshSkinSurfaces();
        ApplyResponsiveChatLayout();
        HookChatScrollViewer();
        UpdateDragRects();
        _precisionTouchpad?.RefreshChildHooks();
        if (!_auditMode)
        {
            _healthTimer.Start();
            _scClockTimer.Start();
            _ = InitLiveAsync();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _disposed = true;
        WinUiThemeManager.ThemeChanged -= OnThemeOrSkinChanged;
        WinUiThemeManager.SkinChanged -= OnThemeOrSkinChanged;
        CoreSvc.Settings.VideoEnhancementChanged -= OnVideoEnhancementSettingChanged;
        CoreSvc.Settings.ColorSettingsChanged -= OnColorSettingsChanged;
        CoreSvc.Settings.AudioSettingsChanged -= OnAudioSettingsChanged;
        LiveChatItemControl.ReplyRequested -= OnChatItemReplyRequested;
        LiveChatItemControl.BlockKeywordRequested -= OnChatItemBlockKeywordRequested;
        _precisionTouchpad?.Dispose();
        _precisionTouchpad = null;
        WinUiScale.Unregister(ChatScaleHost);
        TitleSkinSurface.DisposeResources();
        HeaderSkinSurface.DisposeResources();
        ChatSkinSurface.DisposeResources();
        _osdTimer.Stop();
        _controlsAutoHideTimer.Stop();
        _healthTimer.Stop();
        _scClockTimer.Stop();
        _autoReconnectTimer.Stop();
        _autoReconnectPending = false;
        _singleTapTimer?.Stop();
        UnhookChatScrollViewer();
        _wsClient?.Dispose();
        _wsClient = null;
        _smtc?.Dispose();
        _smtc = null;
        var eng = _engine;
        _engine = null;
        if (eng != null)
        {
            eng.StateChanged -= OnEngineStateChanged;
            eng.EndReached -= OnEngineEndReached;
            if (_engineErrorHandler != null) eng.ErrorOccurred -= _engineErrorHandler;
            eng.DisposeInBackground();
        }
    }

    private void OnThemeOrSkinChanged()
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
            RefreshSkinSurfaces();
        });
    }

    private void RefreshSkinSurfaces()
    {
        TitleSkinSurface.UpdateVisibilityAndInvalidate();
        HeaderSkinSurface.UpdateVisibilityAndInvalidate();
        ChatSkinSurface.UpdateVisibilityAndInvalidate();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveChatLayout();
        UpdateDragRects();
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || e.NewSize.Width <= 0) return;
        var compact = e.NewSize.Width < 520;
        BtnDanmakuSettings.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BtnLine.Visibility = e.NewSize.Width < 430 ? Visibility.Collapsed : Visibility.Visible;
        LiveControls.Padding = compact ? new Thickness(10, 6, 10, 6) : new Thickness(14, 8, 14, 8);
    }

    private void UpdateDragRects()
    {
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, 44, TopActions, WinButtons);
    }

    // ---- 直播初始化、取流与 WS 弹幕 ----

    private async Task InitLiveAsync()
    {
        try
        {
            _engine = new MpvSwapChainEngine();
            var dpi = (float)Math.Clamp(WindowChromeHelper.GetDpiScale(this), 0.5, 4.0);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _engine.AttachPanel(LiveSwapChainPanel, DispatcherQueue, dpi, hwnd);
            _smtc = new WinUiSmtcBridge(DispatcherQueue);
            _smtc.PlayRequested += () => { if (!_disposed && _isPaused) TogglePause(); };
            _smtc.PauseRequested += () => { if (!_disposed && !_isPaused) TogglePause(); };
            _smtc.StopRequested += () => { if (!_disposed && !_isPaused) TogglePause(); };
            _smtc.Attach(hwnd);
            _engine.SetVolume(CoreSvc.Settings.PlayerVolume);
            ApplyEnhancementFromSettings();
            _engine.StateChanged += OnEngineStateChanged;
            _engine.EndReached += OnEngineEndReached;
            _engineErrorHandler = OnEngineErrorOccurred;
            _engine.ErrorOccurred += _engineErrorHandler;
            _engine.Danmaku.ApplySettings(CoreSvc.Settings);
            _engine.Danmaku.SetEnabled(_dmEnabled);
            UpdateVolumeIconVisual();
            UpdateEnhancementButtonVisual();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            CoreHost.ReportError(ex);
            ShowPlaybackState($"播放器初始化失败：{ex.Message}", showRetry: true);
            return;
        }

        await RefreshRoomMetadataAsync(initialLoad: true);
        if (_disposed) return;

        // 并行拉取最近历史弹幕、用户房间弹幕权限、预热直播表情字典 + 连接实时 WebSocket 弹幕
        _ = LoadRecentMessagesAsync();
        _ = LoadLiveUserDanmakuConfigAsync();
        if (CoreSvc.Session.HasLogin)
            _ = CoreSvc.Api.GetLiveEmoticonsAsync(_roomId);
        StartDanmakuClient();

        if (_liveStatus != 0 && !_disposed)
            await OpenLiveStreamAsync(_qn);
    }

    private async Task LoadLiveUserDanmakuConfigAsync()
    {
        try
        {
            var cfg = await CoreSvc.Api.GetLiveUserInfoAsync(_roomId);
            if (_disposed) return;
            _maxChatLength = Math.Clamp(cfg.MaxLength, 20, 100);
            ChatInput.MaxLength = _maxChatLength;
            UpdateChatCharCounter();
        }
        catch { }
    }

    private async Task RefreshRoomMetadataAsync(bool initialLoad = false)
    {
        var (ok, err, details) = await CoreSvc.Api.GetLiveRoomDetailsAsync(_roomId);
        if (_disposed) return;
        if (ok && details != null)
        {
            var prevStatus = _liveStatus;
            if (details.RoomId > 0) _roomId = details.RoomId;
            _anchorUid = details.UserId;
            _anchorName = details.Anchor;
            _followed = details.Followed;
            _liveStatus = details.LiveStatus;

            RoomTitleText.Text = string.IsNullOrWhiteSpace(details.Title) ? $"直播间 {_roomId}" : details.Title;
            Title = $"{RoomTitleText.Text} - {details.Anchor} · BiliTouch 直播";
            _smtc?.UpdateMetadata(RoomTitleText.Text, details.Anchor, details.Face, canNext: false, canPrevious: false);
            AnchorNameText.Text = string.IsNullOrWhiteSpace(details.Anchor) ? "主播" : details.Anchor;
            AreaText.Text = details.Area;
            AreaDivider.Visibility = string.IsNullOrWhiteSpace(details.Area) ? Visibility.Collapsed : Visibility.Visible;
            RoomIdText.Text = $"房间 {_roomId}";

            UpdateLiveStatusVisuals(details.LiveStatus, details.Watched);
            UpdateFollowButtonVisual();

            if (!string.IsNullOrWhiteSpace(details.Face))
            {
                WinUiImageCache.SetDecodeWidth(AnchorAvatar, 96);
                WinUiImageCache.SetUrl(AnchorAvatar, details.Face);
            }

            if (!string.IsNullOrWhiteSpace(details.Announcement))
            {
                AnnouncementText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
                AnnouncementText.RenderRichText(details.Announcement);
                AnnouncementExpander.Visibility = Visibility.Visible;
            }
            else
            {
                AnnouncementExpander.Visibility = Visibility.Collapsed;
            }

            if (initialLoad && details.SuperChats.Count > 0)
            {
                foreach (var sc in details.SuperChats)
                    AddOrUpdateSuperChat(sc);
            }

            if (details.LiveStatus == 0)
            {
                CancelAutoReconnect();
                _streamWatchdog.ResetAll();
                ShowPlaybackState("主播暂未开播", showRetry: true);
                if (!initialLoad && prevStatus > 0) _engine?.Stop();
            }
            else if (!initialLoad && prevStatus == 0)
            {
                CancelAutoReconnect();
                _streamWatchdog.ResetAll();
                await OpenLiveStreamAsync(_qn);
            }
        }
        else if (initialLoad && !string.IsNullOrWhiteSpace(err))
        {
            LiveBarStatusText.Text = err;
        }
    }

    private void UpdateLiveStatusVisuals(int status, string? watched)
    {
        var (label, live) = status switch
        {
            1 => ("直播中", true),
            2 => ("轮播中", true),
            _ => ("未开播", false)
        };
        LiveStateText.Text = label;
        LiveBarStateText.Text = label;
        LiveStateBadge.Background = Application.Current.Resources[live ? "BiliAccentBrush" : "BiliControlFillHoverBrush"] as Brush;
        LiveStateText.Foreground = Application.Current.Resources[live ? "BiliTextOnAccentBrush" : "BiliTextSecondaryBrush"] as Brush;
        LiveBarDot.Background = Application.Current.Resources[live ? "BiliAccentBrush" : "BiliTextTertiaryBrush"] as Brush;

        if (!string.IsNullOrWhiteSpace(watched))
        {
            LiveOnlineText.Text = watched;
            LiveOnlineBox.Visibility = Visibility.Visible;
            LiveBarWatchedText.Text = $"· {watched}";
        }
    }

    private async Task LoadRecentMessagesAsync()
    {
        try
        {
            var recent = await CoreSvc.Api.GetRecentLiveMessagesAsync(_roomId);
            if (_disposed) return;
            foreach (var m in recent)
                AppendChat(m, emitOverlay: _dmEnabled);
        }
        catch { }
    }

    private void StartDanmakuClient()
    {
        _wsClient?.Dispose();
        _wsClient = new CoreLiveDanmakuClient(CoreSvc.Api);
        _wsClient.ConnectionChanged += connected =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || _wsClient == null) return;
                WsStatusText.Text = connected
                    ? "已连接 · 实时更新"
                    : (string.IsNullOrEmpty(_wsClient.LastError) ? "弹幕重连中…" : _wsClient.LastError);
            });
        };
        _wsClient.ChatReceived += entry =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed) return;
                if (entry.Kind == LiveChatKind.SuperChat)
                    AddOrUpdateSuperChat(entry);
                AppendChat(entry, emitOverlay: entry.Kind == LiveChatKind.Danmaku);
            });
        };
        _wsClient.SuperChatDeleted += ids =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || ids.Count == 0) return;
                var removed = _superChats.RemoveAll(sc => ids.Contains(sc.Id));
                if (removed > 0) RenderSuperChats();
            });
        };
        _wsClient.RoomEvent += (cmd, data) =>
        {
            DispatcherQueue.TryEnqueue(() => HandleRoomEvent(cmd, data));
        };
        _wsClient.Start(_roomId);
    }

    private void HandleRoomEvent(string cmd, JsonElement data)
    {
        if (_disposed) return;
        switch (cmd)
        {
            case "LIVE":
                _liveStatus = 1;
                CancelAutoReconnect();
                _streamWatchdog.ResetAll();
                UpdateLiveStatusVisuals(1, null);
                LiveBarStatusText.Text = "主播已开播";
                _ = OpenLiveStreamAsync(_qn);
                break;
            case "PREPARING":
            case "CUT_OFF":
            case "ROOM_LOCK":
                _liveStatus = 0;
                CancelAutoReconnect();
                _streamWatchdog.ResetAll();
                UpdateLiveStatusVisuals(0, null);
                _engine?.Danmaku.ClearAll();
                _engine?.Stop();
                ShowPlaybackState(cmd == "PREPARING" ? "本场直播已结束" : "直播暂时中断", showRetry: true);
                break;
            case "WATCHED_CHANGE":
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("text_large", out var wv))
                    UpdateLiveStatusVisuals(_liveStatus, wv.GetString());
                break;
            case "ROOM_CHANGE":
                if (data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("title", out var tv) && !string.IsNullOrWhiteSpace(tv.GetString()))
                        RoomTitleText.Text = tv.GetString()!;
                    if (data.TryGetProperty("area_name", out var av) && !string.IsNullOrWhiteSpace(av.GetString()))
                        AreaText.Text = av.GetString()!;
                }
                break;
        }
    }

    private async Task OpenLiveStreamAsync(int qn, bool isAutoReconnect = false)
    {
        if (_engine == null || _disposed) return;
        CancelAutoReconnect();
        if (!isAutoReconnect)
            _streamWatchdog.ResetAll();
        else
            _streamWatchdog.ResetCountersForNewStream();

        var myGen = ++_streamGen;
        _streamLines.Clear();
        _failedLineIndices.Clear();
        _activeLineIndex = -1;
        _streamLinesGen = myGen;
        ShowPlaybackState(
            isAutoReconnect
                ? $"网络波动，正在重新获取直播流（{_streamWatchdog.AutoReconnectAttempts}/{_streamWatchdog.MaxAutoReconnectAttempts}）…"
                : "正在连接直播画面…",
            showRetry: isAutoReconnect,
            showSpinner: true);
        var (ok, err, lines, actualQn, options) = await CoreSvc.Api.GetLivePlayLinesAsync(_roomId, qn);
        if (_disposed || _engine == null || myGen != _streamGen) return;
        if (!ok || lines == null || lines.Count == 0)
        {
            if (string.Equals(err, "主播还没有开播", StringComparison.Ordinal))
            {
                _liveStatus = 0;
                _streamWatchdog.ResetAll();
                UpdateLiveStatusVisuals(0, null);
                ShowPlaybackState("主播暂未开播", showRetry: true);
                return;
            }
            if (!_isPaused && _liveStatus != 0 && (isAutoReconnect || _streamWatchdog.AutoReconnectAttempts < _streamWatchdog.MaxAutoReconnectAttempts))
            {
                ScheduleAutoReconnect(err ?? "无法获取直播流地址");
                return;
            }
            ShowPlaybackState(err ?? "无法获取直播流地址", showRetry: true);
            return;
        }

        _qn = actualQn;
        _qualityOptions = options ?? new();
        if (_liveStatus == 0)
        {
            _liveStatus = 1;
            UpdateLiveStatusVisuals(1, null);
        }

        _streamLines.AddRange(lines);
        // 尽量保留用户此前手动偏好的线路（如弱网下手动切到了 HLS），未指定时默认线路 1
        var pickIdx = LiveStreamLine.MatchPreferredIndex(_streamLines, _preferredLineKey);
        if (pickIdx < 0 || pickIdx >= _streamLines.Count) pickIdx = 0;
        _activeLineIndex = pickIdx;
        var activeLine = _streamLines[pickIdx];
        UpdateLineButtonVisual();

        var activeLabel = _qualityOptions.FirstOrDefault(o => o.qn == actualQn).label;
        QualityText.Text = string.IsNullOrEmpty(activeLabel) ? "原画" : activeLabel;
        _isPaused = false;
        PlayPauseIcon.IsPause = true;
        PlayPauseIcon.Refresh();
        if (!isAutoReconnect) LiveBarStatusText.Text = "";

        await _engine.OpenAsync(new MediaSourceRequest
        {
            VideoUri = activeLine.Url,
            Title = RoomTitleText.Text,
            Referer = $"https://live.bilibili.com/{_roomId}",
            UserAgent = HttpDefaults.UserAgent,
            InitialVolume = CoreSvc.Settings.PlayerVolume,
            InitialMuted = _engine.IsMuted,
            InitialRate = 1.0,
            IsLive = true
        });
    }

    private LiveStreamLine? GetActiveStreamLine() =>
        _activeLineIndex >= 0 && _activeLineIndex < _streamLines.Count
            ? _streamLines[_activeLineIndex]
            : null;

    private void UpdateLineButtonVisual()
    {
        var line = GetActiveStreamLine();
        if (line != null)
        {
            LineText.Text = line.ShortLabel;
            ToolTipService.SetToolTip(BtnLine, $"当前：{line.DisplayLabel}\n点击切换直播线路");
        }
        else
        {
            LineText.Text = "线路 1";
            ToolTipService.SetToolTip(BtnLine, "切换直播线路（FLV 低延迟 / HLS 抗弱网）");
        }
    }

    private async Task SwitchToLineAsync(int targetIndex)
    {
        if (_disposed || _engine == null || !_engine.IsInitialized) return;
        if (targetIndex < 0 || targetIndex >= _streamLines.Count) return;

        CancelAutoReconnect();
        _streamWatchdog.ResetAll();
        _failedLineIndices.Clear();
        _isPaused = false;
        _activeLineIndex = targetIndex;
        var line = _streamLines[targetIndex];
        _preferredLineKey = line.Key;
        UpdateLineButtonVisual();

        PlayPauseIcon.IsPause = true;
        PlayPauseIcon.Refresh();
        LiveBarStatusText.Text = $"· 已切换至 {line.DisplayLabel}";
        ShowPlaybackState($"正在切换至 {line.DisplayLabel}…", showRetry: true, showSpinner: true);
        ShowOsd($"切换至 {line.ShortLabel} ({(line.IsHls ? "HLS" : line.Format.ToUpperInvariant())})", "\uE774");

        var expectedGen = _streamGen;
        try
        {
            await _engine.OpenAsync(new MediaSourceRequest
            {
                VideoUri = line.Url,
                Title = RoomTitleText.Text,
                Referer = $"https://live.bilibili.com/{_roomId}",
                UserAgent = HttpDefaults.UserAgent,
                InitialVolume = CoreSvc.Settings.PlayerVolume,
                InitialMuted = _engine.IsMuted,
                InitialRate = 1.0,
                IsLive = true
            });
        }
        catch (Exception ex)
        {
            if (!_disposed && expectedGen == _streamGen)
                TryFailoverOrAutoReconnect($"切换线路失败：{ex.Message}");
        }
    }

    private void CancelAutoReconnect()
    {
        _autoReconnectTimer.Stop();
        _autoReconnectPending = false;
    }

    private void OnEngineEndReached()
    {
        if (_disposed || _auditMode || _isPaused || _liveStatus == 0) return;
        TryFailoverOrAutoReconnect("直播流连接中断");
    }

    private void OnEngineErrorOccurred(string err)
    {
        if (_disposed) return;
        var isGpuReset = !string.IsNullOrEmpty(err) && err.Contains("显卡渲染设备", StringComparison.Ordinal);
        TryFailoverOrAutoReconnect(string.IsNullOrWhiteSpace(err) ? "播放异常" : err, isGpuReset);
    }

    private void TryFailoverOrAutoReconnect(string reason, bool isGpuReset = false)
    {
        if (_disposed || _auditMode) return;
        if (isGpuReset)
        {
            CancelAutoReconnect();
            ShowPlaybackState($"播放异常：{reason}", showRetry: true);
            return;
        }
        if (_isPaused || _liveStatus == 0) return;

        if (_streamLinesGen == _streamGen
            && _streamLines.Count > 1
            && _engine != null && _engine.IsInitialized)
        {
            if (_activeLineIndex >= 0 && _activeLineIndex < _streamLines.Count)
                _failedLineIndices.Add(_activeLineIndex);

            var nextIdx = -1;
            var start = _activeLineIndex >= 0 ? _activeLineIndex : 0;
            for (var step = 1; step < _streamLines.Count; step++)
            {
                var cand = (start + step) % _streamLines.Count;
                if (!_failedLineIndices.Contains(cand))
                {
                    nextIdx = cand;
                    break;
                }
            }

            if (nextIdx >= 0)
            {
                CancelAutoReconnect();
                _streamWatchdog.ResetCountersForNewStream();
                _activeLineIndex = nextIdx;
                var nextLine = _streamLines[nextIdx];
                UpdateLineButtonVisual();
                var triedCount = _failedLineIndices.Count;
                var total = _streamLines.Count;
                LiveBarStatusText.Text = $"· 自动切换至 {nextLine.DisplayLabel}";
                ShowPlaybackState($"当前线路波动，自动切换至 {nextLine.DisplayLabel} ({triedCount}/{total})…", showRetry: true, showSpinner: true);
                ShowOsd($"自动切换至 {nextLine.ShortLabel}", "\uE72C");
                _ = RetryLiveBackupAsync(nextLine, _streamLinesGen);
                return;
            }
        }

        ScheduleAutoReconnect(reason);
    }

    private void ScheduleAutoReconnect(string reason)
    {
        if (_disposed || _auditMode || _isPaused || _liveStatus == 0 || _autoReconnectPending) return;
        if (!_streamWatchdog.TryScheduleFreshReconnect(out var attempt, out var delayMs))
        {
            LiveBarStatusText.Text = "· 自动重连已达上限，请点击重新连接";
            ShowPlaybackState($"直播连接中断：{reason}", showRetry: true);
            return;
        }

        _autoReconnectPending = true;
        _autoReconnectAttemptPending = attempt;
        _autoReconnectExpectedGen = _streamGen;
        LiveBarStatusText.Text = $"· 网络波动，自动重连中 ({attempt}/{_streamWatchdog.MaxAutoReconnectAttempts})";
        ShowPlaybackState(
            $"网络波动，{delayMs / 1000.0:0.#} 秒后自动重连（{attempt}/{_streamWatchdog.MaxAutoReconnectAttempts}）…",
            showRetry: true,
            showSpinner: true);
        _autoReconnectTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _autoReconnectTimer.Start();
    }

    private void OnAutoReconnectTimerTick(object? sender, object e)
    {
        _autoReconnectTimer.Stop();
        _autoReconnectPending = false;
        if (_disposed || _auditMode || _isPaused || _liveStatus == 0 || _autoReconnectExpectedGen != _streamGen)
            return;
        _ = ExecuteAutoReconnectAsync(_autoReconnectAttemptPending, _autoReconnectExpectedGen);
    }

    private async Task ExecuteAutoReconnectAsync(int attempt, int expectedGen)
    {
        try
        {
            if (LiveStreamWatchdog.ShouldVerifyLiveStatusBeforeReconnect(attempt))
            {
                await RefreshRoomMetadataAsync();
                if (_disposed || _isPaused || _liveStatus == 0 || expectedGen != _streamGen)
                    return;
            }
            await OpenLiveStreamAsync(_qn, isAutoReconnect: true);
        }
        catch (Exception ex)
        {
            if (!_disposed && !_isPaused && _liveStatus != 0 && expectedGen == _streamGen)
                ScheduleAutoReconnect(ex.Message);
        }
    }

    private void TickStreamWatchdog()
    {
        if (_disposed || _auditMode || _engine == null) return;
        var stats = _engine.GetStats();
        var action = _streamWatchdog.Tick(_engine.State, stats.RenderedFrames, _isPaused, _liveStatus != 0, _autoReconnectPending);
        if (_engine.State == PlaybackState.Buffering && !_autoReconnectPending && PlaybackStateOverlay.Visibility == Visibility.Visible)
        {
            var snap = _engine.GetBufferingSnapshot();
            var (primary, secondary) = PlaybackStateResolver.FormatBufferingLabels(
                PlaybackState.Buffering, snap.BufferingPercent, snap.CacheSpeedBytesPerSec, snap.IsSeeking, isLive: true);
            ShowPlaybackState(primary, showRetry: false, subText: secondary, isMidBuffering: true);
        }
        switch (action)
        {
            case LiveWatchdogAction.RecoveredStable:
                if (LiveBarStatusText.Text.Contains("重连", StringComparison.Ordinal)
                    || LiveBarStatusText.Text.Contains("备用节点", StringComparison.Ordinal)
                    || LiveBarStatusText.Text.Contains("切换至", StringComparison.Ordinal))
                    LiveBarStatusText.Text = "";
                break;
            case LiveWatchdogAction.TriggerRecoveryBufferingTimeout:
                TryFailoverOrAutoReconnect("网络缓冲超时");
                break;
            case LiveWatchdogAction.TriggerRecoveryFrozenFrame:
                TryFailoverOrAutoReconnect("画面卡顿停滞");
                break;
            case LiveWatchdogAction.TriggerRecoveryEnded:
                TryFailoverOrAutoReconnect("直播流连接中断");
                break;
        }
    }

    private async Task RetryLiveBackupAsync(LiveStreamLine line, int expectedGen)
    {
        try
        {
            if (_disposed || expectedGen != _streamGen || _engine == null || !_engine.IsInitialized) return;
            await _engine.OpenAsync(new MediaSourceRequest
            {
                VideoUri = line.Url,
                Title = RoomTitleText.Text,
                Referer = $"https://live.bilibili.com/{_roomId}",
                UserAgent = HttpDefaults.UserAgent,
                InitialVolume = CoreSvc.Settings.PlayerVolume,
                InitialMuted = _engine.IsMuted,
                InitialRate = 1.0,
                IsLive = true
            });
        }
        catch (Exception ex)
        {
            if (!_disposed && expectedGen == _streamGen)
                TryFailoverOrAutoReconnect($"{line.ShortLabel}连接失败：{ex.Message}");
        }
    }

    private void UpdateLiveStatsBadgeIfVisible()
    {
        if (_disposed || LiveStatsBadge.Visibility != Visibility.Visible || _engine == null) return;
        var stats = _engine.GetStats();
        var line = GetActiveStreamLine();
        var lineTag = line != null ? $"{line.ShortLabel}({(line.IsHls ? "HLS" : line.Format.ToUpperInvariant())}) · " : "";
        LiveStatsText.Text = $"LIVE · {lineTag}{stats.VideoWidth}x{stats.VideoHeight} · {stats.HwdecActive} · {stats.EstimatedFps:0.0} fps";
    }

    private void OnEngineStateChanged(PlaybackState st)
    {
        if (_disposed) return;
        var playing = st == PlaybackState.Playing;
        PlayPauseIcon.IsPause = PlaybackStateResolver.ShouldShowPauseIcon(st, _isPaused, _autoReconnectPending);
        PlayPauseIcon.Refresh();

        if (st is PlaybackState.Opening or PlaybackState.Buffering)
        {
            if (!_autoReconnectPending)
            {
                var snap = _engine?.GetBufferingSnapshot() ?? default;
                var (primary, secondary) = PlaybackStateResolver.FormatBufferingLabels(
                    st, snap.BufferingPercent, snap.CacheSpeedBytesPerSec, snap.IsSeeking, isLive: true);
                ShowPlaybackState(primary, showRetry: false, subText: secondary, isMidBuffering: st == PlaybackState.Buffering);
            }
        }
        else if (playing)
        {
            CancelAutoReconnect();
            HidePlaybackState();
            RestartControlsAutoHide();
        }
        else if (st == PlaybackState.Paused)
        {
            if (_isPaused)
            {
                HidePlaybackState();
                SetControlsVisible(true);
            }
            else if (_liveStatus != 0 && !_autoReconnectPending && !_auditMode)
            {
                // 防止 libmpv 在未主动暂停时偶发进入 Paused 导致画面静止停播
                _engine?.Play();
            }
        }

        UpdateLiveStatsBadgeIfVisible();
        _smtc?.UpdatePlaybackState(st);
    }

    private void ShowPlaybackState(string text, bool showRetry, bool showSpinner = false, string? subText = null, bool isMidBuffering = false)
    {
        PlaybackStateOverlay.Background = new SolidColorBrush(Color.FromArgb(isMidBuffering ? (byte)0x52 : (byte)0x9C, 0, 0, 0));
        PlaybackStateOverlay.IsHitTestVisible = showRetry;
        PlaybackStateText.Text = text;
        var hasSub = !string.IsNullOrWhiteSpace(subText);
        PlaybackStateSubText.Text = hasSub ? subText! : "";
        PlaybackStateSubText.Visibility = hasSub ? Visibility.Visible : Visibility.Collapsed;
        var spin = showSpinner || !showRetry;
        LoadingRing.IsActive = spin;
        LoadingRing.Visibility = spin ? Visibility.Visible : Visibility.Collapsed;
        BtnOverlayRetry.Content = showSpinner && showRetry ? "立即重连" : "重新连接";
        BtnOverlayRetry.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        PlaybackStateOverlay.Visibility = Visibility.Visible;
    }

    private void HidePlaybackState()
    {
        LoadingRing.IsActive = false;
        PlaybackStateSubText.Visibility = Visibility.Collapsed;
        PlaybackStateOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- 弹幕列表、自动滚动与 SC 置顶 ----

    private void HookChatScrollViewer()
    {
        if (!_chatScrollEventsHooked)
        {
            _chatScrollEventsHooked = true;
            _chatWheelHandler = OnChatListPointerWheelChanged;
            ChatList.AddHandler(UIElement.PointerWheelChangedEvent, _chatWheelHandler, true);
            ChatList.PreviewKeyDown += OnChatListPreviewKeyDown;
            ChatList.LayoutUpdated += OnChatListLayoutUpdated;
        }

        if (_chatScrollViewer != null) return;
        _chatScrollViewer = FindChild<ScrollViewer>(ChatList);
        if (_chatScrollViewer != null)
        {
            _chatPointerPressedHandler ??= OnChatScrollPointerPressed;
            _chatPointerReleasedHandler ??= OnChatScrollPointerReleased;
            _chatScrollViewer.ViewChanged -= OnChatScrollViewChanged;
            _chatScrollViewer.ViewChanged += OnChatScrollViewChanged;
            _chatScrollViewer.SizeChanged -= OnChatScrollSizeChanged;
            _chatScrollViewer.SizeChanged += OnChatScrollSizeChanged;
            _chatScrollViewer.DirectManipulationStarted -= OnChatDirectManipStarted;
            _chatScrollViewer.DirectManipulationStarted += OnChatDirectManipStarted;
            _chatScrollViewer.DirectManipulationCompleted -= OnChatDirectManipCompleted;
            _chatScrollViewer.DirectManipulationCompleted += OnChatDirectManipCompleted;
            _chatScrollViewer.AddHandler(UIElement.PointerPressedEvent, _chatPointerPressedHandler, true);
            _chatScrollViewer.AddHandler(UIElement.PointerReleasedEvent, _chatPointerReleasedHandler, true);
            _chatScrollViewer.AddHandler(UIElement.PointerCanceledEvent, _chatPointerReleasedHandler, true);
            _chatScrollViewer.AddHandler(UIElement.PointerCaptureLostEvent, _chatPointerReleasedHandler, true);
        }
    }

    private void UnhookChatScrollViewer()
    {
        if (_chatScrollEventsHooked)
        {
            _chatScrollEventsHooked = false;
            if (_chatWheelHandler != null)
                ChatList.RemoveHandler(UIElement.PointerWheelChangedEvent, _chatWheelHandler);
            ChatList.PreviewKeyDown -= OnChatListPreviewKeyDown;
            ChatList.LayoutUpdated -= OnChatListLayoutUpdated;
        }
        if (_chatScrollViewer != null)
        {
            _chatScrollViewer.ViewChanged -= OnChatScrollViewChanged;
            _chatScrollViewer.SizeChanged -= OnChatScrollSizeChanged;
            _chatScrollViewer.DirectManipulationStarted -= OnChatDirectManipStarted;
            _chatScrollViewer.DirectManipulationCompleted -= OnChatDirectManipCompleted;
            if (_chatPointerPressedHandler != null)
                _chatScrollViewer.RemoveHandler(UIElement.PointerPressedEvent, _chatPointerPressedHandler);
            if (_chatPointerReleasedHandler != null)
            {
                _chatScrollViewer.RemoveHandler(UIElement.PointerReleasedEvent, _chatPointerReleasedHandler);
                _chatScrollViewer.RemoveHandler(UIElement.PointerCanceledEvent, _chatPointerReleasedHandler);
                _chatScrollViewer.RemoveHandler(UIElement.PointerCaptureLostEvent, _chatPointerReleasedHandler);
            }
            _chatScrollViewer = null;
        }
    }

    private bool IsChatScrollBarSource(DependencyObject? src, double pointerX)
    {
        if (_chatScrollViewer != null && _chatScrollViewer.ActualWidth > 32 && pointerX >= _chatScrollViewer.ActualWidth - 28)
            return true;
        for (var cur = src; cur != null && !ReferenceEquals(cur, _chatScrollViewer); cur = VisualTreeHelper.GetParent(cur))
            if (cur is ScrollBar or Thumb or RepeatButton) return true;
        return false;
    }

    private void OnChatListPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        HookChatScrollViewer();
        var props = e.GetCurrentPoint(ChatList).Properties;
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (props.IsHorizontalMouseWheel || shiftDown || props.MouseWheelDelta == 0) return;

        var sh = _chatScrollViewer?.ScrollableHeight ?? 0;
        _chatAutoScroll.OnUserWheel(props.MouseWheelDelta, sh, Environment.TickCount64);
    }

    private void OnChatListPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_disposed) return;
        HookChatScrollViewer();
        var sh = _chatScrollViewer?.ScrollableHeight ?? 0;
        if (e.Key is VirtualKey.PageUp or VirtualKey.Up or VirtualKey.Home)
        {
            _chatAutoScroll.OnUserScrollUpKey(sh, Environment.TickCount64);
        }
        else if (e.Key == VirtualKey.End)
        {
            ResumeChatFollowLatest();
        }
    }

    private void OnChatDirectManipStarted(object? sender, object e)
    {
        if (_disposed) return;
        _chatAutoScroll.OnDirectManipulationStarted(Environment.TickCount64);
    }

    private void OnChatDirectManipCompleted(object? sender, object e)
    {
        if (_disposed) return;
        _chatAutoScroll.OnDirectManipulationCompleted(Environment.TickCount64);
    }

    private void OnChatScrollPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _chatScrollViewer == null) return;
        var isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        var pt = e.GetCurrentPoint(_chatScrollViewer).Position;
        if (isTouchOrPen || IsChatScrollBarSource(e.OriginalSource as DependencyObject, pt.X))
            _chatAutoScroll.OnScrollbarPointerState(true, Environment.TickCount64);
    }

    private void OnChatScrollPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        if (_chatAutoScroll.IsUserInteracting)
            _chatAutoScroll.OnScrollbarPointerState(false, Environment.TickCount64);
    }

    private void OnChatScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || _chatScrollViewer == null) return;
        if (_chatAutoScroll.ShouldSnapOnLayout(_chatScrollViewer.VerticalOffset, _chatScrollViewer.ScrollableHeight, Environment.TickCount64))
            ScheduleScrollChatToBottom();
    }

    private void OnChatListLayoutUpdated(object? sender, object e)
    {
        if (_disposed || _chatScrollViewer == null || ChatList.ActualHeight <= 10 || _chats.Count == 0) return;
        if (_chatAutoScroll.ShouldSnapOnLayout(_chatScrollViewer.VerticalOffset, _chatScrollViewer.ScrollableHeight, Environment.TickCount64))
            ScheduleScrollChatToBottom();
    }

    private void OnChatScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_disposed || _chatScrollViewer == null) return;
        var wasFollowing = _chatAutoScroll.FollowLatest;
        var shouldSnap = _chatAutoScroll.OnViewChanged(
            _chatScrollViewer.VerticalOffset,
            _chatScrollViewer.ScrollableHeight,
            Environment.TickCount64);

        if (_chatAutoScroll.FollowLatest)
        {
            if (BtnLatestChat.Visibility == Visibility.Visible)
                BtnLatestChat.Visibility = Visibility.Collapsed;
            if (!wasFollowing && _chats.Count > 240)
            {
                while (_chats.Count > 240) _chats.RemoveAt(0);
            }
            if (shouldSnap)
                ScheduleScrollChatToBottom();
        }
    }

    private void RecordSelfEcho(string key)
    {
        var now = Environment.TickCount64;
        while (_recentSelfEchoes.Count > 0 && now - _recentSelfEchoes.Peek().Tick > 6000)
            _recentSelfEchoes.Dequeue();
        _recentSelfEchoes.Enqueue((key, now));
    }

    private bool ConsumeMatchingSelfEcho(LiveChatEntry entry)
    {
        if (entry.IsSelf || _recentSelfEchoes.Count == 0) return false;
        var myUid = long.TryParse(CoreSvc.Session.Current.DedeUserID, out var u) ? u : 0;
        if (myUid <= 0 || entry.UserId != myUid) return false;

        var now = Environment.TickCount64;
        while (_recentSelfEchoes.Count > 0 && now - _recentSelfEchoes.Peek().Tick > 6000)
            _recentSelfEchoes.Dequeue();

        var key = !string.IsNullOrWhiteSpace(entry.EmoticonUnique) ? entry.EmoticonUnique : entry.Text.Trim();
        if (string.IsNullOrEmpty(key)) return false;

        var list = _recentSelfEchoes.ToList();
        var idx = list.FindIndex(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        if (idx < 0) return false;
        list.RemoveAt(idx);
        _recentSelfEchoes.Clear();
        foreach (var item in list) _recentSelfEchoes.Enqueue(item);
        return true;
    }

    private void AppendChat(LiveChatEntry entry, bool emitOverlay)
    {
        if (ConsumeMatchingSelfEcho(entry)) return;

        _chats.Add(entry);
        // 跟随最新时限制 240 条控制内存；用户上翻看历史时放宽到 500 条避免正在读的消息被顶掉
        var maxKeep = _chatAutoScroll.FollowLatest ? 240 : 500;
        while (_chats.Count > maxKeep) _chats.RemoveAt(0);

        if (emitOverlay && _dmEnabled)
        {
            if (!string.IsNullOrEmpty(entry.Text) && entry.Text.Contains('['))
                CoreSvc.Api.PopulateLiveKnownEmotes(entry);

            DanmakuEmoteInfo? sticker = entry.IsSticker
                ? new DanmakuEmoteInfo(entry.EmoticonUrl, entry.EmoticonWidth, entry.EmoticonHeight, IsSticker: true)
                : null;

            Dictionary<string, DanmakuEmoteInfo>? inlineEmotes = null;
            if (sticker == null && entry.Emotes is { Count: > 0 })
            {
                foreach (var kv in entry.Emotes)
                {
                    if (string.IsNullOrWhiteSpace(kv.Value.PreferredUrl)) continue;
                    inlineEmotes ??= new Dictionary<string, DanmakuEmoteInfo>(entry.Emotes.Count, StringComparer.Ordinal);
                    inlineEmotes[kv.Key] = new DanmakuEmoteInfo(kv.Value.PreferredUrl, kv.Value.Size, kv.Value.Size, IsSticker: false);
                }
            }

            if (sticker != null || !string.IsNullOrWhiteSpace(entry.Text))
            {
                _engine?.Danmaku.EmitComment(
                    entry.Text ?? "",
                    entry.Color,
                    mode: entry.Mode is 1 or 4 or 5 ? entry.Mode : 1,
                    isSelf: entry.IsSelf,
                    sticker: sticker,
                    emotes: inlineEmotes);
            }
        }

        var (shouldScroll, unread) = _chatAutoScroll.OnMessageAppended();
        if (shouldScroll)
        {
            ScheduleScrollChatToBottom();
        }
        else
        {
            BtnLatestChat.Content = $"{Math.Min(unread, 999)} 条新弹幕 · 回到最新";
            BtnLatestChat.Visibility = Visibility.Visible;
        }
    }

    private void ScheduleScrollChatToBottom()
    {
        if (_disposed || _chats.Count == 0 || _chatScrollScheduled) return;
        HookChatScrollViewer();
        if (_chatScrollViewer != null)
        {
            var target = _chatScrollViewer.ScrollableHeight;
            var now = Environment.TickCount64;
            if (Math.Abs(target - _lastSnapAttemptTarget) < 0.5 && now - _lastSnapAttemptTick < 120)
                return;
        }

        _chatScrollScheduled = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _chatScrollScheduled = false;
            if (_disposed || _chats.Count == 0 || !_chatAutoScroll.FollowLatest || _chatAutoScroll.IsUserInteracting)
                return;
            HookChatScrollViewer();
            try
            {
                if (_chatScrollViewer != null)
                {
                    var target = _chatScrollViewer.ScrollableHeight;
                    _lastSnapAttemptTarget = target;
                    _lastSnapAttemptTick = Environment.TickCount64;
                    if (target - _chatScrollViewer.VerticalOffset > LiveChatAutoScrollController.SnapThreshold)
                        _chatScrollViewer.ChangeView(null, target, null, disableAnimation: true);
                }
                else
                {
                    ChatList.ScrollIntoView(_chats[^1]);
                }
            }
            catch { }
        });
    }

    private void ResumeChatFollowLatest()
    {
        _chatAutoScroll.ResumeFollowLatest();
        BtnLatestChat.Visibility = Visibility.Collapsed;
        while (_chats.Count > 240) _chats.RemoveAt(0);
        _lastSnapAttemptTarget = -1;
        ScheduleScrollChatToBottom();
    }

    private void OnLatestChatClick(object sender, RoutedEventArgs e) => ResumeChatFollowLatest();

    private void OnClearChatClick(object sender, RoutedEventArgs e)
    {
        _chats.Clear();
        _chatAutoScroll.Reset();
        _lastSnapAttemptTarget = -1;
        BtnLatestChat.Visibility = Visibility.Collapsed;
        _engine?.Danmaku.ClearAll();
    }

    private void AddOrUpdateSuperChat(LiveChatEntry sc)
    {
        if (sc.IsExpired && !_auditMode) return;
        _superChats.RemoveAll(x => !string.IsNullOrEmpty(sc.Id) && x.Id == sc.Id);
        _superChats.Insert(0, sc);
        if (_superChats.Count > 12) _superChats.RemoveAt(_superChats.Count - 1);
        RenderSuperChats();
    }

    private void RefreshSuperChatClocks()
    {
        if (_superChats.Count == 0) return;
        var removed = _superChats.RemoveAll(sc => sc.IsExpired);
        if (removed > 0 || _scRemainingLabels.Count != _superChats.Count)
        {
            RenderSuperChats();
            return;
        }
        // 原地更新倒计时文本，不再每秒销毁重建整棵 SC 视觉树
        for (var i = 0; i < _superChats.Count; i++)
            _scRemainingLabels[i].Text = _superChats[i].RemainingText;
    }

    private void RenderSuperChats()
    {
        SuperChatStack.Children.Clear();
        _scRemainingLabels.Clear();
        if (_superChats.Count == 0)
        {
            SuperChatSection.Visibility = Visibility.Collapsed;
            return;
        }
        SuperChatSection.Visibility = Visibility.Visible;
        var cardBg = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush;
        var primary = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        var accent = Application.Current.Resources["BiliAccentBrush"] as Brush;
        var onAccent = Application.Current.Resources["BiliTextOnAccentBrush"] as Brush;
        var tertiary = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;

        foreach (var sc in _superChats)
        {
            var card = new Border
            {
                Padding = new Thickness(9, 7, 9, 7),
                CornerRadius = new CornerRadius(8),
                Background = cardBg,
                BorderBrush = accent,
                BorderThickness = new Thickness(1)
            };
            var stack = new StackPanel { Spacing = 3 };
            var head = new Grid();
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new Border
            {
                Padding = new Thickness(6, 1, 6, 1),
                CornerRadius = new CornerRadius(4),
                Background = accent,
                Child = new TextBlock { Text = sc.PriceText, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = onAccent }
            });
            left.Children.Add(new TextBlock
            {
                Text = sc.User,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = primary,
                VerticalAlignment = VerticalAlignment.Center
            });
            head.Children.Add(left);
            var remTb = new TextBlock
            {
                Text = sc.RemainingText,
                FontSize = 10.5,
                Foreground = tertiary,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            _scRemainingLabels.Add(remTb);
            head.Children.Add(remTb);
            stack.Children.Add(head);
            stack.Children.Add(new TextBlock
            {
                Text = sc.Text,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = primary
            });
            card.Child = stack;
            SuperChatStack.Children.Add(card);
        }
    }

    // ---- 控制栏、弹层与顶部动作 ----

    private void SetControlsVisible(bool visible)
    {
        _controlsVisible = visible;
        LiveControls.Opacity = visible ? 1.0 : 0.0;
        LiveControls.IsHitTestVisible = visible;
    }

    private void RestartControlsAutoHide()
    {
        if (_isPaused || _pointerOverControls || _flyoutOpen || _auditMode) return;
        _controlsAutoHideTimer.Stop();
        _controlsAutoHideTimer.Start();
    }

    private void OnControlsPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _pointerOverControls = true;
        _controlsAutoHideTimer.Stop();
        SetControlsVisible(true);
    }

    private void OnControlsPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _pointerOverControls = false;
        RestartControlsAutoHide();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePause();

    private void TogglePause()
    {
        if (_engine == null) return;
        if (_isPaused || _engine.State is PlaybackState.Ended or PlaybackState.Error or PlaybackState.Idle)
        {
            _isPaused = false;
            CancelAutoReconnect();
            _streamWatchdog.ResetAll();
            LiveBarStatusText.Text = "";
            PlayPauseIcon.IsPause = true;
            PlayPauseIcon.Refresh();
            _ = OpenLiveStreamAsync(_qn);
        }
        else
        {
            _isPaused = true;
            CancelAutoReconnect();
            _streamWatchdog.ResetCountersForNewStream();
            _engine.Pause();
            PlayPauseIcon.IsPause = false;
            PlayPauseIcon.Refresh();
            LiveBarStatusText.Text = "· 画面已暂停，继续播放将回到实时画面";
            SetControlsVisible(true);
            _controlsAutoHideTimer.Stop();
        }
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        _isPaused = false;
        CancelAutoReconnect();
        _streamWatchdog.ResetAll();
        StartDanmakuClient();
        _ = OpenLiveStreamAsync(_qn);
        ShowOsd("正在回到实时画面…", "\uE72C");
    }

    private void OnVolumeBtnClick(object sender, RoutedEventArgs e)
    {
        var sp = new StackPanel { Spacing = 8, Width = 210 };
        var curVol = _engine?.Volume ?? CoreSvc.Settings.PlayerVolume;
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = curVol, Header = $"音量 {curVol}%" };
        var volumeDirty = false;
        slider.ValueChanged += (_, args) =>
        {
            var v = (int)args.NewValue;
            slider.Header = $"音量 {v}%";
            _engine?.SetVolume(v);
            if (v > 0 && _engine?.IsMuted == true) _engine.SetMuted(false);
            CoreSvc.Settings.PlayerVolume = v;
            volumeDirty = true;
            UpdateVolumeIconVisual();
        };
        var muteBtn = new Button
        {
            Content = (_engine?.IsMuted ?? false) ? "取消静音" : "静音",
            Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        muteBtn.Click += (_, _) =>
        {
            if (_engine == null) return;
            _engine.SetMuted(!_engine.IsMuted);
            muteBtn.Content = _engine.IsMuted ? "取消静音" : "静音";
            UpdateVolumeIconVisual();
        };
        sp.Children.Add(slider);
        sp.Children.Add(muteBtn);

        var flyout = new Flyout { Content = sp };
        flyout.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        flyout.Closed += (_, _) =>
        {
            if (volumeDirty) CoreSvc.Settings.Save();
            _flyoutOpen = false;
            RestartControlsAutoHide();
        };
        flyout.ShowAt(BtnVolume);
    }

    private void UpdateVolumeIconVisual()
    {
        var muted = (_engine?.IsMuted ?? false) || (_engine?.Volume ?? CoreSvc.Settings.PlayerVolume) == 0;
        VolumeIcon.Text = muted ? "\uE74F" : "\uE767";
        VolumeSkinGlyph.IsMuted = muted;
    }

    private void OnQualityClick(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var list = _qualityOptions.Count > 0
            ? _qualityOptions
            : new List<(int, string)> { (10000, "原画"), (400, "蓝光"), (250, "超清"), (150, "高清"), (80, "流畅") };
        foreach (var (qn, label) in list)
        {
            var q = qn;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = q == _qn };
            mi.Click += (_, _) =>
            {
                QualityText.Text = lbl;
                _ = OpenLiveStreamAsync(q);
                ShowOsd($"已切换画质：{lbl}", "\uE7F4");
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(BuildLineSubMenu());
        menu.Items.Add(BuildEnhancementSubMenu());
        menu.Items.Add(BuildHdrColorSubMenu());
        menu.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        menu.Closed += (_, _) => { _flyoutOpen = false; RestartControlsAutoHide(); };
        menu.ShowAt(BtnQuality);
    }

    private void OnLineClick(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        PopulateLineMenuItems(menu.Items);
        menu.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        menu.Closed += (_, _) => { _flyoutOpen = false; RestartControlsAutoHide(); };
        menu.ShowAt(BtnLine);
    }

    private MenuFlyoutSubItem BuildLineSubMenu()
    {
        var active = GetActiveStreamLine();
        var sub = new MenuFlyoutSubItem { Text = active != null ? $"直播线路（{active.ShortLabel}）" : "直播线路" };
        PopulateLineMenuItems(sub.Items);
        return sub;
    }

    private void PopulateLineMenuItems(IList<MenuFlyoutItemBase> items)
    {
        if (_streamLines.Count == 0)
        {
            var emptyItem = new MenuFlyoutItem { Text = "暂无可用线路（点击下方刷新）", IsEnabled = false };
            items.Add(emptyItem);
        }
        else
        {
            for (var i = 0; i < _streamLines.Count; i++)
            {
                var idx = i;
                var line = _streamLines[i];
                var mi = new ToggleMenuFlyoutItem
                {
                    Text = line.DisplayLabel,
                    IsChecked = idx == _activeLineIndex
                };
                mi.Click += (_, _) => _ = SwitchToLineAsync(idx);
                items.Add(mi);
            }
        }

        items.Add(new MenuFlyoutSeparator());
        var refreshItem = new MenuFlyoutItem
        {
            Text = "刷新线路列表并重新连接",
            Icon = new FontIcon { Glyph = "\uE72C" }
        };
        refreshItem.Click += (_, _) =>
        {
            _isPaused = false;
            CancelAutoReconnect();
            _streamWatchdog.ResetAll();
            _ = OpenLiveStreamAsync(_qn);
            ShowOsd("正在刷新直播线路…", "\uE72C");
        };
        items.Add(refreshItem);
    }

    private MenuFlyoutSubItem BuildEnhancementSubMenu()
    {
        var s = CoreSvc.Settings;
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        var curMode = SettingsStore.NormalizeVideoEnhancementMode(s.VideoEnhancementMode);
        var sub = new MenuFlyoutSubItem { Text = $"超分与画质增强（{(active ? "已开" : "已关")}）" };

        var offItem = new ToggleMenuFlyoutItem { Text = "关闭画质增强", IsChecked = !active };
        offItem.Click += (_, _) =>
        {
            s.UpdateVideoEnhancement(active: false);
            ApplyEnhancementFromSettings();
            ShowOsd("画质增强已关闭", "\uE790");
        };
        sub.Items.Add(offItem);

        (string tag, string label)[] modes =
        [
            ("显卡硬件VSR", "显卡硬件 AI 超分（自动 RTX / Intel VSR）"),
            ("NVIDIA_VSR", "NVIDIA RTX Video Super Resolution"),
            ("INTEL_VSR", "Intel Video Super Resolution"),
            ("自动厂商增强", "EWA 超分 + CAS 锐化 + 去色带"),
            ("视频处理器缩放", "Spline36 超分 + CAS 锐化"),
            ("仅EWA超分", "仅 EWA 纯超分（不叠锐化）"),
            ("仅Spline36超分", "仅 Spline36 纯缩放")
        ];
        foreach (var (tag, label) in modes)
        {
            var t = tag;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = active && curMode == t };
            mi.Click += (_, _) =>
            {
                s.UpdateVideoEnhancement(experimental: true, active: true, mode: t);
                ApplyEnhancementFromSettings();
                ShowOsd($"画质增强：{lbl}", "\uE790");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildHdrColorSubMenu()
    {
        var s = CoreSvc.Settings;
        var curHdr = SettingsStore.NormalizeHdrOutputMode(s.HdrOutputMode);
        var sub = new MenuFlyoutSubItem { Text = $"HDR 与色彩（{curHdr switch { "Passthrough" => "直通", "ToneMap" => "映射", _ => "自动" }}）" };
        foreach (var (mode, label) in new[] { ("Auto", "自动适配显示器 HDR"), ("Passthrough", "HDR 原生直通（16-bit scRGB）"), ("ToneMap", "HDR → SDR 色调映射") })
        {
            var m = mode;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = curHdr == m };
            mi.Click += (_, _) =>
            {
                s.UpdateColorSettings(hdrOutputMode: m);
                ShowOsd($"HDR：{lbl}", "\uE790");
            };
            sub.Items.Add(mi);
        }
        sub.Items.Add(new MenuFlyoutSeparator());
        var iccAuto = new ToggleMenuFlyoutItem
        {
            Text = "启用显示器系统 ICC 校色",
            IsChecked = SettingsStore.NormalizeIccProfileMode(s.IccProfileMode) == "Auto"
        };
        iccAuto.Click += (_, _) =>
        {
            var next = SettingsStore.NormalizeIccProfileMode(s.IccProfileMode) == "Auto" ? "Off" : "Auto";
            s.UpdateColorSettings(iccMode: next);
            ShowOsd(next == "Auto" ? "已启用显示器 ICC 校色" : "已关闭 ICC 校色", "\uE790");
        };
        sub.Items.Add(iccAuto);
        return sub;
    }

    private MenuFlyoutSubItem BuildAudioOutputSubMenu()
    {
        var s = CoreSvc.Settings;
        var cur = SettingsStore.NormalizeAudioOutputMode(s.AudioOutputMode);
        var sub = new MenuFlyoutSubItem { Text = "音频与空间音效" };
        foreach (var (mode, label) in new[]
        {
            ("Auto", "自动（推荐）"),
            ("Multichannel51", "多声道 5.1 PCM 直出（适配空间音效）"),
            ("SpdifBitstream", "HDMI 源码直通（WASAPI 独占）")
        })
        {
            var m = mode;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = cur == m };
            mi.Click += (_, _) =>
            {
                s.UpdateAudioOutputSettings(mode: m);
                ShowOsd($"音频输出：{lbl}", "\uE767");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private void OnVideoEnhancementSettingChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_disposed) ApplyEnhancementFromSettings();
    });

    private void OnColorSettingsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_disposed) _engine?.ApplyColorAndHdrSettings(CoreSvc.Settings);
    });

    private void OnAudioSettingsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_disposed) _engine?.ApplyAudioOutputSettings(CoreSvc.Settings);
    });

    private void ApplyEnhancementFromSettings()
    {
        var s = CoreSvc.Settings;
        _engine?.ApplyEnhancementSettings(
            s.ExperimentalVideoEnhancement,
            s.VideoEnhancementActive,
            s.VideoEnhancementMode,
            s.VideoScalerAlgorithm,
            s.VideoCasSharpen,
            s.VideoDeband,
            s.HardwareVsrScale);
        UpdateEnhancementButtonVisual();
    }

    private void OnPinTopClick(object sender, RoutedEventArgs e)
    {
        _isPinnedTop = !_isPinnedTop;
        if (AppWindow?.Presenter is OverlappedPresenter op)
            op.IsAlwaysOnTop = _isPinnedTop;
        PinTopGlyph.Foreground = _isPinnedTop
            ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush)
            : (Application.Current.Resources["BiliTextPrimaryBrush"] as Brush);
        ToolTipService.SetToolTip(BtnPinTop, _isPinnedTop ? "取消窗口置顶" : "窗口置顶");
        ShowOsd(_isPinnedTop ? "已置顶直播窗口" : "已取消窗口置顶", "\uE718");
    }

    private void OnEnhancementToggleClick(object sender, RoutedEventArgs e)
    {
        var s = CoreSvc.Settings;
        if (!s.ExperimentalVideoEnhancement)
            s.UpdateVideoEnhancement(experimental: true, active: true);
        else
            s.UpdateVideoEnhancement(active: !s.VideoEnhancementActive);
        ApplyEnhancementFromSettings();
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        ShowOsd(active ? $"画质增强已开启（{_engine?.EnhancementSummary ?? "GPU 超分锐化"}）" : "画质增强已关闭", "\uE790");
    }

    private void UpdateEnhancementButtonVisual()
    {
        if (BtnEnhancement == null || EnhancementBtnText == null) return;
        var s = CoreSvc.Settings;
        var showBtn = s.ExperimentalVideoEnhancement || (_engine?.IsEnhancementActive ?? false);
        BtnEnhancement.Visibility = showBtn ? Visibility.Visible : Visibility.Collapsed;
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        EnhancementBtnText.Text = active ? "增强·开" : "增强";
        EnhancementBtnText.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        EnhancementBtnText.Foreground = active
            ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush ?? new SolidColorBrush(Microsoft.UI.Colors.DeepPink))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        ToolTipService.SetToolTip(BtnEnhancement, _engine?.EnhancementSummary ?? (active ? "视频画质增强：已开启" : "视频画质增强：已关闭"));
    }

    private void OnToggleDanmakuClick(object sender, RoutedEventArgs e)
    {
        _dmEnabled = !_dmEnabled;
        CoreSvc.Settings.DanmakuEnabled = _dmEnabled;
        CoreSvc.Settings.Save();
        _engine?.Danmaku.SetEnabled(_dmEnabled);
        UpdateDanmakuIconVisual();
        ShowOsd(_dmEnabled ? "画面弹幕已开启" : "画面弹幕已关闭", "\uE90A");
    }

    private void UpdateDanmakuIconVisual()
    {
        DmSlashLine.Visibility = _dmEnabled ? Visibility.Collapsed : Visibility.Visible;
        DmIconPath.Fill = Application.Current.Resources[_dmEnabled ? "BiliAccentBrush" : "BiliTextTertiaryBrush"] as Brush;
    }

    private void OnDanmakuSettingsClick(object sender, RoutedEventArgs e)
    {
        var s = CoreSvc.Settings;
        var sp = new StackPanel { Spacing = 10, Width = 290 };
        sp.Children.Add(new TextBlock { Text = "直播弹幕设置", FontSize = 14, FontWeight = FontWeights.Bold });

        var dmDirty = false;
        void ApplyLiveDm(bool saveNow = false)
        {
            dmDirty = true;
            if (saveNow) { CoreSvc.Settings.Save(); dmDirty = false; }
            _engine?.Danmaku.ApplySettings(CoreSvc.Settings);
        }

        var op = new Slider { Header = $"不透明度 ({s.DanmakuOpacityPercent}%)", Minimum = 20, Maximum = 100, Value = s.DanmakuOpacityPercent };
        op.ValueChanged += (_, a) => { s.DanmakuOpacityPercent = (int)a.NewValue; op.Header = $"不透明度 ({s.DanmakuOpacityPercent}%)"; ApplyLiveDm(); };

        var area = new Slider { Header = $"显示区域 ({s.DanmakuAreaPercent}%)", Minimum = 25, Maximum = 100, Value = s.DanmakuAreaPercent };
        area.ValueChanged += (_, a) => { s.DanmakuAreaPercent = (int)a.NewValue; area.Header = $"显示区域 ({s.DanmakuAreaPercent}%)"; ApplyLiveDm(); };

        var font = new Slider { Header = $"字号缩放 ({s.DanmakuFontScalePercent}%)", Minimum = 50, Maximum = 200, Value = s.DanmakuFontScalePercent };
        font.ValueChanged += (_, a) => { s.DanmakuFontScalePercent = (int)a.NewValue; font.Header = $"字号缩放 ({s.DanmakuFontScalePercent}%)"; ApplyLiveDm(); };

        var spd = new Slider { Header = $"滚动速度 ({s.DanmakuSpeedLevel})", Minimum = 0, Maximum = 4, StepFrequency = 1, Value = s.DanmakuSpeedLevel };
        spd.ValueChanged += (_, a) => { s.DanmakuSpeedLevel = (int)a.NewValue; spd.Header = $"滚动速度 ({s.DanmakuSpeedLevel})"; ApplyLiveDm(); };

        var outline = new ToggleSwitch { Header = "深色描边", IsOn = s.DanmakuOutline };
        outline.Toggled += (_, _) => { s.DanmakuOutline = outline.IsOn; ApplyLiveDm(saveNow: true); };

        var kwBox = new TextBox { Header = "屏蔽关键词（逗号或换行分隔）", Text = s.DanmakuBlockKeywords, PlaceholderText = "剧透, 刷屏" };
        kwBox.LostFocus += (_, _) => { s.DanmakuBlockKeywords = kwBox.Text; ApplyLiveDm(saveNow: true); };

        sp.Children.Add(op);
        sp.Children.Add(area);
        sp.Children.Add(font);
        sp.Children.Add(spd);
        sp.Children.Add(outline);
        sp.Children.Add(kwBox);

        var flyout = new Flyout { Content = sp };
        flyout.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        flyout.Closed += (_, _) =>
        {
            if (dmDirty) CoreSvc.Settings.Save();
            _flyoutOpen = false;
            RestartControlsAutoHide();
        };
        flyout.ShowAt(BtnDanmakuSettings);
    }

    private void OnChatToggleClick(object sender, RoutedEventArgs e)
    {
        if (_isFillWindow)
        {
            ToggleFillWindow();
            return;
        }
        _chatVisible = !_chatVisible;
        ApplyResponsiveChatLayout();
    }

    private void OnFillWindowClick(object sender, RoutedEventArgs e) => ToggleFillWindow();

    private void ToggleFillWindow()
    {
        if (_isFullscreen) return;
        _isFillWindow = !_isFillWindow;
        FillWindowGlyph.Text = _isFillWindow ? "\uE73F" : "\uE9A6";
        ToolTipService.SetToolTip(BtnFillWindow, _isFillWindow ? "还原（展开右侧弹幕栏）" : "铺满窗口（收起右侧弹幕栏）");
        ApplyResponsiveChatLayout();
    }

    private void ApplyResponsiveChatLayout()
    {
        var showChat = !_isFullscreen && !_isPip && !_isFillWindow && _chatVisible;
        var w = RootGrid.ActualWidth > 100 ? RootGrid.ActualWidth : 1280;
        var stacked = !_isFullscreen && !_isPip && w < 820;

        if (stacked)
        {
            ChatCol.Width = new GridLength(0);
            var stageH = Math.Clamp(w * 9.0 / 16.0, 220, Math.Max(260, (RootGrid.ActualHeight - 130) * 0.48));
            VideoRow.Height = new GridLength(stageH);
            ChatRow.Height = showChat ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Grid.SetRow(StageHost, 0);
            Grid.SetColumn(StageHost, 0);
            Grid.SetColumnSpan(StageHost, 2);
            Grid.SetRow(ChatPanel, 1);
            Grid.SetColumn(ChatPanel, 0);
            Grid.SetColumnSpan(ChatPanel, 2);
            ChatPanel.BorderThickness = new Thickness(0, 1, 0, 0);
            ChatPanel.Visibility = showChat ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        VideoRow.Height = new GridLength(1, GridUnitType.Star);
        ChatRow.Height = new GridLength(0);
        Grid.SetRow(StageHost, 0);
        Grid.SetColumn(StageHost, 0);
        Grid.SetColumnSpan(StageHost, 1);
        Grid.SetRow(ChatPanel, 0);
        Grid.SetColumn(ChatPanel, 1);
        Grid.SetColumnSpan(ChatPanel, 1);
        ChatPanel.BorderThickness = new Thickness(1, 0, 0, 0);
        ChatPanel.Visibility = showChat ? Visibility.Visible : Visibility.Collapsed;
        ChatCol.Width = new GridLength(showChat ? (w < 1100 ? 310 : 360) : 0);
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    private void SetFullscreen(bool full)
    {
        if (AppWindow == null) return;
        if (full && _isPip) _isPip = false;
        _isFullscreen = full;
        AppWindow.SetPresenter(full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        if (!full && AppWindow.Presenter is OverlappedPresenter op)
            op.IsAlwaysOnTop = _isPinnedTop;
        ApplyChromeAndPipLayout();
    }

    private void SetPip(bool pip)
    {
        if (AppWindow == null) return;
        if (pip && _isFullscreen) _isFullscreen = false;
        _isPip = pip;
        AppWindow.SetPresenter(pip ? AppWindowPresenterKind.CompactOverlay : AppWindowPresenterKind.Overlapped);
        if (pip)
        {
            var dpi = Math.Clamp(WindowChromeHelper.GetDpiScale(this), 0.75, 4.0);
            AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(464 * dpi), (int)Math.Round(261 * dpi)));
        }
        else if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.IsAlwaysOnTop = _isPinnedTop;
        }
        ApplyChromeAndPipLayout();
    }

    private void ApplyChromeAndPipLayout()
    {
        var hideChrome = _isFullscreen || _isPip;
        ChromeRow.Height = hideChrome ? new GridLength(0) : new GridLength(44);
        HeaderRow.Height = hideChrome ? new GridLength(0) : GridLength.Auto;
        TitleBar.Visibility = hideChrome ? Visibility.Collapsed : Visibility.Visible;
        RoomHeader.Visibility = hideChrome ? Visibility.Collapsed : Visibility.Visible;
        FullscreenIcon.Text = _isFullscreen ? "\uE73F" : "\uE92D";
        ApplyResponsiveChatLayout();
        UpdateDragRects();
        RestartControlsAutoHide();
    }

    private async void OnFollowClick(object sender, RoutedEventArgs e)
    {
        if (_disposed || _followingBusy || _anchorUid <= 0) return;
        if (!CoreSvc.Session.HasLogin)
        {
            ShowOsd("请先登录后再关注主播", "\uE77B");
            return;
        }
        _followingBusy = true;
        BtnFollow.IsEnabled = false;
        var next = !_followed;
        try
        {
            var res = await CoreSvc.Api.FollowUpAsync(_anchorUid, next);
            if (_disposed) return;
            if (res.ok)
            {
                _followed = next;
                UpdateFollowButtonVisual();
                UserStateBus.Instance.PublishFollow(_anchorUid, next);
                ShowOsd(next ? $"已关注 {_anchorName}" : $"已取消关注 {_anchorName}", "\uE8FB");
            }
            else
            {
                ShowOsd(res.err ?? "关注操作失败", "\uE783");
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowOsd("关注操作失败", "\uE783");
        }
        finally
        {
            _followingBusy = false;
            if (!_disposed) BtnFollow.IsEnabled = true;
        }
    }

    private void UpdateFollowButtonVisual()
    {
        BtnFollow.Content = _followed ? "已关注" : "+ 关注";
        BtnFollow.Style = Application.Current.Resources[_followed ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style;
    }

    private void OnAnchorProfileClick(object sender, RoutedEventArgs e) => OpenAnchorSpace();
    private void OnAnchorAvatarTapped(object sender, TappedRoutedEventArgs e) => OpenAnchorSpace();

    private void OpenAnchorSpace()
    {
        if (_anchorUid > 0) AppShell.OpenUserSpace(_anchorUid, _anchorName);
    }

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        if (_roomId <= 0) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = $"https://live.bilibili.com/{_roomId}",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void UpdateChatStyleButtonVisual()
    {
        if (ChatStyleColorDot == null || ChatStyleModeText == null) return;
        ChatStyleColorDot.Background = new SolidColorBrush(DanmakuComposerHelper.RgbToColor(_dmColor));
        ChatStyleModeText.Text = DanmakuComposerHelper.ModeShortLabel(_dmMode);
    }

    private void UpdateChatCharCounter()
    {
        if (ChatCharCountText == null || ChatInput == null) return;
        var len = (ChatInput.Text ?? "").Length;
        ChatCharCountText.Text = $"{len}/{_maxChatLength}";
        ChatCharCountText.Foreground = len > _maxChatLength
            ? (Application.Current.Resources["BiliDangerTextBrush"] as Brush)
            : len >= Math.Max(1, _maxChatLength - 4)
                ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush)
                : (Application.Current.Resources["BiliTextTertiaryBrush"] as Brush);
    }

    private void OnChatInputTextChanged(object sender, TextChangedEventArgs e) => UpdateChatCharCounter();

    private void OnChatStyleClick(object sender, RoutedEventArgs e)
    {
        var content = DanmakuComposerHelper.BuildStyleFlyoutContent(
            _dmColor,
            _dmMode,
            _dmFontSize,
            (color, mode, size) =>
            {
                _dmColor = color;
                _dmMode = mode;
                _dmFontSize = size;
                CoreSvc.Settings.UpdateDanmakuSendStyle(color: color, mode: mode, fontSize: size);
                UpdateChatStyleButtonVisual();
            });
        _chatStyleFlyout ??= new Flyout();
        _chatStyleFlyout.Content = content;
        _chatStyleFlyout.ShowAt(BtnChatStyle);
    }

    private void OnChatEmoteClick(object sender, RoutedEventArgs e)
    {
        if (_chatEmotePicker == null)
        {
            _chatEmotePicker = new LiveEmotePickerControl();
            _chatEmotePicker.InlineEmoteSelected += item =>
            {
                var current = ChatInput.Text ?? "";
                var start = Math.Clamp(ChatInput.SelectionStart, 0, current.Length);
                var selLen = Math.Clamp(ChatInput.SelectionLength, 0, current.Length - start);
                var insertText = item.Emoji;
                var next = current.Remove(start, selLen).Insert(start, insertText);
                if (ChatInput.MaxLength > 0 && next.Length > ChatInput.MaxLength)
                {
                    ChatErrorText.Text = $"已达本房间弹幕字数上限（{_maxChatLength} 字）";
                    ChatErrorText.Visibility = Visibility.Visible;
                    return;
                }
                ChatErrorText.Visibility = Visibility.Collapsed;
                ChatInput.Text = next;
                ChatInput.SelectionStart = Math.Min(next.Length, start + insertText.Length);
                _chatEmoteFlyout?.Hide();
                ChatInput.Focus(FocusState.Programmatic);
            };
            _chatEmotePicker.StickerEmoteSelected += item =>
            {
                _chatEmoteFlyout?.Hide();
                _ = SendLiveStickerAsync(item);
            };
            _chatEmoteFlyout = new Flyout { Content = _chatEmotePicker };
        }
        _chatEmoteFlyout!.ShowAt(BtnChatEmote);
        _ = _chatEmotePicker.EnsureLoadedAsync(_roomId);
    }

    private void OnChatItemReplyRequested(LiveChatItemControl sender, LiveChatEntry entry)
    {
        if (_disposed || sender.XamlRoot != RootGrid.XamlRoot) return;
        SetChatReplyTarget(entry.UserId, entry.User);
    }

    private void OnChatItemBlockKeywordRequested(LiveChatItemControl sender, string text)
    {
        if (_disposed || sender.XamlRoot != RootGrid.XamlRoot || string.IsNullOrWhiteSpace(text)) return;
        var kw = text.Trim();
        var cur = CoreSvc.Settings.DanmakuBlockKeywords ?? "";
        var list = cur.Split(new[] { '\r', '\n', ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (!list.Any(x => string.Equals(x, kw, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(kw);
            CoreSvc.Settings.DanmakuBlockKeywords = string.Join("\n", list);
            CoreSvc.Settings.Save();
            _engine?.Danmaku.ApplySettings(CoreSvc.Settings);
        }
        ShowOsd($"已屏蔽弹幕词：{kw}", "\uE72E");
    }

    private void SetChatReplyTarget(long mid, string userName)
    {
        if (mid <= 0 || string.IsNullOrWhiteSpace(userName)) return;
        _replyMid = mid;
        _replyUserName = userName;
        ChatReplyTargetText.Text = $"回复 @{userName}";
        ChatReplyHintBar.Visibility = Visibility.Visible;
        ChatInput.PlaceholderText = $"回复 @{userName}…";
        ChatInput.Focus(FocusState.Programmatic);
    }

    private void ClearChatReplyTarget()
    {
        _replyMid = 0;
        _replyUserName = "";
        ChatReplyHintBar.Visibility = Visibility.Collapsed;
        ChatReplyTargetText.Text = "";
        ChatInput.PlaceholderText = "发一条友善的直播弹幕…";
    }

    private void OnChatReplyCancelClick(object sender, RoutedEventArgs e)
    {
        ClearChatReplyTarget();
        ChatInput.Focus(FocusState.Programmatic);
    }

    private void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = SendChatAsync(); }
    }

    private void OnSendChatClick(object sender, RoutedEventArgs e) => _ = SendChatAsync();

    private async Task SendLiveStickerAsync(LiveEmoteItem sticker)
    {
        if (_disposed || _sendingChat || string.IsNullOrWhiteSpace(sticker.EmoticonUnique)) return;
        if (!CoreSvc.Session.HasLogin)
        {
            ChatErrorText.Text = "请先登录后再发送表情弹幕";
            ChatErrorText.Visibility = Visibility.Visible;
            return;
        }

        _sendingChat = true;
        ChatErrorText.Visibility = Visibility.Collapsed;
        BtnSendChat.IsEnabled = false;
        BtnChatEmote.IsEnabled = false;
        var replyMid = _replyMid;
        var replyName = _replyUserName;
        try
        {
            var res = await CoreSvc.Api.SendLiveMessageAsync(
                _roomId,
                sticker.EmoticonUnique,
                color: _dmColor,
                mode: _dmMode,
                fontSize: _dmFontSize,
                dmType: 1,
                replyMid: replyMid);
            if (_disposed) return;
            if (res.ok)
            {
                ClearChatReplyTarget();
                RecordSelfEcho(sticker.EmoticonUnique);
                var myUid = long.TryParse(CoreSvc.Session.Current.DedeUserID, out var u) ? u : 0;
                AppendChat(new LiveChatEntry
                {
                    UserId = myUid,
                    User = "我",
                    Text = sticker.DisplayLabel,
                    Color = _dmColor,
                    Mode = _dmMode,
                    IsSelf = true,
                    ReplyMid = replyMid,
                    ReplyUserName = replyName,
                    EmoticonUrl = sticker.Url,
                    EmoticonUnique = sticker.EmoticonUnique,
                    EmoticonWidth = sticker.Width,
                    EmoticonHeight = sticker.Height,
                    Kind = LiveChatKind.Danmaku
                }, emitOverlay: _dmEnabled);
            }
            else
            {
                ChatErrorText.Text = res.err ?? "发送表情弹幕失败";
                ChatErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _sendingChat = false;
            if (!_disposed)
            {
                BtnSendChat.IsEnabled = true;
                BtnChatEmote.IsEnabled = true;
            }
        }
    }

    private async Task SendChatAsync()
    {
        if (_disposed || _sendingChat) return;
        var txt = (ChatInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(txt)) return;
        if (txt.Length > _maxChatLength)
        {
            ChatErrorText.Text = $"弹幕超过本房间字数上限（{_maxChatLength} 字）";
            ChatErrorText.Visibility = Visibility.Visible;
            return;
        }
        if (!CoreSvc.Session.HasLogin)
        {
            ChatErrorText.Text = "请先登录后再发表直播弹幕";
            ChatErrorText.Visibility = Visibility.Visible;
            return;
        }

        _sendingChat = true;
        ChatErrorText.Visibility = Visibility.Collapsed;
        BtnSendChat.IsEnabled = false;
        var replyMid = _replyMid;
        var replyName = _replyUserName;
        try
        {
            var res = await CoreSvc.Api.SendLiveMessageAsync(
                _roomId,
                txt,
                color: _dmColor,
                mode: _dmMode,
                fontSize: _dmFontSize,
                dmType: 0,
                replyMid: replyMid);
            if (_disposed) return;
            if (res.ok)
            {
                ChatInput.Text = "";
                ClearChatReplyTarget();
                RecordSelfEcho(txt);
                var myUid = long.TryParse(CoreSvc.Session.Current.DedeUserID, out var u) ? u : 0;
                var selfEntry = new LiveChatEntry
                {
                    UserId = myUid,
                    User = "我",
                    Text = txt,
                    Color = _dmColor,
                    Mode = _dmMode,
                    IsSelf = true,
                    ReplyMid = replyMid,
                    ReplyUserName = replyName,
                    Kind = LiveChatKind.Danmaku
                };
                CoreSvc.Api.PopulateLiveKnownEmotes(selfEntry);
                AppendChat(selfEntry, emitOverlay: _dmEnabled);
            }
            else
            {
                ChatErrorText.Text = res.err ?? "发送弹幕失败";
                ChatErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _sendingChat = false;
            if (!_disposed) BtnSendChat.IsEnabled = true;
        }
    }

    // ---- 触控 / 鼠标 / 键盘交互（完全修复触屏单击控制栏瞬收问题） ----

    private void OnSwapChainSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var dpi = (float)Math.Clamp(WindowChromeHelper.GetDpiScale(this), 0.5, 4.0);
        _engine?.ResizeViewport(e.NewSize.Width, e.NewSize.Height, dpi, dpi);
    }

    private void OnSwapChainScaleChanged(SwapChainPanel sender, object args)
    {
        var dpi = (float)Math.Clamp(WindowChromeHelper.GetDpiScale(this), 0.5, 4.0);
        _engine?.ResizeViewport(sender.ActualWidth, sender.ActualHeight, dpi, dpi);
    }

    private bool IsInsideControlsBar(DependencyObject? d)
    {
        for (; d != null && !ReferenceEquals(d, StageHost); d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, LiveControls) || ReferenceEquals(d, BtnOverlayRetry)) return true;
        return false;
    }

    private void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideControlsBar(e.OriginalSource as DependencyObject)) return;
        var pt = e.GetCurrentPoint(StageHost);

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            if (!pt.Properties.IsLeftButtonPressed) return;
            var now = Environment.TickCount64;
            if (now - _mouseLastClickTick <= 280)
            {
                _mouseLastClickTick = 0;
                _singleTapTimer?.Stop();
                SetFullscreen(!_isFullscreen);
            }
            else
            {
                _mouseLastClickTick = now;
                ScheduleSingleTapToggleControls();
            }
            return;
        }

        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        _lastTouchInputTick = Environment.TickCount64;
        _suppressMouseMoveUntil = _lastTouchInputTick + 600;
        _activeTouches[e.Pointer.PointerId] = pt.Position;

        if (_activeTouches.Count >= 2)
        {
            _touchActive = false;
            var pts = _activeTouches.Values.ToArray();
            _pinchActive = true;
            _pinchTriggered = false;
            _pinchStartDist = double.Hypot(pts[0].X - pts[1].X, pts[0].Y - pts[1].Y);
            _pinchVolumeSuppressUntil = Environment.TickCount64 + 520;
            return;
        }

        _touchActive = true;
        _touchPointerId = e.Pointer.PointerId;
        _touchStartX = pt.Position.X;
        _touchStartY = pt.Position.Y;
        _touchAxis = 0;
        _touchStartVal = _touchStartX < StageHost.ActualWidth * 0.5
            ? _brightness
            : (_engine?.Volume ?? CoreSvc.Settings.PlayerVolume);
        StageHost.CapturePointer(e.Pointer);
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(StageHost);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            if (Environment.TickCount64 < _suppressMouseMoveUntil) return;
            SetControlsVisible(true);
            RestartControlsAutoHide();
            return;
        }

        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        if (_activeTouches.ContainsKey(e.Pointer.PointerId))
            _activeTouches[e.Pointer.PointerId] = pt.Position;

        if (_pinchActive && _activeTouches.Count >= 2 && !_pinchTriggered)
        {
            var pts = _activeTouches.Values.ToArray();
            var dist = double.Hypot(pts[0].X - pts[1].X, pts[0].Y - pts[1].Y);
            var delta = dist - _pinchStartDist;
            if (Math.Abs(delta) >= 56)
            {
                _pinchTriggered = true;
                _pinchVolumeSuppressUntil = Environment.TickCount64 + 520;
                if (delta > 0 && !_isFullscreen) SetFullscreen(true);
                else if (delta < 0 && _isFullscreen) SetFullscreen(false);
            }
            return;
        }

        if (!_touchActive || e.Pointer.PointerId != _touchPointerId) return;
        if (Environment.TickCount64 < _pinchVolumeSuppressUntil) return;

        var dx = pt.Position.X - _touchStartX;
        var dy = pt.Position.Y - _touchStartY;
        if (_touchAxis == 0)
        {
            if (Math.Abs(dy) < 16 || Math.Abs(dy) <= Math.Abs(dx) * 1.15) return;
            _touchAxis = _touchStartX < StageHost.ActualWidth * 0.5 ? 1 : 2;
        }

        var h = Math.Max(180, StageHost.ActualHeight);
        if (_touchAxis == 1)
        {
            _brightness = Math.Clamp(_touchStartVal - dy / (h * 0.65), 0.25, 1.0);
            TouchDimmer.Opacity = 1.0 - _brightness;
            ShowOsd($"亮度 {(int)Math.Round(_brightness * 100)}%", "\uE706");
        }
        else
        {
            var v = (int)Math.Clamp(Math.Round(_touchStartVal - dy / (h * 0.65) * 100.0), 0, 100);
            _engine?.SetVolume(v);
            if (v > 0 && _engine?.IsMuted == true) _engine.SetMuted(false);
            CoreSvc.Settings.PlayerVolume = v;
            UpdateVolumeIconVisual();
            ShowOsd($"音量 {v}%", v == 0 ? "\uE74F" : "\uE767");
        }
    }

    private void OnStagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        _lastTouchInputTick = Environment.TickCount64;
        _suppressMouseMoveUntil = _lastTouchInputTick + 600;
        var pt = e.GetCurrentPoint(StageHost).Position;
        _activeTouches.Remove(e.Pointer.PointerId);

        if (_pinchActive)
        {
            if (_activeTouches.Count == 0) _pinchActive = false;
            return;
        }

        var wasTap = _touchActive && e.Pointer.PointerId == _touchPointerId && _touchAxis == 0 &&
                     double.Hypot(pt.X - _touchStartX, pt.Y - _touchStartY) < 16;
        if (_touchAxis == 2) CoreSvc.Settings.Save();
        _touchActive = false;
        _touchAxis = 0;
        try { StageHost.ReleasePointerCapture(e.Pointer); } catch { }

        if (wasTap)
        {
            var now = Environment.TickCount64;
            if (now - _touchLastTapTick <= 290 && double.Hypot(pt.X - _touchLastTapPt.X, pt.Y - _touchLastTapPt.Y) < 48)
            {
                _touchLastTapTick = 0;
                _singleTapTimer?.Stop();
                SetFullscreen(!_isFullscreen);
            }
            else
            {
                _touchLastTapTick = now;
                _touchLastTapPt = pt;
                ScheduleSingleTapToggleControls();
            }
        }
    }

    private void OnStagePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _activeTouches.Remove(e.Pointer.PointerId);
        if (_activeTouches.Count == 0) _pinchActive = false;
        _touchActive = false;
        _touchAxis = 0;
    }

    private void OnStagePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _touchActive = false;
        _touchAxis = 0;
    }

    private void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 关键：严禁在 Touch PointerExited 时立即收起控制栏（触屏抬指必发 PointerExited！）
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        if (!_pointerOverControls && !_flyoutOpen && !_isPaused && _engine?.State == PlaybackState.Playing)
            SetControlsVisible(false);
    }

    private void ScheduleSingleTapToggleControls()
    {
        if (_singleTapTimer == null)
        {
            _singleTapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _singleTapTimer.Tick += (_, _) =>
            {
                _singleTapTimer.Stop();
                if (_controlsVisible)
                {
                    _controlsAutoHideTimer.Stop();
                    SetControlsVisible(false);
                }
                else
                {
                    SetControlsVisible(true);
                    RestartControlsAutoHide();
                }
            };
        }
        _singleTapTimer.Stop();
        _singleTapTimer.Start();
    }

    private int _wheelVolumeAccum;
    private DispatcherTimer? _volumeSaveDebounce;

    private void OnStagePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (Environment.TickCount64 < _pinchVolumeSuppressUntil) return;
        var props = e.GetCurrentPoint(StageHost).Properties;
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (props.IsHorizontalMouseWheel || shiftDown || ctrlDown) return;

        var delta = props.MouseWheelDelta;
        if (delta == 0) return;
        // 反向滚动立刻清零残余累积，按标准 120 格步进，杜绝精密触控板/高分滚轮灵敏度过冲
        if ((_wheelVolumeAccum > 0 && delta < 0) || (_wheelVolumeAccum < 0 && delta > 0))
            _wheelVolumeAccum = 0;
        _wheelVolumeAccum += delta;
        var notches = _wheelVolumeAccum / 120;
        if (notches == 0)
        {
            e.Handled = true;
            return;
        }
        _wheelVolumeAccum -= notches * 120;

        var step = notches * CoreSvc.Settings.VolumeWheelStep * (CoreSvc.Settings.ReverseVolumeWheel ? -1 : 1);
        var v = Math.Clamp((_engine?.Volume ?? CoreSvc.Settings.PlayerVolume) + step, 0, 100);
        _engine?.SetVolume(v);
        if (v > 0 && _engine?.IsMuted == true) _engine.SetMuted(false);
        CoreSvc.Settings.PlayerVolume = v;
        if (_volumeSaveDebounce == null)
        {
            _volumeSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _volumeSaveDebounce.Tick += (_, _) => { _volumeSaveDebounce.Stop(); CoreSvc.Settings.Save(); };
        }
        _volumeSaveDebounce.Stop();
        _volumeSaveDebounce.Start();
        UpdateVolumeIconVisual();
        ShowOsd($"音量 {v}%", v == 0 ? "\uE74F" : "\uE767");
        e.Handled = true;
    }

    private bool OnLegacyHorizontalWheel(int delta, Windows.Foundation.Point screenPoint)
    {
        if (_disposed || delta == 0) return false;
        if (WinUiHorizontalSwipe.TryScrollOpenPopupHorizontal(this, delta, screenPoint))
            return true;
        if (WinUiHorizontalSwipe.TryScrollHorizontalViewer(this, RootGrid, delta, screenPoint))
            return true;
        return false;
    }

    private bool OnMouseXButtonDown(int button)
    {
        if (button != 1) return false;
        if (_isFullscreen) { SetFullscreen(false); return true; }
        if (_isPip) { SetPip(false); return true; }
        if (_isFillWindow) { ToggleFillWindow(); return true; }
        Close();
        return true;
    }

    private void OnStageRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_disposed || IsInsideControlsBar(e.OriginalSource as DependencyObject)) return;
        if (e.PointerDeviceType == PointerDeviceType.Touch || Environment.TickCount64 - _lastTouchInputTick < 700)
        {
            e.Handled = true;
            return;
        }
        e.Handled = true;

        var menu = new MenuFlyout();

        var playItem = new MenuFlyoutItem { Text = _isPaused ? "恢复实时直播 (Space)" : "暂停直播画面 (Space)" };
        playItem.Click += (_, _) => TogglePause();
        menu.Items.Add(playItem);

        var reconnectItem = new MenuFlyoutItem { Text = "刷新 / 回到实时画面", Icon = new FontIcon { Glyph = "\uE72C" } };
        reconnectItem.Click += (_, _) => OnReconnectClick(this, new RoutedEventArgs());
        menu.Items.Add(reconnectItem);

        var isMuted = _engine?.IsMuted == true;
        var muteItem = new MenuFlyoutItem { Text = isMuted ? "取消静音 (M)" : "静音 (M)" };
        muteItem.Click += (_, _) =>
        {
            if (_engine == null) return;
            _engine.SetMuted(!_engine.IsMuted);
            UpdateVolumeIconVisual();
            ShowOsd(_engine.IsMuted ? "已静音" : "取消静音", _engine.IsMuted ? "\uE74F" : "\uE767");
        };
        menu.Items.Add(muteItem);

        var mirrorItem = new ToggleMenuFlyoutItem { Text = "镜像画面（水平翻转）", IsChecked = _engine?.IsMirrored == true };
        mirrorItem.Click += (_, _) =>
        {
            if (_engine == null) return;
            var next = !_engine.IsMirrored;
            _engine.SetHorizontalMirror(next);
            ShowOsd(next ? "已开启镜像画面" : "已恢复正常画面", "\uE8B4");
        };
        menu.Items.Add(mirrorItem);

        var aspectSub = new MenuFlyoutSubItem { Text = "画面比例与填充" };
        var curAspect = _engine?.AspectMode ?? "auto";
        foreach (var (mode, label) in new[] { ("auto", "默认比例（自适应）"), ("fill", "铺满画面（裁剪黑边）"), ("16:9", "强制 16:9"), ("4:3", "强制 4:3") })
        {
            var m = mode;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = curAspect == m };
            mi.Click += (_, _) =>
            {
                _engine?.SetVideoAspectMode(m);
                ShowOsd($"画面比例：{lbl}", "\uE740");
            };
            aspectSub.Items.Add(mi);
        }
        menu.Items.Add(aspectSub);

        var rotateSub = new MenuFlyoutSubItem { Text = $"画面旋转（{_engine?.VideoRotation ?? 0}°）" };
        var curRot = _engine?.VideoRotation ?? 0;
        foreach (var (deg, label) in new[] { (0, "0°（正常）"), (90, "90°（顺时针）"), (180, "180°（倒置）"), (270, "270°（逆时针）") })
        {
            var d = deg;
            var lbl = label;
            var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = curRot == d };
            mi.Click += (_, _) => { _engine?.SetVideoRotation(d); ShowOsd($"画面旋转：{lbl}", "\uE7AD"); };
            rotateSub.Items.Add(mi);
        }
        menu.Items.Add(rotateSub);

        var shotItem = new MenuFlyoutItem { Text = "截取当前画面 (Ctrl+S)", Icon = new FontIcon { Glyph = "\uE722" } };
        shotItem.Click += (_, _) => _ = CaptureLiveScreenshotAsync();
        menu.Items.Add(shotItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        if (_qualityOptions.Count > 0)
        {
            var qSub = new MenuFlyoutSubItem { Text = $"清晰度（{QualityText.Text}）" };
            foreach (var (qn, label) in _qualityOptions)
            {
                var q = qn;
                var lbl = label;
                var mi = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = q == _qn };
                mi.Click += (_, _) =>
                {
                    QualityText.Text = lbl;
                    _ = OpenLiveStreamAsync(q);
                    ShowOsd($"已切换画质：{lbl}", "\uE7F4");
                };
                qSub.Items.Add(mi);
            }
            menu.Items.Add(qSub);
        }

        menu.Items.Add(BuildLineSubMenu());
        menu.Items.Add(BuildEnhancementSubMenu());
        menu.Items.Add(BuildHdrColorSubMenu());
        menu.Items.Add(BuildAudioOutputSubMenu());

        var viewSub = new MenuFlyoutSubItem { Text = "视图与窗口" };
        var fsItem = new ToggleMenuFlyoutItem { Text = "全屏播放 (F)", IsChecked = _isFullscreen };
        fsItem.Click += (_, _) => SetFullscreen(!_isFullscreen);
        viewSub.Items.Add(fsItem);

        var fillItem = new ToggleMenuFlyoutItem { Text = "铺满窗口 (W)", IsChecked = _isFillWindow };
        fillItem.Click += (_, _) => ToggleFillWindow();
        viewSub.Items.Add(fillItem);

        var pipItem = new ToggleMenuFlyoutItem { Text = "画中画小窗 (P)", IsChecked = _isPip };
        pipItem.Click += (_, _) => SetPip(!_isPip);
        viewSub.Items.Add(pipItem);

        var chatItem = new ToggleMenuFlyoutItem { Text = "显示右侧实时弹幕栏", IsChecked = _chatVisible && !_isFillWindow };
        chatItem.Click += (_, _) => OnChatToggleClick(this, new RoutedEventArgs());
        viewSub.Items.Add(chatItem);

        var pinItem = new ToggleMenuFlyoutItem { Text = "窗口置顶", IsChecked = _isPinnedTop };
        pinItem.Click += (_, _) => OnPinTopClick(this, new RoutedEventArgs());
        viewSub.Items.Add(pinItem);
        menu.Items.Add(viewSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        var dmItem = new ToggleMenuFlyoutItem { Text = "画面弹幕开关 (D)", IsChecked = _dmEnabled };
        dmItem.Click += (_, _) => OnToggleDanmakuClick(this, new RoutedEventArgs());
        menu.Items.Add(dmItem);

        var statsItem = new ToggleMenuFlyoutItem { Text = "直播统计信息 (I)", IsChecked = LiveStatsBadge.Visibility == Visibility.Visible };
        statsItem.Click += (_, _) =>
        {
            LiveStatsBadge.Visibility = LiveStatsBadge.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            UpdateLiveStatsBadgeIfVisible();
        };
        menu.Items.Add(statsItem);

        if (_roomId > 0)
        {
            var openItem = new MenuFlyoutItem { Text = "在浏览器中打开直播间", Icon = new FontIcon { Glyph = "\uE8A7" } };
            openItem.Click += (_, _) => OnOpenBrowserClick(this, new RoutedEventArgs());
            menu.Items.Add(openItem);

            var copyItem = new MenuFlyoutItem { Text = $"复制直播间链接（房间 {_roomId}）" };
            copyItem.Click += (_, _) =>
            {
                var dp = new DataPackage();
                dp.SetText($"https://live.bilibili.com/{_roomId}");
                Clipboard.SetContent(dp);
                ShowOsd("已复制直播间链接", "\uE8C8");
            };
            menu.Items.Add(copyItem);
        }

        menu.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        menu.Closed += (_, _) => { _flyoutOpen = false; RestartControlsAutoHide(); };
        menu.ShowAt(StageHost, new FlyoutShowOptions { Position = e.GetPosition(StageHost) });
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || RootGrid.XamlRoot == null) return;
        foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot))
            if (p.Child is not ToolTip) return;

        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox)
        {
            if (e.Key == VirtualKey.Escape)
            {
                ChatInput.IsEnabled = false;
                ChatInput.IsEnabled = true;
                e.Handled = true;
            }
            return;
        }
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl && !alt && e.Key == VirtualKey.S)
        {
            _ = CaptureLiveScreenshotAsync();
            e.Handled = true;
            return;
        }
        if (ctrl || alt) return;

        switch (e.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.Enter:
            case VirtualKey.K:
                TogglePause();
                e.Handled = true;
                break;
            case VirtualKey.F:
                SetFullscreen(!_isFullscreen);
                e.Handled = true;
                break;
            case VirtualKey.W:
                ToggleFillWindow();
                e.Handled = true;
                break;
            case VirtualKey.P:
                SetPip(!_isPip);
                e.Handled = true;
                break;
            case VirtualKey.M:
                if (_engine != null)
                {
                    _engine.SetMuted(!_engine.IsMuted);
                    UpdateVolumeIconVisual();
                    ShowOsd(_engine.IsMuted ? "已静音" : "取消静音", _engine.IsMuted ? "\uE74F" : "\uE767");
                }
                e.Handled = true;
                break;
            case VirtualKey.D:
                OnToggleDanmakuClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case VirtualKey.Up:
            case VirtualKey.Down:
                if (_engine != null)
                {
                    var step = e.Key == VirtualKey.Up ? 5 : -5;
                    var v = Math.Clamp(_engine.Volume + step, 0, 100);
                    _engine.SetVolume(v);
                    if (v > 0 && _engine.IsMuted) _engine.SetMuted(false);
                    CoreSvc.Settings.PlayerVolume = v;
                    CoreSvc.Settings.Save();
                    UpdateVolumeIconVisual();
                    ShowOsd($"音量 {v}%", v == 0 ? "\uE74F" : "\uE767");
                }
                e.Handled = true;
                break;
            case VirtualKey.I:
                LiveStatsBadge.Visibility = LiveStatsBadge.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                if (_isFullscreen) SetFullscreen(false);
                else if (_isPip) SetPip(false);
                else if (_isFillWindow) ToggleFillWindow();
                else Close();
                e.Handled = true;
                break;
        }
    }

    private async Task CaptureLiveScreenshotAsync()
    {
        var eng = _engine;
        if (_disposed || eng == null || !eng.IsInitialized) return;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "BiliTouch");
            Directory.CreateDirectory(dir);
            var fileName = $"BiliTouch_Live_{_roomId}_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            var outPath = Path.Combine(dir, fileName);
            var ok = await Task.Run(() => eng.CaptureScreenshotToFile(outPath, includeSubtitles: false));
            if (_disposed) return;
            if (!ok || !File.Exists(outPath))
            {
                ShowOsd("截图失败", "\uE783");
                return;
            }
            try
            {
                var sf = await Windows.Storage.StorageFile.GetFileFromPathAsync(outPath);
                var dp = new DataPackage();
                dp.SetStorageItems(new[] { sf });
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(sf));
                Clipboard.SetContent(dp);
                ShowOsd($"已保存并复制截图：{fileName}", "\uE722");
            }
            catch
            {
                ShowOsd($"截图已保存：{fileName}", "\uE722");
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowOsd("截图失败", "\uE783");
        }
    }

    private void ShowOsd(string text, string glyph)
    {
        TouchOsdIcon.Text = glyph;
        TouchOsdText.Text = text;
        TouchOsd.Visibility = Visibility.Visible;
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    /// <summary>自动化视觉巡检用：填充高保真示例直播间元数据、SC 醒目留言与实时弹幕，验证 1:1 视觉与控制栏对齐。</summary>
    public void LoadAuditPreview(string? avatarUrl = null)
    {
        _auditMode = true;
        RoomTitleText.Text = "【高清原画】影之刃零实机演示与开发团队直播答疑";
        AnchorNameText.Text = "灵游坊官方直播间";
        AreaText.Text = "单机游戏 · 动作";
        RoomIdText.Text = "房间 202607";
        UpdateLiveStatusVisuals(1, "4.8万人看过");
        UpdateFollowButtonVisual();
        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            WinUiImageCache.SetDecodeWidth(AnchorAvatar, 96);
            WinUiImageCache.SetUrl(AnchorAvatar, avatarUrl);
        }

        AnnouncementText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        AnnouncementText.RenderRichText("欢迎来到直播间！今晚 20:00 实机试玩新章节，欢迎发弹幕互动提问。");
        AnnouncementExpander.Visibility = Visibility.Visible;
        WsStatusText.Text = "已连接 · 实时更新";
        QualityText.Text = "原画";
        LineText.Text = "线路 1";
        HidePlaybackState();
        SetControlsVisible(true);

        _superChats.Clear();
        _superChats.Add(new LiveChatEntry
        {
            Id = "sc-1",
            User = "武侠动作粉",
            Text = "这个水墨主题播控栏和实时弹幕侧栏质感绝了，期待发售日！",
            Price = 50,
            Kind = LiveChatKind.SuperChat,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        });
        RenderSuperChats();

        _chats.Clear();
        _chats.Add(new LiveChatEntry { User = "房管小助手", Badge = "房管", Medal = "影刃 24", Text = "欢迎新进直播间的小伙伴，右上角可切换画质与弹幕设置~" });
        _chats.Add(new LiveChatEntry { User = "手柄玩家A", Medal = "剑意 16", Text = "666666 招架手感看着太爽了！" });
        _chats.Add(new LiveChatEntry { User = "触控屏用户B", Badge = "舰长", Text = "这次直播间的底部播控栏和播放器完全对齐了，好评！" });
        _chats.Add(new LiveChatEntry { User = "路过观众C", Text = "画质好清晰，弹幕也很流畅" });
        RefreshSkinSurfaces();
    }
}
