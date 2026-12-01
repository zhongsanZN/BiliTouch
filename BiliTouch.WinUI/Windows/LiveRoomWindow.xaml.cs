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
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Playback;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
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

    private bool _dmEnabled = true;
    private bool _isPaused;
    private bool _isFullscreen;
    private bool _isFillWindow;
    private bool _chatVisible = true;
    private bool _controlsVisible = true;
    private bool _pointerOverControls;
    private bool _flyoutOpen;
    private bool _followLatest = true;
    private int _unreadCount;
    private bool _programmaticScroll;
    private ScrollViewer? _chatScrollViewer;
    private bool _disposed;
    private bool _auditMode;

    // 触控手势与防误触状态
    private readonly Dictionary<uint, Windows.Foundation.Point> _activeTouches = new();
    private bool _touchActive;
    private uint _touchPointerId;
    private double _touchStartX, _touchStartY;
    private int _touchAxis; // 0=未定, 1=左亮度, 2=右音量
    private double _touchStartVal;
    private double _brightness = 1.0;
    private long _touchLastTapTick;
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
        UpdateDanmakuIconVisual();
        UpdateVolumeIconVisual();

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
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
        };

        ChatList.ItemsSource = _chats;
        RootGrid.Loaded += OnLoaded;
        WinUiThemeManager.ThemeChanged += OnThemeOrSkinChanged;
        WinUiThemeManager.SkinChanged += OnThemeOrSkinChanged;
        CoreSvc.Settings.VideoEnhancementChanged += OnVideoEnhancementSettingChanged;
        Closed += OnWindowClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshSkinSurfaces();
        ApplyResponsiveChatLayout();
        HookChatScrollViewer();
        UpdateDragRects();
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
        WinUiScale.Unregister(ChatScaleHost);
        TitleSkinSurface.DisposeResources();
        HeaderSkinSurface.DisposeResources();
        ChatSkinSurface.DisposeResources();
        _osdTimer.Stop();
        _controlsAutoHideTimer.Stop();
        _healthTimer.Stop();
        _scClockTimer.Stop();
        _singleTapTimer?.Stop();
        _wsClient?.Dispose();
        _wsClient = null;
        var eng = _engine;
        _engine = null;
        if (eng != null)
        {
            eng.StateChanged -= OnEngineStateChanged;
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
            _engine.AttachPanel(LiveSwapChainPanel, DispatcherQueue, dpi);
            _engine.SetVolume(CoreSvc.Settings.PlayerVolume);
            ApplyEnhancementFromSettings();
            _engine.StateChanged += OnEngineStateChanged;
            _engineErrorHandler = err => { if (!_disposed) ShowPlaybackState($"播放异常：{err}", showRetry: true); };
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

        // 并行拉取最近历史弹幕 + 连接实时 WebSocket 弹幕，一进房间即有弹幕流
        _ = LoadRecentMessagesAsync();
        StartDanmakuClient();

        if (_liveStatus != 0 && !_disposed)
            await OpenLiveStreamAsync(_qn);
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
                AnnouncementText.Text = details.Announcement;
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
                ShowPlaybackState("主播暂未开播", showRetry: true);
                if (!initialLoad && prevStatus > 0) _engine?.Stop();
            }
            else if (!initialLoad && prevStatus == 0)
            {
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
            {
                AppendChat(new LiveChatEntry
                {
                    Id = m.Id,
                    UserId = m.UserId,
                    User = m.User,
                    Text = m.Text,
                    Badge = "最近发言",
                    Kind = LiveChatKind.System
                }, emitOverlay: _dmEnabled);
            }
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
                UpdateLiveStatusVisuals(1, null);
                LiveBarStatusText.Text = "主播已开播";
                _ = OpenLiveStreamAsync(_qn);
                break;
            case "PREPARING":
            case "CUT_OFF":
            case "ROOM_LOCK":
                _liveStatus = 0;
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

    private async Task OpenLiveStreamAsync(int qn)
    {
        if (_engine == null || _disposed) return;
        var myGen = ++_streamGen;
        ShowPlaybackState("正在连接直播画面…", showRetry: false);
        var (ok, err, url, actualQn, options) = await CoreSvc.Api.GetLivePlayUrlExAsync(_roomId, qn);
        if (_disposed || _engine == null || myGen != _streamGen) return;
        if (!ok || string.IsNullOrEmpty(url))
        {
            ShowPlaybackState(err ?? "无法获取直播流地址", showRetry: true);
            return;
        }

        _qn = actualQn;
        _qualityOptions = options ?? new();
        var activeLabel = _qualityOptions.FirstOrDefault(o => o.qn == actualQn).label;
        QualityText.Text = string.IsNullOrEmpty(activeLabel) ? "原画" : activeLabel;
        _isPaused = false;
        PlayPauseIcon.IsPause = true;
        PlayPauseIcon.Refresh();
        LiveBarStatusText.Text = "";

        await _engine.OpenAsync(new MediaSourceRequest
        {
            VideoUri = url,
            Title = RoomTitleText.Text,
            Referer = $"https://live.bilibili.com/{_roomId}",
            UserAgent = HttpDefaults.UserAgent,
            InitialVolume = CoreSvc.Settings.PlayerVolume,
            InitialMuted = _engine.IsMuted,
            InitialRate = 1.0
        });
    }

    private void UpdateLiveStatsBadgeIfVisible()
    {
        if (_disposed || LiveStatsBadge.Visibility != Visibility.Visible || _engine == null) return;
        var stats = _engine.GetStats();
        LiveStatsText.Text = $"LIVE · {stats.VideoWidth}x{stats.VideoHeight} · {stats.HwdecActive} · {stats.EstimatedFps:0.0} fps";
    }

    private void OnEngineStateChanged(PlaybackState st)
    {
        if (_disposed) return;
        var playing = st == PlaybackState.Playing;
        PlayPauseIcon.IsPause = playing;
        PlayPauseIcon.Refresh();

        if (st is PlaybackState.Opening or PlaybackState.Buffering)
        {
            ShowPlaybackState("正在缓冲直播画面…", showRetry: false);
        }
        else if (playing)
        {
            HidePlaybackState();
            RestartControlsAutoHide();
        }
        else if (st == PlaybackState.Paused)
        {
            HidePlaybackState();
            SetControlsVisible(true);
        }

        if (LiveStatsBadge.Visibility == Visibility.Visible && _engine != null)
        {
            var stats = _engine.GetStats();
            LiveStatsText.Text = $"LIVE · {stats.VideoWidth}x{stats.VideoHeight} · {stats.HwdecActive} · {stats.EstimatedFps:0.0} fps";
        }
    }

    private void ShowPlaybackState(string text, bool showRetry)
    {
        PlaybackStateText.Text = text;
        LoadingRing.IsActive = !showRetry;
        LoadingRing.Visibility = showRetry ? Visibility.Collapsed : Visibility.Visible;
        BtnOverlayRetry.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        PlaybackStateOverlay.Visibility = Visibility.Visible;
    }

    private void HidePlaybackState()
    {
        LoadingRing.IsActive = false;
        PlaybackStateOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- 弹幕列表、自动滚动与 SC 置顶 ----

    private void HookChatScrollViewer()
    {
        _chatScrollViewer = FindChild<ScrollViewer>(ChatList);
        if (_chatScrollViewer != null)
        {
            _chatScrollViewer.ViewChanged -= OnChatScrollViewChanged;
            _chatScrollViewer.ViewChanged += OnChatScrollViewChanged;
        }
    }

    private void OnChatScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_programmaticScroll || _chatScrollViewer == null) return;
        var gap = _chatScrollViewer.ScrollableHeight - _chatScrollViewer.VerticalOffset;
        if (gap <= 18)
        {
            _followLatest = true;
            _unreadCount = 0;
            BtnLatestChat.Visibility = Visibility.Collapsed;
        }
        else
        {
            _followLatest = false;
        }
    }

    private void AppendChat(LiveChatEntry entry, bool emitOverlay)
    {
        _chats.Add(entry);
        while (_chats.Count > 240) _chats.RemoveAt(0);

        if (emitOverlay && _dmEnabled && !string.IsNullOrWhiteSpace(entry.Text))
            _engine?.Danmaku.EmitComment(entry.Text, entry.Color, mode: 1);

        if (_followLatest)
        {
            ScrollChatToBottom();
        }
        else
        {
            _unreadCount++;
            BtnLatestChat.Content = $"{Math.Min(_unreadCount, 999)} 条新弹幕 · 回到最新";
            BtnLatestChat.Visibility = Visibility.Visible;
        }
    }

    private void ScrollChatToBottom()
    {
        if (_chats.Count == 0) return;
        _chatScrollViewer ??= FindChild<ScrollViewer>(ChatList);
        _programmaticScroll = true;
        try
        {
            if (_chatScrollViewer != null)
                _chatScrollViewer.ChangeView(null, _chatScrollViewer.ScrollableHeight + 400, null, disableAnimation: true);
            else
                ChatList.ScrollIntoView(_chats[^1]);
        }
        catch { }
        finally
        {
            DispatcherQueue.TryEnqueue(() => _programmaticScroll = false);
        }
    }

    private void OnLatestChatClick(object sender, RoutedEventArgs e)
    {
        _followLatest = true;
        _unreadCount = 0;
        BtnLatestChat.Visibility = Visibility.Collapsed;
        ScrollChatToBottom();
    }

    private void OnClearChatClick(object sender, RoutedEventArgs e)
    {
        _chats.Clear();
        _unreadCount = 0;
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
        if (_isPaused)
        {
            _isPaused = false;
            LiveBarStatusText.Text = "";
            PlayPauseIcon.IsPause = true;
            PlayPauseIcon.Refresh();
            _ = OpenLiveStreamAsync(_qn);
        }
        else
        {
            _isPaused = true;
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
        var enhSub = new MenuFlyoutSubItem { Text = $"画质增强（{(_engine?.IsEnhancementActive == true ? "已开" : "已关")}）" };
        (VideoEnhancementPreset p, string label)[] presets =
        [
            (VideoEnhancementPreset.None, "关闭画质增强"),
            (VideoEnhancementPreset.HighQuality, "EWA 超分 + CAS 锐化 + 去色带"),
            (VideoEnhancementPreset.AnimeCrisp, "二次元清晰 (强锐化)"),
            (VideoEnhancementPreset.HdrToneMap, "HDR 色调映射 + EWA/CAS")
        ];
        foreach (var (p, label) in presets)
        {
            var preset = p;
            var mi = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = (_engine?.ActiveEnhancementPreset ?? VideoEnhancementPreset.None) == preset
            };
            mi.Click += (_, _) =>
            {
                _engine?.SetEnhancementPreset(preset);
                UpdateEnhancementButtonVisual();
                ShowOsd($"画质增强：{label}", "\uE790");
            };
            enhSub.Items.Add(mi);
        }
        menu.Items.Add(enhSub);
        menu.Opened += (_, _) => { _flyoutOpen = true; _controlsAutoHideTimer.Stop(); };
        menu.Closed += (_, _) => { _flyoutOpen = false; RestartControlsAutoHide(); };
        menu.ShowAt(BtnQuality);
    }

    private void OnVideoEnhancementSettingChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_disposed) ApplyEnhancementFromSettings();
    });

    private void ApplyEnhancementFromSettings()
    {
        var s = CoreSvc.Settings;
        _engine?.ApplyEnhancementSettings(
            s.ExperimentalVideoEnhancement,
            s.VideoEnhancementActive,
            s.VideoEnhancementMode,
            s.VideoEnhancementHdr);
        UpdateEnhancementButtonVisual();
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
        var showChat = !_isFullscreen && !_isFillWindow && _chatVisible;
        var w = RootGrid.ActualWidth > 100 ? RootGrid.ActualWidth : 1280;
        var stacked = !_isFullscreen && w < 820;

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
        _isFullscreen = full;
        AppWindow.SetPresenter(full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        ChromeRow.Height = full ? new GridLength(0) : new GridLength(44);
        HeaderRow.Height = full ? new GridLength(0) : GridLength.Auto;
        TitleBar.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        RoomHeader.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        FullscreenIcon.Text = full ? "\uE73F" : "\uE92D";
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

    private void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = SendChatAsync(); }
    }

    private void OnSendChatClick(object sender, RoutedEventArgs e) => _ = SendChatAsync();

    private async Task SendChatAsync()
    {
        var txt = ChatInput.Text.Trim();
        if (string.IsNullOrEmpty(txt)) return;
        ChatErrorText.Visibility = Visibility.Collapsed;
        BtnSendChat.IsEnabled = false;
        try
        {
            if (CoreSvc.Session.HasLogin)
            {
                var res = await CoreSvc.Api.SendLiveMessageAsync(_roomId, txt);
                if (res.ok)
                {
                    ChatInput.Text = "";
                    _engine?.Danmaku.EmitComment(txt, 0xFB7299, mode: 1, isSelf: true);
                }
                else
                {
                    ChatErrorText.Text = res.err ?? "发送弹幕失败";
                    ChatErrorText.Visibility = Visibility.Visible;
                }
            }
            else
            {
                ChatErrorText.Text = "请先登录后再发表直播弹幕";
                ChatErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            BtnSendChat.IsEnabled = true;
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
        _suppressMouseMoveUntil = Environment.TickCount64 + 600;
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
        _suppressMouseMoveUntil = Environment.TickCount64 + 600;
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

    private void OnStagePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (Environment.TickCount64 < _pinchVolumeSuppressUntil) return;
        var delta = e.GetCurrentPoint(StageHost).Properties.MouseWheelDelta;
        var step = delta > 0 ? 5 : -5;
        var v = Math.Clamp((_engine?.Volume ?? CoreSvc.Settings.PlayerVolume) + step, 0, 100);
        _engine?.SetVolume(v);
        if (v > 0 && _engine?.IsMuted == true) _engine.SetMuted(false);
        CoreSvc.Settings.PlayerVolume = v;
        CoreSvc.Settings.Save();
        UpdateVolumeIconVisual();
        ShowOsd($"音量 {v}%", v == 0 ? "\uE74F" : "\uE767");
        e.Handled = true;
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
                else if (_isFillWindow) ToggleFillWindow();
                else Close();
                e.Handled = true;
                break;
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

        AnnouncementText.Text = "欢迎来到直播间！今晚 20:00 实机试玩新章节，欢迎发弹幕互动提问。";
        AnnouncementExpander.Visibility = Visibility.Visible;
        WsStatusText.Text = "已连接 · 实时更新";
        QualityText.Text = "原画";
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
