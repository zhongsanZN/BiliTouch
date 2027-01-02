using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Pages;
using BiliTouch.WinUI.Playback;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using IOPath = System.IO.Path;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView : UserControl, IDisposable
{
    private static readonly Color LikeRed = Color.FromArgb(255, 0xF4, 0x3F, 0x5E);
    private static readonly Color CoinGold = Color.FromArgb(255, 0xF5, 0x9E, 0x0B);
    private static readonly Color FavBlue = Color.FromArgb(255, 0x3B, 0x82, 0xF6);

    private MpvSwapChainEngine? _engine;
    private DispatcherTimer? _uiTimer;
    private DispatcherTimer? _historyTimer;
    private DispatcherTimer? _hudTimer;
    private DispatcherTimer? _controlAutoHideTimer;
    private DispatcherTimer? _touchHoldTimer;
    private DispatcherTimer? _tripleHoldTimer;
    private DispatcherTimer? _favHoldTimer;
    private DispatcherTimer? _skipNoticeTimer;
    private DispatcherTimer? _bufferingDelayTimer;
    private string? _customLoadingText;
    private bool _softStallBuffering;
    private double _lastProgressPosSec = -1;
    private long _lastProgressRenderedFrames = -1;
    private long _progressStallStartTick;
    private long _lastBufferingLabelRefreshTick;

    private VideoDetail? _detail;
    private string _activeBvid = "";
    private long _activeCid;
    private long _activeAid;
    private long _activeEpId;
    private string _activeRedirectUrl = "";
    private int _activeQn = 80;
    private string? _activeVideoUrl;
    private string? _activeAudioUrl;
    private readonly List<string> _activeStreamBackups = new();
    private readonly List<string> _activeAudioBackups = new();
    private int _activeStreamBackupIndex;
    private int _activeStreamTotalBackups;
    private double _activeStreamStartSec;
    private int _activeStreamSessionGen;
    private int _activeStreamMyGen;
    private string _activeStreamReferer = "";
    private List<(int qn, string desc)> _availableQualities = new();
    private List<AudioTrack> _availableAudioTracks = new();
    private VideoCodecPreference? _actualCodec;
    private AudioQuality _actualAudioQuality = AudioQuality.Auto;
    private List<SubtitleTrack> _subtitleTracks = new();
    private IReadOnlyList<SubtitleCue> _activeSubCues = Array.Empty<SubtitleCue>();
    private string _activeSubtitleKey = "";
    private List<SponsorSegment> _sponsorSegments = new();
    private readonly HashSet<string> _skippedSponsors = new();
    private double _lastSkipFromSec = -1;

    private enum PlayerLayoutMode { Split, Web, Portrait, TabletPortrait }

    private bool _isLiked;
    private int _coinCount;
    private bool _isFav;
    private bool _isWatchLater;
    private bool _isFollowing;
    private bool _listenMode;
    private DateTime _listenStartedAt;
    private bool _embeddedMode;
    private PlayerLayoutMode _mountedLayout = PlayerLayoutMode.Split;
    private bool _portraitWebOverride;
    private bool CanSwitchPortrait => CoreSvc.Settings.PortraitVideoOptimization && !_listenMode &&
        _detectedVideoWidth>0 && _detectedVideoHeight>_detectedVideoWidth*1.05;
    internal string IslandLayout => _mountedLayout.ToString();
    internal double IslandRadius => _mountedLayout==PlayerLayoutMode.Web && _webDockProgress>=.5 ? 12 : 0;
    private Window? _hostWindow;
    private int _detectedVideoWidth;
    private int _detectedVideoHeight;
    private bool _videoSizeFromMetadata;
    private string _preboundDetailBvid = "";
    private double _lastLayoutRootW;
    private double _lastLayoutRootH;
    private bool _miniControlsVisible = true;
    private bool _pointerOverMiniOverlay;

    // ---- 120Hz 网页布局跟手缩放停靠状态（1:1 对齐 WPF PlayerWindow.WebLayout.cs） ----
    private double _webDockProgress;
    private double _webDockVelocity;
    private double _webDockTarget;
    private bool _webTracking;
    private bool _webSettling;
    private bool _webFrameAttached;
    private long _webLastScrollMs;
    private long _webLastFrameTicks;
    private double _webCachedLeftW;
    private double _webCachedInlineH;
    private double _webCachedDockY = 188;
    private double _webAnchorLayoutGap;
    private double _lastWebCornerRadius = -1;
    private readonly CompositeTransform _webVideoTransform = new();
    private readonly RectangleGeometry _bodyClip = new();

    // ---- 120Hz 金标联盟「一镜到底」全场景共享元素展开状态 ----
    private string? _pendingSeamlessBvid;
    private bool _seamlessRunning;
    private bool _seamlessFadingOut;
    private bool _seamlessFrameAttached;
    private bool _seamlessHasBackdropImg;
    private int _seamlessHoldFrames;
    private double _seamlessProgress;
    private double _seamlessVelocity;
    private double _seamlessOmega = SpringMotion.HyperOmegaContainer;
    private double _seamlessStartRadius = 8.0;
    private double _seamlessEndRadius;
    private double _seamlessLastHeroRadius = -1;
    private Windows.Foundation.Rect _seamlessStartRect;
    private Windows.Foundation.Rect _seamlessEndRect;
    private Windows.Foundation.Rect _seamlessCurrentRect;
    private Windows.Foundation.Rect _seamlessShellStartRect;
    private Windows.Foundation.Rect _seamlessShellEndRect;
    private WinUiSeamlessTransition.SeamlessAnchor? _returnAnchor;
    private ImageSource? _currentCoverImage;
    private string? _currentCoverUrl;
    private long _seamlessLastFrameTicks;
    private long _seamlessFadeStartTicks;
    private long _seamlessStartedAtMs;
    private bool _isFillWindow;
    private bool _isFullscreen;
    private bool _isPip;
    private bool _isPinnedTop;
    private bool _autoPlayNext = true;
    private WinUiSmtcBridge? _smtc;
    private bool _updatingSlider;
    private bool _seekingByDrag;
    private bool _pointerOverControlBar;
    private bool _flyoutOpen;
    private bool _danmakuInputFocused;
    private bool _sendingDanmaku;
    private uint _dmSendColor = 0xFFFFFFu;
    private int _dmSendMode = 1;
    private int _dmSendFontSize = 25;
    private Flyout? _dmStyleFlyout;
    private Flyout? _dmKaomojiFlyout;
    private Flyout? _compactDmFlyout;
    private bool _controlBarVisible = true;
    private int _playbackSessionGen;
    private int _streamGen;
    private int _seamlessRetryCount;
    private List<SeasonEpisode>? _seasonEpisodes;
    private int _sideTab;
    private bool _syncingSideTabs;
    private int _commentSort = 3;
    private ApiClient.VideoCommentCursor? _commentCursor;
    private readonly HashSet<long> _commentRpids = new();
    private int _commentLoadGen;
    private bool _commentsLoadingMore;
    private long _replyRoot;
    private long _replyParent;
    private bool _commentsLoaded;
    private bool _descExpanded;
    private bool _descFoldable;
    private bool _descUserToggled;
    private PlayerLayoutMode? _lastNonFullscreenLayout;
    private bool _pagesExpanded = true;
    private bool _seasonExpanded = true;
    private bool _disposed;

    // ---- 1:1 触屏 / 触控板 / 鼠标 / 键盘手势状态 ----
    private readonly Dictionary<uint, Windows.Foundation.Point> _activeTouches = new();
    private PlayerTouchSession? _touchSession;
    private uint _touchPointerId;
    private Pointer? _capturedTouchPointer;
    private long _touchStartPosMs;
    private int _touchStartVolume;
    private double _touchBrightness = 1.0;
    private double _touchStartBrightness = 1.0;
    private long _touchLastTapTick;
    private Windows.Foundation.Point _touchLastTapPt;
    private bool _touchIsDoubleTap;
    private DispatcherTimer? _touchTapTimer;
    private bool _pinchActive;
    private bool _pinchSessionLocked;
    private double _pinchStartDist;
    private bool _pinchTriggered;
    private long _pinchVolumeSuppressUntil;

    // 鼠标左键单击/双击/长按 2x 状态（按 WPF 历史规范，已彻底移除右键快进与右键铺满）
    private bool _mouseLeftDown;
    private long _mouseLastClickTick;
    private Windows.Foundation.Point _mouseLastClickPt;
    private bool _mouseDoubleHandled;
    private DispatcherTimer? _mouseSingleClickTimer;

    // 倍速长按（触屏长按 / 鼠标左键长按 / Right 方向键长按）
    private double _preHoldRate = 1.0;
    private bool _holdSpeedActive;
    private bool _rightKeyDown;
    private bool _rightKeyFastForward;
    private DispatcherTimer? _rightKeyHoldTimer;

    // 普通滚轮音量累加；Ctrl+滚轮独立缩放画面
    private int _wheelAccum;

    // 精密触控板 / 传统横向滚轮：视频区细粒度拖拽进度 + 信息栏双页跟手切换
    private long _ptpVideoStartMs;
    private long _ptpVideoTargetMs;
    private double _ptpVideoProgress;
    private bool _ptpVideoActive;
    private int _legacyHWheelRegion; // 0=None, 1=Video, 2=Info
    private int _legacyHWheelAccum;
    private DispatcherTimer? _legacyHWheelIdle;

    private bool _tripleTriggered;
    private bool _coinOrTripleBusy;
    private Func<bool>? _holdStillCurrent;
    private Func<bool>? _favHoldStillCurrent;

    private Func<bool> CaptureInteraction()
    {
        var generation = _playbackSessionGen;
        var account = CoreSvc.Session.CaptureAccount();
        return () => !_disposed && generation == _playbackSessionGen && account.IsCurrent;
    }

    private bool _favHeld;
    private bool _favBusy;
    private WinUiHorizontalSwipe? _sideSwipe;
    private int _wavePhase;

    public FrameworkElement DragBar => PlayerTopBar;
    internal const double CaptionHeightDip = 52;
    internal FrameworkElement HomeAction => IslandHome;
    public FrameworkElement TopActionsElement => TopRightActions;
    internal FrameworkElement NavigationElement => PlayerNavigation;
    public WindowButtonsControl WindowButtons => PlayerWindowButtons;

    public event Action? EmbeddedBackRequested;
    public event Action? WindowCloseRequested;
    public event Action<bool>? FullscreenToggleRequested;
    public event Action<bool>? PipToggleRequested;
    public event Action<bool>? PinTopToggleRequested;

    public PlayerView()
    {
        InitializeComponent();
        FullTitleTip.Attach(TopTitleText);
        FullTitleTip.Attach(TopPartText);
        CoreSvc.Session.AccountChanged += OnVideoHistoryAccountChanged;
        ActionReaction.AttachTyping(CommentInput, TypingSlot);
        PlayerTopBar.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Owner?.SyncBrandDomains());
        MuteBrand.PlaybackChanged += playing =>
        {
            GestureHudGlyph.Opacity = playing ? 0 : 1;
            if (playing) MuteBrandHost.Visibility = Visibility.Visible;
        };
        SetupIslands();
        WinUiWheelScroll.SetExcluded(VideoStage, true);
        WinUiWheelScroll.SetExcluded(IslandHome, true);

        DanmakuGlyphPath.Data = BiliIcons.ParseGeometry(BiliIcons.DanmakuPath);
        DanmakuOffSlash.Data = BiliIcons.ParseGeometry(BiliIcons.DanmakuOffSlashPath);
        ShareIconPath.Data = BiliIcons.ParseGeometry(BiliIcons.SharePath);

        _sideSwipe = WinUiHorizontalSwipe.Install(
            SideSwipeHost,
            new UIElement[] { IntroScroll, SecondaryPaneHost },
            () => _sideTab,
            SelectSideTab,
            SideTabsRow,
            OnSideTabSwipeProgress,
            autoRegisterTouchpad: false);

        SideTabIntro.IsChecked = true;
        UpdateCommentSortButtons();
        SyncLocalScaleRegistration();

        UserStateBus.Instance.SubscribeFollow(this, static (p, e) =>
        {
            if (!p._disposed && p._detail != null && p._detail.OwnerMid == e.Mid)
            {
                p._isFollowing = e.Followed;
                p.UpdateInteractionButtons();
            }
        });

        // WinUI 3 Button 会内部吞掉 PointerPressed/Released，必须用 handledEventsToo=true 挂载长按监听（点赞三连 / 长按收藏选夹）
        BtnLike.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnLikePointerPressed), true);
        BtnLike.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnLikePointerReleased), true);
        BtnLike.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnLikePointerReleased), true);
        BtnLike.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnLikePointerReleased), true);

        BtnFav.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnFavPointerPressed), true);
        BtnFav.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnFavPointerReleased), true);
        BtnFav.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnFavPointerReleased), true);
        BtnFav.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnFavPointerReleased), true);

        // 视频简介：触屏长按 / 鼠标右键自动复制完整简介（保持 ManipulationMode=System，绝不影响竖滑/横切）
        WinUiQuickCopyHelper.Attach(
            DetailDescHost,
            () => _detail?.Desc?.Trim(),
            label: "视频简介",
            onFeedback: msg => ShowHud(msg, "\uE8C8"));
        DetailDescText.TimestampClicked += sec =>
        {
            if (_disposed || _engine == null) return;
            var dur = _engine.Duration.TotalSeconds;
            if (dur > 0 && sec > dur) sec = Math.Max(0, dur - 1);
            SeekByUser(TimeSpan.FromSeconds(sec));
            _engine.Danmaku.ResetClock(sec);
            ShowHud($"空降至 {FormatTime(TimeSpan.FromSeconds(sec))}", "\uE768");
        };

        Loaded += OnLoaded;
    }

    private double ActiveSideScaleFactor => _embeddedMode ? 1.0 : WinUiScale.Factor;

    private void SyncLocalScaleRegistration()
    {
        if (_embeddedMode)
        {
            // 平板内嵌模式下 MainWindow.UiScaleHost 已统一缩放整棵树，严禁叠加双重缩放
            WinUiScale.Unregister(SidePanelScaleHost);
            WinUiScale.Unregister(WebCommentsScaleHost);
            SidePanelScaleHost.ScaleFactor = 1.0;
            WebCommentsScaleHost.ScaleFactor = 1.0;
        }
        else
        {
            // 桌面独立窗：软件缩放仅作用于右侧 400px 信息栏与网页评论流，绝不挤占视频播放区
            WinUiScale.Register(SidePanelScaleHost);
            WinUiScale.Register(WebCommentsScaleHost);
        }
    }

    public void AttachWindowChrome(Window window)
    {
        _hostWindow = window;
        PlayerWindowButtons.AttachWindow(window);
        PlayerWindowButtons.Visibility = Visibility.Visible;
        SyncLocalScaleRegistration();
        EnsureSmtcAttached();
    }

    public void SetHostWindow(Window window)
    {
        _hostWindow = window;
        if (_engine != null && window != null)
            _engine.SetHostWindowHandle(WinRT.Interop.WindowNative.GetWindowHandle(window));
        EnsureSmtcAttached();
    }

    public void RefreshDisplayMetrics() => _engine?.RefreshDisplayMetrics();

    public void SetEmbeddedMode(bool embedded)
    {
        _embeddedMode = embedded;
        IslandStrip.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        FitIslandHeader(LayoutRoot.ActualWidth);
        BtnEmbeddedBack.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
        BtnPinTop.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        PlayerWindowButtons.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        SyncLocalScaleRegistration();
        ApplyLayoutMode();
    }

    public void SetFullscreenUi(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        if (isFullscreen) CloseCommentPicture();
        var hideChrome = _isFullscreen || _isPip;
        TopBarRow.Height = hideChrome ? new GridLength(0) : new GridLength(CaptionHeightDip);
        PlayerTopBar.Visibility = hideChrome ? Visibility.Collapsed : Visibility.Visible;
        FullscreenGlyph.Text = isFullscreen ? "\uE73F" : "\uE92D";
        ApplyLayoutMode();
        UpdateCommentFloatingChromeVisibility();
    }

    public void SetPipUi(bool isPip)
    {
        if (isPip) ResetVideoZoom();
        _isPip = isPip;
        PipTools.Visibility=isPip ? Visibility.Visible : Visibility.Collapsed;
        if (isPip) CloseCommentPicture();
        var hideChrome = _isFullscreen || _isPip;
        TopBarRow.Height = hideChrome ? new GridLength(0) : new GridLength(CaptionHeightDip);
        PlayerTopBar.Visibility = hideChrome ? Visibility.Collapsed : Visibility.Visible;
        ApplyLayoutMode();
        UpdateCommentFloatingChromeVisibility();
    }

    private void EnsureSmtcAttached()
    {
        // Offline audit clips must not take over the user's system media controls.
        if (App.IsAutomatedMode && Environment.GetEnvironmentVariable("BILITOUCH_ISLAND_PROBE")!=null) return;
        if (_disposed || _hostWindow == null) return;
        try
        {
            if (_smtc == null)
            {
                _smtc = new WinUiSmtcBridge(DispatcherQueue);
                _smtc.PlayRequested += () => { if (!_disposed) _engine?.Play(); };
                _smtc.PauseRequested += () => { if (!_disposed) _engine?.Pause(); };
                _smtc.StopRequested += () => { if (!_disposed) _engine?.Pause(); };
                _smtc.NextRequested += () => { if (!_disposed) PlayNextEpisode(forceAdvance: true); };
                _smtc.PreviousRequested += () => { if (!_disposed) PlayPreviousEpisode(); };
            }
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_hostWindow);
            if (hwnd != 0) _smtc.Attach(hwnd);
        }
        catch { }
    }

    private void SyncSmtcMetadata()
    {
        EnsureSmtcAttached();
        if (_smtc == null) return;

        var title = _detail?.Title;
        if (string.IsNullOrWhiteSpace(title)) title = TopTitleText.Text;
        var artist = _detail?.Owner ?? AuthorNameText.Text;
        var cover = _detail?.Pic ?? _currentCoverUrl;

        var (canPrev, canNext) = GetEpisodeNavigationAvailability();
        _smtc.UpdateMetadata(title, artist, cover, canNext, canPrev);
    }

    private (bool canPrev, bool canNext) GetEpisodeNavigationAvailability()
    {
        if (_watchLater is { } queue)
        {
            var part = _detail?.Pages.FindIndex(p => p.Cid == _activeCid) ?? -1;
            return (part > 0 || queue.Adjacent(_activeBvid, -1) != null,
                (part >= 0 && part + 1 < _detail!.Pages.Count) || queue.Adjacent(_activeBvid, 1) != null);
        }
        if (_detail != null && _detail.Pages.Count > 1)
        {
            var idx = _detail.Pages.FindIndex(p => p.Cid == _activeCid);
            if (idx >= 0) return (idx > 0, idx + 1 < _detail.Pages.Count);
        }
        if (_seasonEpisodes is { Count: > 1 } eps && !string.IsNullOrEmpty(_activeBvid))
        {
            var sIdx = eps.FindIndex(ep => string.Equals(ep.Bvid, _activeBvid, StringComparison.OrdinalIgnoreCase));
            if (sIdx >= 0) return (sIdx > 0, sIdx + 1 < eps.Count);
        }
        return (false, false);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingChanged;
        CoreSvc.Settings.LayoutChanged += OnLayoutSettingChanged;
        CoreSvc.Settings.VideoEnhancementChanged -= OnVideoEnhancementSettingChanged;
        CoreSvc.Settings.VideoEnhancementChanged += OnVideoEnhancementSettingChanged;
        CoreSvc.Settings.ColorSettingsChanged -= OnColorSettingsChanged;
        CoreSvc.Settings.ColorSettingsChanged += OnColorSettingsChanged;
        CoreSvc.Settings.AudioSettingsChanged -= OnAudioSettingsChanged;
        CoreSvc.Settings.AudioSettingsChanged += OnAudioSettingsChanged;
        WinUiThemeManager.SkinChanged -= RefreshSkinSurfaces;
        WinUiThemeManager.SkinChanged += RefreshSkinSurfaces;
        WinUiThemeManager.ThemeChanged -= RefreshSkinSurfaces;
        WinUiThemeManager.ThemeChanged += RefreshSkinSurfaces;
        RefreshSkinSurfaces();
        ApplyLayoutMode();
        UpdateEnhancementButtonVisual();
        _dmSendColor = CoreSvc.Settings.DanmakuSendColor;
        _dmSendMode = CoreSvc.Settings.DanmakuSendMode;
        _dmSendFontSize = CoreSvc.Settings.DanmakuSendFontSize;
        UpdateDanmakuStyleVisual();
        SelectSideTab(_sideTab);
        MoveSideTabIndicator(animate: false);

        // 若存在待播放的「一镜到底」共享元素锚点，首帧同步就位并起飞动画，再异步初始化 libmpv，彻底消除首帧错位与黑闪！
        if (!string.IsNullOrEmpty(_pendingSeamlessBvid))
        {
            if (LayoutRoot.ActualWidth > 64 && XamlRoot != null)
                TryStartPendingSeamlessEntry();
            else
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, TryStartPendingSeamlessEntry);
        }
        else
        {
            EnsureEngineInitialized();
        }

        EnsurePlaybackTimersRunning();
        if (_controlAutoHideTimer == null)
        {
            _controlAutoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
            _controlAutoHideTimer.Tick += (_, _) =>
            {
                _controlAutoHideTimer.Stop();
                if (!_pointerOverControlBar && !_flyoutOpen && !_danmakuInputFocused && !_seekingByDrag && _engine?.State == PlaybackState.Playing && !_listenMode)
                    SetControlBarVisible(false);
            };
        }
    }

    /// <summary>
    /// 确保播放定时任务（220ms 字幕/SponsorBlock/听视频/诊断刷新 + 15s 观看历史心跳）处于运行态。
    /// 桌面独立播放器热复用时不会再次触发 OnLoaded，因此在每次起播时必须显式重启被 ResetForReuse 停止的定时器。
    /// </summary>
    private void EnsurePlaybackTimersRunning()
    {
        if (_disposed) return;
        if (_uiTimer == null)
        {
            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _uiTimer.Tick += OnUiTick;
        }
        if (!_uiTimer.IsEnabled) _uiTimer.Start();

        if (_historyTimer == null)
        {
            _historyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _historyTimer.Tick += (_, _) => ReportCurrentHistory();
        }
        if (!_historyTimer.IsEnabled) _historyTimer.Start();
    }

    private void DetachAndDisposeEngine(bool background)
    {
        var eng = _engine;
        _engine = null;
        if (eng == null) return;
        eng.PositionChanged -= OnPositionChanged;
        eng.DurationChanged -= OnDurationChanged;
        eng.StateChanged -= OnStateChanged;
        eng.VideoSizeChanged -= OnEngineVideoSizeChanged;
        eng.FirstFramePresented -= OnFirstFramePresented;
        eng.ErrorOccurred -= OnErrorOccurred;
        eng.EndReached -= OnEndReached;
        if (background) eng.DisposeInBackground();
        else eng.Dispose();
    }

    private void EnsureEngineInitialized()
    {
        if (_disposed) return;
        if (_engine != null && _engine.IsInitialized) return;
        DetachAndDisposeEngine(background: true);
        MpvSwapChainEngine? created = null;
        try
        {
            created = new MpvSwapChainEngine();
            var hostHwnd = _hostWindow != null ? WinRT.Interop.WindowNative.GetWindowHandle(_hostWindow) : IntPtr.Zero;
            created.AttachPanel(VideoSwapChainPanel, DispatcherQueue, CurrentMonitorDpiScale(), hostHwnd);
            _engine = created;
            if (_islandParked) created.SetParked(true);
            _engine.PositionChanged += OnPositionChanged;
            _engine.DurationChanged += OnDurationChanged;
            _engine.StateChanged += OnStateChanged;
            _engine.VideoSizeChanged += OnEngineVideoSizeChanged;
            _engine.FirstFramePresented += OnFirstFramePresented;
            _engine.ErrorOccurred += OnErrorOccurred;
            _engine.EndReached += OnEndReached;
            ApplyEndMode(_watchLater == null ? CoreSvc.Settings.PlayEndMode : 0, persist: false);
            _engine.SetVolume(CoreSvc.Settings.PlayerVolume);
            ApplyEnhancementFromSettings();
            _engine.Danmaku.ApplySettings(CoreSvc.Settings);
            UpdateDanmakuIconVisual();
            UpdateVolumeIconVisual();
        }
        catch (Exception ex)
        {
            _engine = null;
            try { created?.DisposeInBackground(); } catch { }
            CoreHost.ReportError(ex);
            ShowHud($"播放器初始化失败：{ex.Message}", "\uE783");
        }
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

    private void OnEnhancementToggleClick(object sender, RoutedEventArgs e)
    {
        var s = CoreSvc.Settings;
        if (!s.ExperimentalVideoEnhancement)
        {
            s.UpdateVideoEnhancement(experimental: true, active: true);
        }
        else
        {
            s.UpdateVideoEnhancement(active: !s.VideoEnhancementActive);
        }
        ApplyEnhancementFromSettings();
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        ShowHud(active ? $"画质增强已开启（{_engine?.EnhancementSummary ?? "GPU 超分锐化"}）" : "画质增强已关闭", "\uE790");
    }

    private void UpdateEnhancementButtonVisual()
    {
        if (BtnEnhancement == null || EnhancementBtnText == null) return;
        var s = CoreSvc.Settings;
        var stageW = VideoStageHost.ActualWidth;
        var showBtn = (s.ExperimentalVideoEnhancement || (_engine?.IsEnhancementActive ?? false)) && (stageW <= 0 || stageW >= 540);
        BtnEnhancement.Visibility = showBtn ? Visibility.Visible : Visibility.Collapsed;
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        var mode = SettingsStore.NormalizeVideoEnhancementMode(s.VideoEnhancementMode);
        EnhancementBtnText.Text = !active
            ? "增强"
            : mode == "NVIDIA_VSR" || (mode == "显卡硬件VSR" && _engine?.GpuVendorId == 0x10DE)
                ? "RTX超分"
                : mode == "INTEL_VSR" || (mode == "显卡硬件VSR" && _engine?.GpuVendorId == 0x8086)
                    ? "Intel超分"
                    : "增强·开";
        EnhancementBtnText.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        EnhancementBtnText.Foreground = active
            ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush ?? new SolidColorBrush(Microsoft.UI.Colors.DeepPink))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        ToolTipService.SetToolTip(BtnEnhancement, _engine?.EnhancementSummary ?? (active ? "视频画质增强：已开启" : "视频画质增强：已关闭"));
    }

    private bool _skinRefreshQueued;

    private void RefreshSkinSurfaces()
    {
        if (_disposed || _skinRefreshQueued) return;
        _skinRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _skinRefreshQueued = false;
            if (_disposed) return;
            TopBarSkinSurface.UpdateVisibilityAndInvalidate();
            SidePanelSkinSurface.UpdateVisibilityAndInvalidate();
            WebLeftSkinSurface.UpdateVisibilityAndInvalidate();
            PicturePaneSkinSurface.UpdateVisibilityAndInvalidate();
        });
    }

    public void RefreshLayoutAfterPreRenderGeometry()
    {
        if (_disposed) return;
        ApplyLayoutMode();
        RefreshSkinSurfaces();
    }

    public void PrepareSeamlessHandoffCover(ImageSource? coverImage, string? coverUrl, int videoWidth, int videoHeight)
    {
        _videoSizeFromMetadata = false;
        _preboundDetailBvid = "";
        if (videoWidth > 0 && videoHeight > 0)
        {
            _detectedVideoWidth = videoWidth;
            _detectedVideoHeight = videoHeight;
        }
        else if (coverImage is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bs &&
                 bs.PixelWidth > 0 && bs.PixelHeight > bs.PixelWidth * 1.05)
        {
            _detectedVideoWidth = bs.PixelWidth;
            _detectedVideoHeight = bs.PixelHeight;
        }
        else
        {
            _detectedVideoWidth = 0;
            _detectedVideoHeight = 0;
        }
        ShowLoadingPoster(coverImage, coverUrl);
        HideLoadingOverlay();
        RefreshSkinSurfaces();
        ApplyLayoutMode();
    }

    /// <summary>
    /// 在播放器窗口仍处于 DWMWA_CLOAK 隐身期间提前应用刚抵达的稿件元数据与权威宽高（特别是竖屏视频 9:16），
    /// 让布局模式（Portrait/Web/Split）与右栏信息在揭幕前一次性落位，揭幕后零重排、零跳动！
    /// </summary>
    public void ApplyPreloadedDetailWhileCloaked(VideoDetail detail)
    {
        if (_disposed || detail == null || (ReferenceEquals(_detail, detail) && _preboundDetailBvid == detail.Bvid)) return;
        BeginMediaChange();
        ResetCommentsForVideo();
        _detail = detail;
        _activeAid = detail.Aid;
        if (detail.VideoWidth > 0 && detail.VideoHeight > 0)
            UpdateDetectedVideoSize(detail.VideoWidth, detail.VideoHeight, fromMetadata: true);
        BindDetailMetadata(detail);
        _preboundDetailBvid = detail.Bvid ?? "";
    }

    // 仅供本次点击使用。取流与入场并行，真正打开媒体仍等窗口交接完成。
    public sealed class InitialStream
    {
        private readonly record struct Selection(string Video, long Cid, long Episode, int Quality,
            AudioQuality Audio, VideoCodecPreference Codec, string? Account);

        private static Selection Select(string video, long cid, long episode, int quality) =>
            new(video, cid, episode, quality, CoreSvc.Settings.PreferredAudioQuality,
                CoreSvc.Settings.PreferredVideoCodec, CoreSvc.Session.HasLogin ? CoreSvc.Session.Current.DedeUserID : null);

        private Selection _selection;
        internal Task<(bool ok, string? err, string? url, List<string> backups, long durationMs,
            List<(int qn, string label)> qualities, int actualQn, string? audioUrl, DashStreams? remux,
            List<AudioTrack> audioTracks, AudioQuality actualAudio, VideoCodecPreference? actualCodec)>? Pending { get; private set; }

        internal bool Matches(string video, long cid, long episode, int quality) =>
            Pending != null && _selection == Select(video, cid, episode, quality);

        internal async Task PrepareAsync(Task<(bool ok, string? err, VideoDetail? data)> detail,
            string video, long cid, long episode, Func<bool> current)
        {
            try
            {
                var result = await detail;
                if (!result.ok || result.data is not { } d || !current()) return;
                if (cid <= 0) cid = d.Cid;
                if (episode <= 0 && d.RedirectEpId > 0) episode = d.RedirectEpId;
                if (cid <= 0 && episode <= 0) return;
                var s = _selection = Select(video, cid, episode, CoreSvc.Settings.PreferredQualityQn);
                Pending = episode > 0
                    ? CoreSvc.Api.GetPgcPlayUrlAsync(episode, cid, s.Quality, s.Audio, s.Codec)
                    : CoreSvc.Api.GetPlayUrlAsync(video, cid, s.Quality, s.Audio, s.Codec);
                await Pending;
            }
            catch { Pending = null; } // 应用原有错误处理，取消的转场不泄漏未观察的异常。
        }
    }

    public Task PlayBvidAsync(
        string bvid,
        string? title = null,
        long cid = 0,
        long epId = 0,
        Task<(bool ok, string? err, VideoDetail? data)>? preloadedDetail = null,
        bool skipInternalMorph = false, BiliTouch.Models.MessageNotification? notice = null, InitialStream? initial = null,
        WatchLaterQueue? queue = null)
    {
        if (_disposed) return Task.CompletedTask;
        ClearVideoHistory();
        return PlayInPlaceAsync(bvid, title, cid, epId, preloadedDetail, skipInternalMorph, notice, initial, queue);
    }

    private async Task PlayInPlaceAsync(
        string bvid,
        string? title = null,
        long cid = 0,
        long epId = 0,
        Task<(bool ok, string? err, VideoDetail? data)>? preloadedDetail = null,
        bool skipInternalMorph = false, BiliTouch.Models.MessageNotification? notice = null, InitialStream? initial = null,
        WatchLaterQueue? queue = null, VideoReturn? previous = null)
    {
        if (_disposed) return;
        var sourceAccount = CurrentAccountVersion;
        if (previous != null && previous.AccountVersion != sourceAccount) return;
        _offlineSource = null;
        RelatedStack.Children.Clear();
        SetWatchLaterQueue(queue);
        if (previous?.QueueCursor is { } cursor) _laterCursor = cursor.Snapshot();
        _laterCursor?.Enter(bvid);
        RestoreReturnEndMode(previous);
        BeginMediaChange();
        var sessionGen = ++_playbackSessionGen;
        BeginVideoSource(sessionGen, sourceAccount, previous);
        EnsurePlaybackTimersRunning();

        var alreadyPrebound = skipInternalMorph && !string.IsNullOrWhiteSpace(bvid)
            && string.Equals(_preboundDetailBvid, bvid, StringComparison.OrdinalIgnoreCase);
        if (_activeBvid!=bvid) _portraitWebOverride=false;
        _activeBvid = bvid ?? "";
        var source = WinUiSeamlessTransition.CurrentAnchor;
        _returnAnchor = source?.Bvid == _activeBvid && source.SourceWindow?.TryGetTarget(out var origin) == true &&
            origin == WinUiSeamlessTransition.MainWindow ? source : null;
        _activeCid = cid;
        _activeEpId = epId;
        _activeRedirectUrl = "";
        ClearStreamFailoverState();
        _seasonEpisodes = null;
        if (!alreadyPrebound)
        {
            _detail = null;
            _preboundDetailBvid = "";
        }
        if (!skipInternalMorph)
        {
            _videoSizeFromMetadata = false;
            _detectedVideoWidth = 0;
            _detectedVideoHeight = 0;
        }
        _isLiked = false;
        _coinCount = 0;
        _isFav = false;
        _isWatchLater = queue != null;
        _isFollowing = false;
        _subtitleTracks.Clear();
        _activeSubCues = Array.Empty<SubtitleCue>();
        _activeSubtitleKey = "";
        _engine?.Danmaku.SetSubtitleText("");
        _sponsorSegments.Clear();
        _skippedSponsors.Clear();
        SponsorMarks.Children.Clear();
        EndOverlay.Visibility = Visibility.Collapsed;
        HideErrorOverlay();
        if (!alreadyPrebound) ResetCommentsForVideo();
        else UpdateCommentCount(_detail?.ReplyTotal);

        if (!alreadyPrebound)
        {
            var fallbackTitle = !string.IsNullOrWhiteSpace(bvid) ? $"正在加载 {bvid}..." : $"正在加载 ep{epId}...";
            TopTitleText.Text = string.IsNullOrWhiteSpace(title) ? fallbackTitle : title;
            DetailTitleText.Text = TopTitleText.Text;
            ListenOverlayTitle.Text = TopTitleText.Text;
            TopPartText.Text = "";
        }

        // 1. 若已在实时主窗口完成一镜到底交接（skipInternalMorph），保持 LoadingPoster 无缝承接直至首帧出画；
        //    否则（如播放器内点相关推荐）启动窗内轻盈共享元素飞跃。
        var pendingAnchor = skipInternalMorph || string.IsNullOrWhiteSpace(_activeBvid) ? null : WinUiSeamlessTransition.PeekPending(_activeBvid);
        if (pendingAnchor != null)
        {
            _seamlessRetryCount = 0;
            ArmSeamlessEntry(_activeBvid, pendingAnchor);
            HideLoadingOverlay();
        }
        else if (skipInternalMorph)
        {
            _pendingSeamlessBvid = null;
            HideLoadingOverlay();
        }
        else
        {
            _pendingSeamlessBvid = null;
            ShowLoadingOverlay("正在加载视频…");
        }

        try
        {
            // 2. 并行/复用预拉稿件元数据（纯 ep_id 无 BV 的番剧剧集跳过 UGC view 接口直接走 PGC 播放链路）
            bool ok = false;
            string? err = null;
            VideoDetail? detail = null;
            if (!string.IsNullOrWhiteSpace(_activeBvid))
            {
                (ok, err, detail) = preloadedDetail != null
                    ? await preloadedDetail
                    : await CoreSvc.Api.GetVideoAsync(_activeBvid);
                if (!IsCurrentVideoSource(sessionGen)) return;
            }

            if (!ok || detail == null)
            {
                // 番剧/影视剧集若持有 epId，即使 UGC 稿件元数据接口不可用仍可走 PGC 播放链路
                if (_activeEpId > 0)
                {
                    while (_seamlessRunning && !_seamlessFadingOut && !_disposed && sessionGen == _playbackSessionGen)
                    {
                        await Task.Delay(16);
                        if (!IsCurrentVideoSource(sessionGen)) return;
                    }
                    EnsureEngineInitialized();
                    if (_engine == null || !_engine.IsInitialized || !IsCurrentVideoSource(sessionGen)) return;
                    RestoreReturnEndMode(previous);
                    var streamOpened = await OpenStreamAsync(_activeBvid, _activeCid, CoreSvc.Settings.PreferredQualityQn, previous?.Position ?? 0, sessionGen);
                    if (!IsCurrentVideoSource(sessionGen)) return;
                    if (streamOpened && previous != null) PrepareVideoReturn(previous, sessionGen);
                    if (_activeCid > 0)
                        _ = LoadDanmakuAsync(_activeBvid, _activeCid, 0, sessionGen);
                    return;
                }

                StopSeamlessMorph(restoreUi: true);
                HideLoadingOverlay();
                if (!SkipUnavailableLater(err))
                {
                    ConsumeUnavailableVideoReturn(err);
                    ShowErrorOverlay("获取稿件信息失败", err ?? "未知错误");
                }
                return;
            }

            // 若窗内一镜到底仍在飞行，等到飞跃落位后再初始化 libmpv，彻底杜绝动画中段 D3D11/mpv 同步阻塞卡顿！
            while (_seamlessRunning && !_seamlessFadingOut && !_disposed && sessionGen == _playbackSessionGen)
            {
                await Task.Delay(16);
                if (!IsCurrentVideoSource(sessionGen)) return;
            }

            EnsureEngineInitialized();
            if (_engine == null || !_engine.IsInitialized || !IsCurrentVideoSource(sessionGen)) return;

            RestoreReturnEndMode(previous);
            _detail = detail;
            _activeAid = detail.Aid;
            if (_activeCid <= 0) _activeCid = detail.Cid;
            if (_activeEpId <= 0 && detail.RedirectEpId > 0) _activeEpId = detail.RedirectEpId;
            if (!string.IsNullOrWhiteSpace(detail.RedirectUrl)) _activeRedirectUrl = detail.RedirectUrl;

            // 优先使用当前分 P 的 dimension（多 P 视频每 P 宽高可能不同），其次稿件主 dimension，并锁定为元数据权威值
            var activePage = detail.Pages.FirstOrDefault(p => p.Cid == _activeCid);
            var metaW = activePage is { VideoWidth: > 0, VideoHeight: > 0 } ? activePage.VideoWidth : detail.VideoWidth;
            var metaH = activePage is { VideoWidth: > 0, VideoHeight: > 0 } ? activePage.VideoHeight : detail.VideoHeight;
            if (metaW > 0 && metaH > 0)
                UpdateDetectedVideoSize(metaW, metaH, fromMetadata: true);

            if (!alreadyPrebound)
                BindDetailMetadata(detail);
            _preboundDetailBvid = "";
            if (notice != null) _ = FocusNotificationAsync(notice);

            var partCid = _activeCid;
            // 明确回退到离开时的位置，避免云端历史覆盖本次定位。
            var ticket = previous == null ? _resumeTicket : (int?)null;
            var opened = await OpenStreamAsync(_activeBvid, partCid, CoreSvc.Settings.PreferredQualityQn, previous?.Position ?? 0, sessionGen, initial: initial);
            if (!IsCurrentVideoSource(sessionGen)) return;

            if (partCid == _activeCid)
            {
                int duration = activePage is { DurationSec: > 0 } ? activePage.DurationSec : detail.DurationSec;
                _ = LoadDanmakuAsync(_activeBvid, partCid, duration, sessionGen);
                _ = LoadSubtitlesAsync(_activeBvid, partCid, detail.Aid, sessionGen, ticket);
                _ = LoadSponsorBlockAsync(_activeBvid, partCid, sessionGen);
            }
            _ = LoadInteractionStateAsync(detail, sessionGen);
            _ = LoadEpisodesAsync(detail, sessionGen);
            if (previous != null)
            {
                if (opened) PrepareVideoReturn(previous, sessionGen);
            }
            else _ = LoadRelatedAsync(_activeBvid, sessionGen);
            if (notice == null && (_sideTab == 1 || _mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait))
                _ = LoadCommentsAsync(reset: true);
        }
        catch (Exception ex)
        {
            if (!IsCurrentVideoSource(sessionGen)) return;
            CoreHost.ReportError(ex);
            StopSeamlessMorph(restoreUi: true);
            HideLoadingOverlay();
            ShowErrorOverlay("视频起播异常", ex.Message);
        }
    }

    public async Task PlayLocalFileAsync(string path, string? title = null, bool muted = false, string? audioUri = null)
    {
        if (_disposed) return;
        ClearVideoHistory();
        RelatedStack.Children.Clear();
        SetWatchLaterQueue(null);
        BeginMediaChange();
        ++_playbackSessionGen;
        BeginVideoSource(_playbackSessionGen, CurrentAccountVersion, null);
        ResetCommentsForVideo();
        EnsurePlaybackTimersRunning();
        EnsureEngineInitialized();
        if (_engine == null || !_engine.IsInitialized) return;

        _activeBvid = "";
        _activeCid = 0;
        _activeAid = 0;
        _activeEpId = 0;
        _activeRedirectUrl = "";
        ClearStreamFailoverState();
        _detail = null;
        _seasonEpisodes = null;
        _subtitleTracks.Clear();
        _activeSubCues = Array.Empty<SubtitleCue>();
        _sponsorSegments.Clear();
        _skippedSponsors.Clear();
        SponsorMarks.Children.Clear();
        EndOverlay.Visibility = Visibility.Collapsed;
        HideErrorOverlay();
        TopTitleText.Text = title ?? IOPath.GetFileName(path);
        DetailTitleText.Text = TopTitleText.Text;
        ListenOverlayTitle.Text = TopTitleText.Text;
        DetailStatsText.Text = $"本地文件 · {path}";
        _engine.Danmaku.ClearAll();
        _engine.Danmaku.ResetClock(0);

        _awaitingStream = false;
        await _engine.OpenAsync(new MediaSourceRequest
        {
            VideoUri = path,
            AudioUri = audioUri,
            Title = TopTitleText.Text,
            InitialVolume = CoreSvc.Settings.PlayerVolume,
            InitialMuted = muted || Owner?.BackgroundMusic(this) == true,
            InitialRate = 1.0
        });
    }

    public Task PlayOfflineEntryAsync(OfflineEntry entry)
    {
        if (_disposed) return Task.CompletedTask;
        ClearVideoHistory();
        return PlayOfflineInPlaceAsync(entry);
    }

    private async Task PlayOfflineInPlaceAsync(OfflineEntry entry, VideoReturn? previous = null)
    {
        if (_disposed) return;
        var sourceAccount = CurrentAccountVersion;
        if (previous != null && previous.AccountVersion != sourceAccount) return;
        _offlineSource = entry;
        RelatedStack.Children.Clear();
        SetWatchLaterQueue(null);
        BeginMediaChange();
        var sessionGen = ++_playbackSessionGen;
        BeginVideoSource(sessionGen, sourceAccount, previous);
        EnsurePlaybackTimersRunning();
        EnsureEngineInitialized();
        if (_engine == null || !_engine.IsInitialized || !IsCurrentVideoSource(sessionGen)) return;
        RestoreReturnEndMode(previous);

        ResetCommentsForVideo();
        _detail = null;
        _activeBvid = entry.Bvid;
        _activeCid = entry.Cid;
        _activeEpId = 0;
        _activeRedirectUrl = "";
        ClearStreamFailoverState();
        string videoPath;
        string? audioPath = null;
        if (entry.IsExternalClientCache)
        {
            ShowLoadingOverlay("正在准备官方客户端离线缓存…");
            try
            {
                videoPath = await BilibiliClientCacheScanner.PreparePlayableMediaAsync(entry);
            }
            catch (Exception ex)
            {
                if (!IsCurrentVideoSource(sessionGen)) return;
                HideLoadingOverlay();
                CoreHost.ReportError(ex);
                ShowErrorOverlay("离线缓存无法播放", ex.Message);
                return;
            }
            if (!IsCurrentVideoSource(sessionGen)) return;
            HideLoadingOverlay();
        }
        else
        {
            videoPath = entry.FilePath;
        }
        if (!System.IO.File.Exists(videoPath))
        {
            HideLoadingOverlay();
            ShowErrorOverlay("离线缓存无法播放", "找不到原离线文件，请恢复文件后重试。");
            return;
        }

        _seasonEpisodes = null;
        _subtitleTracks.Clear();
        _activeSubCues = Array.Empty<SubtitleCue>();
        _sponsorSegments.Clear();
        _skippedSponsors.Clear();
        SponsorMarks.Children.Clear();
        EndOverlay.Visibility = Visibility.Collapsed;
        HideErrorOverlay();
        TopTitleText.Text = entry.Title;
        DetailTitleText.Text = entry.Title;
        ListenOverlayTitle.Text = entry.Title;
        DetailStatsText.Text = $"{entry.Author} · {entry.QualityText}（离线播放）";
        _engine.Danmaku.ClearAll();
        _engine.Danmaku.ResetClock(0);

        _awaitingStream = false;
        await _engine.OpenAsync(new MediaSourceRequest
        {
            VideoUri = videoPath,
            AudioUri = string.IsNullOrWhiteSpace(audioPath) ? null : audioPath,
            Title = entry.Title,
            StartPositionSeconds = previous?.Position ?? 0,
            InitialMuted = Owner?.BackgroundMusic(this) == true,
            InitialVolume = CoreSvc.Settings.PlayerVolume
        });
        if (!IsCurrentVideoSource(sessionGen)) return;

        if (previous != null && _engine.State != PlaybackState.Error) PrepareVideoReturn(previous, sessionGen);
        if (!string.IsNullOrWhiteSpace(entry.Bvid) && entry.Cid > 0)
        {
            _ = LoadDanmakuAsync(entry.Bvid, entry.Cid, entry.DurationSeconds, sessionGen);
            var (ok, _, det) = await CoreSvc.Api.GetVideoAsync(entry.Bvid);
            if (!IsCurrentVideoSource(sessionGen)) return;
            if (ok && det != null)
            {
                _detail = det;
                _activeAid = det.Aid;
                BindDetailMetadata(det);
                if (_sideTab == 1 || UsesDetachedCommentsLayout) _ = LoadCommentsAsync(true);
                if (previous == null) _ = LoadRelatedAsync(entry.Bvid, sessionGen);
            }
        }
    }

    private void ClearStreamFailoverState()
    {
        _activeVideoUrl = null;
        _activeAudioUrl = null;
        _actualCodec = null;
        _availableQualities.Clear();
        _availableAudioTracks.Clear();
        _activeStreamBackups.Clear();
        _activeAudioBackups.Clear();
        _activeStreamBackupIndex = 0;
        _activeStreamTotalBackups = 0;
        _activeStreamStartSec = 0;
        _activeStreamSessionGen = 0;
        _activeStreamMyGen = 0;
        _activeStreamReferer = "";
    }

    private async Task<bool> OpenStreamAsync(string bvid, long cid, int preferredQn, double startSec, int? expectedSessionGen = null, bool switching = false, InitialStream? initial = null)
    {
        var sessionGen = expectedSessionGen ?? _playbackSessionGen;
        if (_disposed || _engine == null || sessionGen != _playbackSessionGen) return false;
        var account = CoreSvc.Session.CaptureAccount();
        var myStreamGen = ++_streamGen;
        if (startSec > 0 || switching) CancelResume();
        _readyForResume = false;
        _awaitingStream = true;
        if (!switching) ClearStreamFailoverState();
        HideErrorOverlay();
        ShowLoadingOverlay("正在获取视频流…");

        var codec = CoreSvc.Settings.PreferredVideoCodec;
        var audio = CoreSvc.Settings.PreferredAudioQuality;
        var isPgc = _activeEpId > 0;
        var play = initial?.Matches(bvid, cid, _activeEpId, preferredQn) == true
            ? await initial.Pending!
            : isPgc
            ? await CoreSvc.Api.GetPgcPlayUrlAsync(_activeEpId, cid, preferredQn, audio, codec)
            : await CoreSvc.Api.GetPlayUrlAsync(bvid, cid, preferredQn, audio, codec);

        if (_disposed || !account.IsCurrent || sessionGen != _playbackSessionGen || myStreamGen != _streamGen) return false;

        // 若 PGC 接口偶发受限但持有有效 BV + CID，再尝试一次普通 UGC 接口兜底
        if ((!play.ok || string.IsNullOrEmpty(play.url))
            && isPgc && !string.IsNullOrWhiteSpace(bvid) && cid > 0)
        {
            var ugcFallback = await CoreSvc.Api.GetPlayUrlAsync(bvid, cid, preferredQn, audio, codec);
            if (ugcFallback.ok && !string.IsNullOrEmpty(ugcFallback.url))
                play = ugcFallback;
        }

        var eng = _engine;
        if (_disposed || !account.IsCurrent || sessionGen != _playbackSessionGen || myStreamGen != _streamGen || eng == null || !eng.IsInitialized)
            return false;

        if (!play.ok || string.IsNullOrEmpty(play.url))
        {
            HideLoadingOverlay();
            _awaitingStream = false;
            if (switching)
            {
                _activeStreamMyGen = myStreamGen;
                _readyForResume = true;
                ShowHud("切换失败，保留原播放流");
                return false;
            }
            if (SkipUnavailableLater(play.err)) return false;
            ConsumeUnavailableVideoReturn(play.err);
            ShowErrorOverlay("无法获取播放地址", play.err ?? "该视频可能为番剧/充电专属/互动视频或受权限限制，可尝试在浏览器中打开");
            return false;
        }

        // 取流期间旧视频仍在播放，临交接时才读取进度和暂停状态。
        var keepPaused = switching && eng.IsPausedByUser;
        if (switching)
        {
            startSec = eng.Position.TotalSeconds;
            ClearStreamFailoverState();
        }
        _actualCodec = play.actualCodec;
        _activeQn = play.actualQn;
        _availableQualities = play.qualities ?? new();
        _availableAudioTracks = play.audioTracks ?? new();
        _actualAudioQuality = play.actualAudio;
        QualityText.Text = QualityLabel(_activeQn);

        // 缓存主/备 CDN 线路（最多 4 组），供 OnErrorOccurred 主线路 403/断流时无感自动切换重试
        _activeVideoUrl = play.url;
        _activeAudioUrl = play.audioUrl;
        if (play.backups != null)
        {
            foreach (var bu in play.backups)
            {
                if (!string.IsNullOrWhiteSpace(bu)
                    && !string.Equals(bu, play.url, StringComparison.Ordinal)
                    && !_activeStreamBackups.Contains(bu))
                {
                    _activeStreamBackups.Add(bu);
                    if (_activeStreamBackups.Count >= 4) break;
                }
            }
        }
        var matchedAudioTrack = _availableAudioTracks.FirstOrDefault(t => string.Equals(t.Url, play.audioUrl, StringComparison.Ordinal));
        if (matchedAudioTrack?.BackupUrls != null)
        {
            foreach (var abu in matchedAudioTrack.BackupUrls)
            {
                if (!string.IsNullOrWhiteSpace(abu)
                    && !string.Equals(abu, play.audioUrl, StringComparison.Ordinal)
                    && !_activeAudioBackups.Contains(abu))
                {
                    _activeAudioBackups.Add(abu);
                    if (_activeAudioBackups.Count >= 4) break;
                }
            }
        }
        _activeStreamBackupIndex = 0;
        _activeStreamTotalBackups = Math.Max(_activeStreamBackups.Count, _activeAudioBackups.Count);
        _activeStreamStartSec = startSec;
        _activeStreamSessionGen = sessionGen;
        _activeStreamMyGen = myStreamGen;
        _activeStreamReferer = isPgc
            ? $"https://www.bilibili.com/bangumi/play/ep{_activeEpId}"
            : $"https://www.bilibili.com/video/{bvid}";

        if (startSec <= 0.5) eng.Danmaku.ResetClock(0);

        var streamTitle = _detail?.Title ?? (!string.IsNullOrWhiteSpace(bvid) ? bvid : $"ep{_activeEpId}");
        _awaitingStream = false;
        await eng.OpenAsync(new MediaSourceRequest
        {
            VideoUri = play.url,
            AudioUri = play.audioUrl,
            Title = streamTitle,
            Referer = _activeStreamReferer,
            UserAgent = HttpDefaults.UserAgent,
            InitialVolume = CoreSvc.Settings.PlayerVolume,
            InitialMuted = eng.IsMuted || Owner?.BackgroundMusic(this) == true,
            InitialRate = eng.PlaybackRate,
            StartPositionSeconds = startSec
        });
        if (_disposed || !account.IsCurrent || sessionGen != _playbackSessionGen || myStreamGen != _streamGen || eng.State == PlaybackState.Error)
            return false;
        if (keepPaused) eng.Pause();
        return true;
    }

    private void BindDetailMetadata(VideoDetail d)
    {
        UpdateCommentCount(d.ReplyTotal);
        TopTitleText.Text = d.Title;
        if (_hostWindow is AppWindows.PlayerWindow window && !string.IsNullOrWhiteSpace(d.Title))
            window.Title = $"{d.Title} - BiliTouch";
        DetailTitleText.Text = d.Title;
        ListenOverlayTitle.Text = d.Title;
        _currentCoverUrl = d.Pic;
        if (_currentCoverImage == null && !string.IsNullOrWhiteSpace(d.Pic) && LoadingPosterImg.Visibility == Visibility.Visible)
        {
            WinUiImageCache.SetDecodeWidth(LoadingPosterImg, 720);
            WinUiImageCache.SetUrl(LoadingPosterImg, d.Pic);
        }
        AuthorNameText.Text = d.Owner;
        AuthorSubText.Text = $"UID {d.OwnerMid}";
        WinUiImageCache.SetDecodeWidth(AuthorAvatar, 96);
        WinUiImageCache.SetUrl(AuthorAvatar, d.OwnerFace);
        WinUiImageCache.SetDecodeWidth(ListenCoverImg, 480);
        WinUiImageCache.SetUrl(ListenCoverImg, d.Pic);

        var pub = d.Pubdate > 0 ? DateTimeOffset.FromUnixTimeSeconds(d.Pubdate).LocalDateTime.ToString("yyyy-MM-dd") : "";
        DetailStatsText.Text = $"{VideoItem.FormatCount(d.ViewCount)} 播放 · {VideoItem.FormatCount(d.DanmakuCount)} 弹幕 · {pub}";

        var desc = string.IsNullOrWhiteSpace(d.Desc) ? "暂无简介" : d.Desc.Trim();
        _descFoldable = desc.Length > 100 || desc.Count(c => c == '\n') >= 4;
        _descUserToggled = false;
        DetailDescText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        ApplyDescExpandState(ShouldAutoExpandDescription(_mountedLayout) || ShouldAutoExpandDescription(ComputeDesiredLayout()));
        DetailDescText.RenderRichText(desc, enableTimestamps: !string.IsNullOrWhiteSpace(d.Desc));

        LikeActionText.Text = d.LikeCount > 0 ? VideoItem.FormatCount(d.LikeCount) : "点赞";
        CoinActionText.Text = d.CoinCount > 0 ? VideoItem.FormatCount(d.CoinCount) : "投币";
        FavActionText.Text = d.FavoriteCount > 0 ? VideoItem.FormatCount(d.FavoriteCount) : "收藏";
        UpdateInteractionButtons();
        SyncSmtcMetadata();
    }

    private async Task LoadDanmakuAsync(string bvid, long cid, int durationSec, int? expectedSessionGen = null)
    {
        var sessionGen = expectedSessionGen ?? _playbackSessionGen;
        try
        {
            var list = await CoreSvc.Api.GetDanmakuAsync(cid, durationSec);
            if (_disposed || sessionGen != _playbackSessionGen || _activeBvid != bvid || _activeCid != cid || _engine == null) return;
            _engine.Danmaku.LoadTimeline(list);
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private async Task LoadInteractionStateAsync(VideoDetail d, int? expectedSessionGen = null)
    {
        var sessionGen = expectedSessionGen ?? _playbackSessionGen;
        if (!CoreSvc.Session.HasLogin) return;
        var aid = d.Aid;
        var account = CoreSvc.Session.CaptureAccount();
        var likedTask = CoreSvc.Api.HasLikedAsync(aid);
        var coinsTask = CoreSvc.Api.GetCoinCountAsync(aid);
        var favTask = CoreSvc.Api.GetVideoFavFoldersAsync(aid);
        var relTask = CoreSvc.Api.GetRelationAsync(d.OwnerMid);
        await Task.WhenAll(likedTask, coinsTask, favTask, relTask);
        if (_disposed || !account.IsCurrent || sessionGen != _playbackSessionGen || _activeAid != aid) return;
        if (likedTask.Result.ok) _isLiked = likedTask.Result.value;
        if (coinsTask.Result.ok) _coinCount = coinsTask.Result.coins;
        if (favTask.Result.ok && favTask.Result.folders != null) _isFav = favTask.Result.folders.Any(f => f.HasVideo);
        if (relTask.Result.ok) _isFollowing = relTask.Result.value;
        UpdateInteractionButtons();
    }

    private void UpdateInteractionButtons()
    {
        var secondary = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var defaultTileBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var likeBrush = _isLiked ? new SolidColorBrush(LikeRed) : secondary;
        var coinBrush = _coinCount > 0 ? new SolidColorBrush(CoinGold) : secondary;
        var favBrush = _isFav ? new SolidColorBrush(FavBlue) : secondary;

        LikeActionIcon.IsActive = _isLiked;
        LikeActionIcon.Fill = likeBrush;
        LikeActionIcon.Refresh();
        LikeActionText.Foreground = likeBrush;
        BtnLike.Background = _isLiked ? new SolidColorBrush(Color.FromArgb(0x22, LikeRed.R, LikeRed.G, LikeRed.B)) : defaultTileBg;
        BtnLike.BorderBrush = _isLiked ? new SolidColorBrush(Color.FromArgb(0x52, LikeRed.R, LikeRed.G, LikeRed.B)) : transparentBrush;

        CoinActionIcon.IsActive = _coinCount > 0;
        CoinActionIcon.Count = _coinCount;
        CoinActionIcon.Fill = coinBrush;
        CoinActionIcon.Refresh();
        CoinActionText.Foreground = coinBrush;
        BtnCoin.Background = _coinCount > 0 ? new SolidColorBrush(Color.FromArgb(0x22, CoinGold.R, CoinGold.G, CoinGold.B)) : defaultTileBg;
        BtnCoin.BorderBrush = _coinCount > 0 ? new SolidColorBrush(Color.FromArgb(0x52, CoinGold.R, CoinGold.G, CoinGold.B)) : transparentBrush;

        FavActionIcon.IsActive = _isFav;
        FavActionIcon.Fill = favBrush;
        FavActionIcon.Refresh();
        FavActionText.Foreground = favBrush;
        BtnFav.Background = _isFav ? new SolidColorBrush(Color.FromArgb(0x22, FavBlue.R, FavBlue.G, FavBlue.B)) : defaultTileBg;
        BtnFav.BorderBrush = _isFav ? new SolidColorBrush(Color.FromArgb(0x52, FavBlue.R, FavBlue.G, FavBlue.B)) : transparentBrush;

        WatchLaterTopText.Text = _isWatchLater ? "已添加" : "稍后再看";
        BtnWatchLaterTop.Foreground = _isWatchLater ? new SolidColorBrush(FavBlue) : Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;

        BtnFollowUp.Content = _isFollowing ? "已关注" : "+ 关注";
        BtnFollowUp.Style = Application.Current.Resources[_isFollowing ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style;
    }

    private async Task LoadSubtitlesAsync(string bvid, long cid, long aid, int sessionGen, int? ticket)
    {
        try
        {
            var account = CoreSvc.Session.Current.DedeUserID;
            long savedMs = 0;
            var tracks = await CoreSvc.Api.GetSubtitlesAsync(bvid, cid, aid, ms => savedMs = ms);
            if (_disposed || sessionGen != _playbackSessionGen || _activeCid != cid) return;
            if (ticket is int resumeTicket && savedMs > 0 && !string.IsNullOrEmpty(account))
                _ = OfferResumeAsync(savedMs, resumeTicket, account, cid);
            _subtitleTracks = tracks;
            SubtitleBtnText.Text = _subtitleTracks.Count > 0 ? $"字幕({_subtitleTracks.Count})" : "字幕";

            // 自动启用首选字幕（遵守 SettingsStore.SubtitleEnabled 与 PreferredSubtitleLang）
            if (CoreSvc.Settings.SubtitleEnabled && _subtitleTracks.Count > 0 && _activeSubCues.Count == 0)
            {
                var chosen = PickPreferredSubtitleTrack(_subtitleTracks, CoreSvc.Settings.PreferredSubtitleLang);
                if (chosen != null)
                {
                    var cues = await CoreSvc.Api.DownloadSubtitleCuesAsync(chosen.SubtitleUrl);
                    if (_disposed || sessionGen != _playbackSessionGen || _activeCid != cid) return;
                    if (cues.Count > 0)
                    {
                        _activeSubCues = cues;
                        _activeSubtitleKey = chosen.Lan;
                    }
                }
            }
        }
        catch { }
    }

    private static SubtitleTrack? PickPreferredSubtitleTrack(IReadOnlyList<SubtitleTrack> tracks, string? preferredLang)
    {
        if (tracks.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferredLang))
        {
            var exact = tracks.FirstOrDefault(t => string.Equals(t.Lan, preferredLang, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var prefix = tracks.FirstOrDefault(t => t.Lan.StartsWith(preferredLang, StringComparison.OrdinalIgnoreCase));
            if (prefix != null) return prefix;
        }
        // 默认优先中文人工字幕，其次中文 AI 字幕，最后首轨
        return tracks.FirstOrDefault(t => t.Lan.StartsWith("zh", StringComparison.OrdinalIgnoreCase) && !t.IsAi)
            ?? tracks.FirstOrDefault(t => t.Lan.Contains("zh", StringComparison.OrdinalIgnoreCase))
            ?? tracks[0];
    }

    private async Task LoadSponsorBlockAsync(string bvid, long cid = 0, int? expectedSessionGen = null)
    {
        var sessionGen = expectedSessionGen ?? _playbackSessionGen;
        if (!CoreSvc.Settings.SponsorBlockEnabled) return;
        var targetCid = cid > 0 ? cid : _activeCid;
        try
        {
            var raw = await CoreSvc.SponsorBlock.GetRawAsync(bvid, targetCid);
            if (_disposed || sessionGen != _playbackSessionGen || _activeBvid != bvid || _activeCid != targetCid) return;
            _sponsorSegments = SponsorBlockService.Select(raw, targetCid, CoreSvc.Settings.SponsorBlockCategories).ToList();
            RenderSponsorMarks();
        }
        catch { }
    }

    private void OnSeekSliderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderSponsorMarks();
        UpdateResumeHint();
    }

    private void RenderSponsorMarks()
    {
        SponsorMarks.Children.Clear();
        var dur = SeekSlider.Maximum;
        var w = SeekSlider.ActualWidth;
        if (_sponsorSegments.Count == 0 || dur <= 1 || w <= 20) return;

        foreach (var seg in _sponsorSegments)
        {
            var left = Math.Clamp(seg.StartSec / dur, 0, 1) * w;
            var right = Math.Clamp(seg.EndSec / dur, 0, 1) * w;
            var segW = Math.Max(3, right - left);
            var rect = new Rectangle
            {
                Width = segW,
                Height = 4,
                RadiusX = 2,
                RadiusY = 2,
                Fill = new SolidColorBrush(Color.FromArgb(0xD9, 0x00, 0xD4, 0x00))
            };
            Canvas.SetLeft(rect, left);
            SponsorMarks.Children.Add(rect);
        }
    }

    private async Task LoadRelatedAsync(string bvid, int sessionGen)
    {
        var (ok, _, items) = await CoreSvc.Api.GetRelatedAsync(bvid);
        if (!IsCurrentVideoSource(sessionGen) || _activeBvid != bvid || !ok || items == null) return;

        BindRelatedItems(items.Take(18), sessionGen);
    }

    private void BindRelatedItems(IEnumerable<VideoItem> items, int sessionGen)
    {
        RelatedStack.Children.Clear();
        foreach (var item in items)
        {
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var img = new Image { Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(img, 280);
            WinUiImageCache.SetUrl(img, item.Cover);
            var covHost = new Grid
            {
                Height = 72,
                CornerRadius = new CornerRadius(6),
                Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush
            };
            covHost.Children.Add(img);
            if (!string.IsNullOrEmpty(item.Duration))
            {
                covHost.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 4, 4),
                    Padding = new Thickness(4, 1, 4, 1),
                    CornerRadius = new CornerRadius(3),
                    Background = Application.Current.Resources["BiliDurationBadgeBrush"] as Brush,
                    Child = new TextBlock { Text = item.Duration, FontSize = 10, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) }
                });
            }
            grid.Children.Add(covHost);

            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            var relatedTitle = new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                LineHeight = 18,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            FullTitleTip.Attach(relatedTitle);
            txt.Children.Add(relatedTitle);
            txt.Children.Add(new TextBlock
            {
                Text = $"{item.Author} · {item.ViewCountText}",
                FontSize = 11,
                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(txt, 1);
            grid.Children.Add(txt);

            var row = new Border
            {
                Tag = item,
                Padding = new Thickness(4),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = grid
            };
            row.PointerEntered += (_, _) => row.Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
            row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            void PlayHere(VideoItem video)
            {
                if (!IsCurrentVideoSource(sessionGen) || video.Bvid == _activeBvid) return;
                WinUiSeamlessTransition.Capture(covHost, video.Bvid, video.Cover, img.Source,
                    cornerRadius: 6.0, sourceWindow: _hostWindow);
                _ = PlayRecommendationAsync(video, sessionGen);
            }

            var suppressRelatedTap = VideoCardContextMenuHelper.Attach(
                row,
                () => item,
                new VideoCardMenuOptions
                {
                    PlayLabel = "在当前窗口播放",
                    OnPlay = PlayHere,
                    SecondaryOpenLabel = _embeddedMode ? null : "在新窗口打开",
                    OnSecondaryOpen = _embeddedMode ? null : AppShell.OpenVideo,
                    OnAfterBlock = _ => row.Visibility = Visibility.Collapsed,
                    OnFeedback = msg => ShowHud(msg)
                });
            row.Tapped += (_, _) =>
            {
                if (WinUiHorizontalSwipe.ShouldSuppressTap || suppressRelatedTap()) return;
                PlayHere(item);
            };
            RelatedStack.Children.Add(row);
        }
    }

    private async Task LoadEpisodesAsync(VideoDetail d, int? expectedSessionGen = null)
    {
        var sessionGen = expectedSessionGen ?? _playbackSessionGen;
        PagesStack.Children.Clear();
        SeasonStack.Children.Clear();

        var hasMultiPart = d.Pages.Count > 1;
        PagesSection.Visibility = hasMultiPart ? Visibility.Visible : Visibility.Collapsed;
        if (hasMultiPart)
        {
            var curIdx = Math.Max(1, d.Pages.FindIndex(p => p.Cid == _activeCid) + 1);
            PagesHeaderText.Text = $"分 P ({curIdx}/{d.Pages.Count})";
            foreach (var p in d.Pages)
            {
                var part = p;
                var active = part.Cid == _activeCid;
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var idxTb = new TextBlock { Text = $"P{part.Page}", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = Application.Current.Resources[active ? "BiliAccentTextBrush" : "BiliTextTertiaryBrush"] as Brush };
                var titleTb = new TextBlock { Text = part.Part, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = Application.Current.Resources[active ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush };
                var durTb = new TextBlock { Text = part.Duration, FontSize = 11, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush };
                Grid.SetColumn(titleTb, 1);
                Grid.SetColumn(durTb, 2);
                row.Children.Add(idxTb);
                row.Children.Add(titleTb);
                row.Children.Add(durTb);

                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = row,
                    Background = Application.Current.Resources[active ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 7, 10, 7)
                };
                btn.Click += async (_, _) =>
                {
                    try
                    {
                        if (_disposed) return;
                        SwitchToPart(d, part);
                    }
                    catch (Exception ex) { CoreHost.ReportError(ex); }
                };
                PagesStack.Children.Add(btn);
            }
        }

        // 列表播放不接入当前稿件的原生合集，避免自动续播偏离稍后再看的顺序。
        if (_watchLater is { } queue)
        {
            ShowWatchLaterQueue(queue, d.Bvid, hasMultiPart);
            return;
        }

        var seasonRes = await CoreSvc.Api.GetSeasonAsync(d.Bvid);
        if (_disposed || sessionGen != _playbackSessionGen || _activeBvid != d.Bvid) return;
        var hasSeason = seasonRes.ok && seasonRes.data != null && seasonRes.data.Episodes.Count > 1;
        _seasonEpisodes = hasSeason && seasonRes.data != null ? seasonRes.data.Episodes.ToList() : null;
        SeasonSection.Visibility = hasSeason ? Visibility.Visible : Visibility.Collapsed;
        BtnNextEp.Visibility = hasMultiPart || hasSeason ? Visibility.Visible : Visibility.Collapsed;

        if (hasSeason && seasonRes.data != null)
        {
            SeasonHeaderText.Text = $"合集 · {seasonRes.data.Title} ({seasonRes.data.Episodes.Count})";
            foreach (var ep in seasonRes.data.Episodes)
            {
                var e = ep;
                var active = e.Bvid == d.Bvid;
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Content = new TextBlock { Text = e.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5 },
                    Background = Application.Current.Resources[active ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush,
                    Foreground = Application.Current.Resources[active ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(10, 7, 10, 7)
                };
                Func<bool>? suppressPress=null;
                btn.Click += (_, _) => { if (suppressPress?.Invoke()!=true) _ = PlayInPlaceAsync(e.Bvid, e.Title, e.Cid); };
                if (!string.IsNullOrWhiteSpace(e.Bvid))
                {
                    var epVideo = new VideoItem
                    {
                        Aid = e.Aid,
                        Bvid = e.Bvid,
                        Title = e.Title,
                        Cover = !string.IsNullOrWhiteSpace(e.Cover) ? e.Cover : d.Pic,
                        Author = d.Owner,
                        OwnerMid = d.OwnerMid
                    };
                    suppressPress=VideoCardContextMenuHelper.Attach(
                        btn,
                        () => epVideo,
                        new VideoCardMenuOptions
                        {
                            PlayLabel = "在当前窗口播放",
                            OnPlay = v => _ = PlayInPlaceAsync(e.Bvid, e.Title, e.Cid),
                            SecondaryOpenLabel = _embeddedMode ? null : "在新窗口打开",
                            OnSecondaryOpen = _embeddedMode ? null : _ => AppShell.OpenBvid(e.Bvid, e.Title, e.Cid),
                            HideBlockActions = true,
                            OnFeedback = msg => ShowHud(msg)
                        });
                }
                SeasonStack.Children.Add(btn);
            }
        }
    }

    private void SwitchToPart(VideoDetail d, VideoPage part)
    {
        AbandonPendingVideoReturn();
        _laterCursor?.SetDirection(d.Pages.FindIndex(p => p.Cid == _activeCid), d.Pages.FindIndex(p => p.Cid == part.Cid));
        var sessionGen = _playbackSessionGen;
        BeginMediaChange();
        _offlineSource = null;
        _activeCid = part.Cid;
        _activeSubtitleKey = "";
        _subtitleTracks.Clear();
        _activeSubCues = Array.Empty<SubtitleCue>();
        _engine?.Danmaku.SetSubtitleText("");
        SubtitleBtnText.Text = "字幕";
        _sponsorSegments.Clear();
        _skippedSponsors.Clear();
        SponsorMarks.Children.Clear();
        EndOverlay.Visibility = Visibility.Collapsed;
        TopPartText.Text = $"· P{part.Page} {part.Part}";
        if (part.VideoWidth > 0 && part.VideoHeight > 0)
            UpdateDetectedVideoSize(part.VideoWidth, part.VideoHeight, fromMetadata: true);
        _ = OpenStreamAsync(d.Bvid, part.Cid, _activeQn, 0, sessionGen);
        _ = LoadDanmakuAsync(d.Bvid, part.Cid, part.DurationSec, sessionGen);
        _ = LoadSubtitlesAsync(d.Bvid, part.Cid, d.Aid, sessionGen, _resumeTicket);
        _ = LoadSponsorBlockAsync(d.Bvid, part.Cid, sessionGen);
        _ = LoadEpisodesAsync(d, sessionGen);
    }

    private void ResetCommentsForVideo()
    {
        CancelResume();
        ++_commentLoadGen;
        ++_commentScrollRestoreGen;
        _activeAid = 0;
        CloseCommentPicture();
        CloseCommentDetail(restoreScroll: false);
        SetComposerOpen(false);
        ClearReplyTarget();
        CommentInput.Text = "";
        _savedCommentScrollOffset = 0;
        _pendingTabRestoreCommentOffset = null;
        _commentsLoaded = _commentsLoadingMore = false;
        _commentCursor = null;
        _commentRpids.Clear();
        CommentsStack.Children.Clear();
        CommentsLoading.IsActive = false;
        BtnMoreComments.Visibility = Visibility.Collapsed;
        CommentsScroll.ChangeView(null, 0, null, true);
        IntroScroll.ChangeView(null, 0, null, true);
        UpdateCommentCount(null);
    }

    private void UpdateCommentCount(long? total)
    {
        string? count = total is >= 0 ? VideoItem.FormatCount(total.Value) : null;
        _savedCommentTabLabel = count == null ? "评论" : $"评论 {count}";
        if (!IsCommentDetailOpen) SideTabComments.Content = _savedCommentTabLabel;
        CommentsCountHeader.Text = count == null ? "评论" : $"共 {count} 条评论";
    }

    private async Task LoadCommentsAsync(bool reset)
    {
        if (_activeAid <= 0) return;
        if (!reset && (_commentsLoadingMore || _commentCursor == null)) return;

        var aid = _activeAid;
        var sort = _commentSort;
        int gen;
        if (reset)
        {
            gen = ++_commentLoadGen;
            _commentCursor = null;
            _commentRpids.Clear();
            CommentsStack.Children.Clear();
            BtnMoreComments.Visibility = Visibility.Collapsed;
        }
        else
        {
            gen = _commentLoadGen;
            _commentsLoadingMore = true;
        }
        CommentsLoading.IsActive = true;
        try
        {
            var (ok, err, items, total, next) = await CoreSvc.Api.GetVideoCommentsPageAsync(
                aid, count: 20, mode: sort, after: reset ? null : _commentCursor);
            if (_disposed || gen != _commentLoadGen || aid != _activeAid || sort != _commentSort) return;

            if (!ok)
            {
                if (reset)
                {
                    CommentsStack.Children.Add(new TextBlock
                    {
                        Text = err ?? "加载评论失败",
                        Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush,
                        Margin = new Thickness(0, 12, 0, 12),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                return;
            }

            if (reset) UpdateCommentCount(_detail?.ReplyTotal ?? total);
            int batch = 0;
            foreach (var c in items)
            {
                if (++batch % 6 == 0)
                {
                    await Task.Yield();
                    if (_disposed || gen != _commentLoadGen || aid != _activeAid || sort != _commentSort) return;
                }
                if (!_commentRpids.Add(c.Rpid)) continue;
                var ctrl = new CommentItemControl { Item = c };
                WireCommentControlEvents(ctrl, c, aid, isDetailReply: false);
                CommentsStack.Children.Add(ctrl);
            }

            if (reset && CommentsStack.Children.Count == 0)
            {
                CommentsStack.Children.Add(new TextBlock
                {
                    Text = "还没有人评论",
                    Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 24, 0, 24)
                });
            }

            _commentCursor = next;
            BtnMoreComments.Visibility = (!IsCommentDetailOpen && _commentCursor != null) ? Visibility.Visible : Visibility.Collapsed;
            _commentsLoaded = true;
            UpdateCommentFloatingChromeVisibility();
        }
        finally
        {
            if (gen == _commentLoadGen)
            {
                _commentsLoadingMore = false;
                CommentsLoading.IsActive = false;
            }
        }
    }

    private void OnCommentsScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_mountedLayout == PlayerLayoutMode.Split || _mountedLayout == PlayerLayoutMode.TabletPortrait)
            TryPrefetchComments(CommentsScroll);
    }

    private void TryPrefetchComments(ScrollViewer sv)
    {
        if (_commentsLoadingMore || _commentCursor == null || _activeAid <= 0) return;
        if (sv.ScrollableHeight > 60 && sv.ScrollableHeight - sv.VerticalOffset < 280)
            _ = LoadCommentsAsync(reset: false);
    }

    // ---- 实时时钟、字幕、SponsorBlock、听视频波纹 ----

    private void OnUiTick(object? sender, object e)
    {
        if (_listenMode && !_islandParked)
        {
            var elapsed = DateTime.Now - _listenStartedAt;
            if (_listenLabelSecond != (long)elapsed.TotalSeconds)
            {
                _listenLabelSecond = (long)elapsed.TotalSeconds;
                ListenBtnLabel.Text = $"正在聆听 {(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
            }
            AnimateListenWave();
        }

        if (_engine == null || !_engine.IsInitialized) return;
        if (!_islandParked && StatsBadge.Visibility == Visibility.Visible)
        {
            RefreshStatsBadgeText();
        }

        var pos = _engine.Position.TotalSeconds;
        var nowTick = Environment.TickCount64;
        var curState = _engine.State;
        if (curState is PlaybackState.Opening or PlaybackState.Buffering)
        {
            if (LoadingOverlay.Visibility == Visibility.Visible && nowTick - _lastBufferingLabelRefreshTick >= 420)
                RefreshBufferingOverlayLabels(forceShow: false);
        }
        else if (curState == PlaybackState.Playing
            && !_seekingByDrag
            && !_ptpVideoActive
            && _touchSession?.Action != PlayerTouchAction.Seek)
        {
            var durSec = _engine.Duration.TotalSeconds;
            var rendered = _engine.RenderedFrames;
            var progressed = _lastProgressPosSec < 0
                || Math.Abs(pos - _lastProgressPosSec) > 0.02
                || (!_listenMode && rendered != _lastProgressRenderedFrames);
            if (progressed || (durSec > 0 && pos >= durSec - 0.5))
            {
                _lastProgressPosSec = pos;
                _lastProgressRenderedFrames = rendered;
                _progressStallStartTick = 0;
                if (_softStallBuffering)
                {
                    _softStallBuffering = false;
                    HideLoadingOverlay();
                }
            }
            else
            {
                if (_progressStallStartTick == 0)
                    _progressStallStartTick = nowTick;
                else if (nowTick - _progressStallStartTick >= 1000)
                {
                    var newlyStalled = !_softStallBuffering;
                    _softStallBuffering = true;
                    if (newlyStalled) LeaveMusicDomain();
                    if (newlyStalled || nowTick - _lastBufferingLabelRefreshTick >= 420)
                        RefreshBufferingOverlayLabels(forceShow: true);
                }
            }
        }

        _smtc?.UpdateTimeline(_engine.Position, _engine.Duration);

        if (_activeSubCues.Count > 0)
        {
            var cueText = SubtitleParser.FindActiveText(_activeSubCues, pos);
            _engine.Danmaku.SetSubtitleText(cueText);
        }

        if (_sponsorSegments.Count > 0 && _engine.State == PlaybackState.Playing)
        {
            foreach (var seg in _sponsorSegments)
            {
                if (!_skippedSponsors.Contains(seg.Uuid) && pos >= seg.StartSec && pos < seg.EndSec - 0.5)
                {
                    _skippedSponsors.Add(seg.Uuid);
                    _lastSkipFromSec = pos;
                    SeekByUser(TimeSpan.FromSeconds(seg.EndSec));
                    ShowSkipNotice($"已跳过 {seg.Label} 片段");
                    break;
                }
            }
        }
    }

    private long _listenLabelSecond = -1;
    private Border[]? _waveBars;
    private void AnimateListenWave()
    {
        _wavePhase = (_wavePhase + 1) % 12;
        var bars = _waveBars ??= [Wave1, Wave2, Wave3, Wave4, Wave5, Wave6, Wave7];
        for (var i = 0; i < bars.Length; i++)
        {
            var v = Math.Sin((_wavePhase + i * 1.1) * 0.55);
            bars[i].Height = 10 + (v * 0.5 + 0.5) * 20;
        }
    }

    private void ShowSkipNotice(string text)
    {
        SkipNoticeText.Text = text;
        SkipNoticeBorder.Visibility = Visibility.Visible;
        if (_skipNoticeTimer == null)
        {
            _skipNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _skipNoticeTimer.Tick += (_, _) => { _skipNoticeTimer.Stop(); SkipNoticeBorder.Visibility = Visibility.Collapsed; };
        }
        _skipNoticeTimer.Stop();
        _skipNoticeTimer.Start();
    }

    private void OnSkipUndoClick(object sender, RoutedEventArgs e)
    {
        SkipNoticeBorder.Visibility = Visibility.Collapsed;
        _skipNoticeTimer?.Stop();
        if (_lastSkipFromSec >= 0)
        {
            SeekByUser(TimeSpan.FromSeconds(_lastSkipFromSec));
            _engine?.Danmaku.ResetClock(_lastSkipFromSec);
        }
    }

    private void ReportCurrentHistory(bool force = false)
    {
        if (_engine == null || !PlaybackProgress.CanReport(_readyForResume, _activeAid, _activeCid,
            _playbackAccount, CoreSvc.Session.HasLogin ? CoreSvc.Session.Current.DedeUserID : null)) return;
        var sec = (long)_engine.Position.TotalSeconds;
        if (force)
            _ = _history.ReportNowAsync(_activeAid, _activeCid, sec);
        else
            _ = _history.ReportAsync(_activeAid, _activeCid, sec);
    }

    // ---- 自动化烟雾探针（保留 --poc-smoke 像素级弹幕验证） ----

#if WINDOWS
    internal async Task AuditResumeAsync(string folder, Func<string, Task> capture)
    {
        string video = IOPath.Combine(folder, "clip.mp4");
        string audio = IOPath.Combine(folder, "music.m4a");
        await PlayLocalFileAsync(video, "分离音轨定位测试", muted: true, audioUri: audio);
        var engine = _engine ?? throw new InvalidOperationException("Missing player");
        async Task WaitForPosition(double target)
        {
            for (int i = 0; i < 100; i++)
            {
                await Task.Delay(80);
                double pos = engine.Position.TotalSeconds;
                if (pos >= target + .3 && pos <= target + 4) return;
            }
            throw new InvalidOperationException($"Expected {target}s, got {engine.Position}");
        }
        await WaitForPosition(0);
        await engine.OpenAsync(new MediaSourceRequest
        {
            VideoUri = video, AudioUri = audio, InitialMuted = true, StartPositionSeconds = 65
        });
        await WaitForPosition(65);
        ShowResumeHint(TimeSpan.FromSeconds(65));
        await capture("history.png");
        if (BtnResumeFromStart.ActualWidth <= 0 || HistoryAnchor.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Resume marker missing");
        SeekByUser(TimeSpan.FromSeconds(30));
        if (HistoryAnchor.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Stale resume marker");
        await WaitForPosition(30);
        await Task.Delay(3200);
        if (engine.Position.TotalSeconds is < 32 or > 40)
            throw new InvalidOperationException("Seek jumped back: " + engine.Position);
        ShowResumeHint(TimeSpan.FromSeconds(109));
        await capture("history-end.png");
        if (BtnResumeFromStart.Margin.Left + BtnResumeFromStart.ActualWidth > SeekSlider.ActualWidth + 1)
            throw new InvalidOperationException("Resume marker clipped");
        SeekByUser(TimeSpan.Zero);
        await WaitForPosition(0);
    }

    internal async Task MeasureDanmakuAsync(string path, string folder)
    {
        await PlayLocalFileAsync(path, "弹幕帧间隔测试", muted: true);
        var engine = _engine ?? throw new InvalidOperationException("No player");
        for (int i = 0; i < 80 && engine.Position.TotalSeconds < .15; i++) await Task.Delay(40);
        var clock = engine.Position.TotalSeconds;
        engine.Danmaku.SetEnabled(true);
        engine.Danmaku.Engine.AreaFraction = .85f;
        engine.Danmaku.Engine.BaseFontSize = 22;
        engine.Danmaku.LoadTimeline(Enumerable.Range(0, 210)
            .Select(i => new RawDanmaku(clock + .1 + i / 24.0, $"弹幕测试 · {i} · 进度同步", 1)));
        await Task.Delay(1800);
        var frames = new List<MpvSwapChainEngine.FrameTiming>(1600);
        engine.FrameSample = sample =>
        {
            lock (frames) frames.Add(sample);
        };
        try { await Task.Delay(6000); }
        finally { engine.FrameSample = null; }
        lock (frames)
        {
            if (frames.Count < 16 || !frames.Any(f => f.Active > 0)) throw new InvalidOperationException("No danmaku frames");
            double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            File.WriteAllLines(System.IO.Path.Combine(folder, "frames.csv"),
                frames.Select(f => FormattableString.Invariant($"{Ms(f.Start-frames[0].Start):F3},{Ms(f.End-frames[0].Start):F3},{Ms(f.Video):F3},{f.Media:F6},{f.Draw:F3},{f.Active},{(f.NewVideo ? 1 : 0)},{f.Hz},{Ms(f.LockWait):F3},{Ms(f.BeforeGate):F3},{Ms(f.GateWait):F3},{Ms(f.Present):F3}"))
                      .Prepend("start_ms,end_ms,mpv_ms,media_s,draw_ms,active,video,hz,lock_ms,prepare_ms,gate_ms,present_ms"));
        }
        engine.Pause();
        await Task.Delay(400);
        var paused = engine.PresentedFrames;
        await Task.Delay(500);
        var frozen = engine.PresentedFrames;
        engine.Danmaku.SetEnabled(false);
        await Task.Delay(250);
        var cleared = engine.PresentedFrames;
        engine.Seek(TimeSpan.FromSeconds(2));
        await Task.Delay(350);
        engine.Play();
        await Task.Delay(500);
        var disabled = engine.PresentedFrames;
        await Task.Delay(1000);
        var off = engine.PresentedFrames;
        var position = engine.Position.TotalSeconds;
        engine.Danmaku.SetEnabled(true);
        await Task.Delay(1000);
        var on = engine.PresentedFrames;
        int delivered = 0;
        void CountUpdate(TimeSpan _) => delivered++;
        engine.PositionChanged += CountUpdate;
        try
        {
            SetControlBarVisible(true);
            await Task.Delay(1000);
            int visible = delivered;
            SetControlBarVisible(false);
            await Task.Delay(150);
            delivered = 0;
            await Task.Delay(1000);
            int hidden = delivered;
            SetControlBarVisible(true);
            var delta = Math.Abs(SeekSlider.Value - engine.Position.TotalSeconds);
            File.WriteAllLines(System.IO.Path.Combine(folder, "position.csv"), new[] {
                "visible_updates,hidden_updates,reveal_error_s",
                FormattableString.Invariant($"{visible},{hidden},{delta:F3}")
            });
            if (hidden > 12 || delta > .25) throw new InvalidOperationException("Hidden progress dispatch or restore failed");
        }
        finally { engine.PositionChanged -= CountUpdate; }
        File.WriteAllLines(System.IO.Path.Combine(folder, "states.csv"), new[] {
            "paused_500ms,clear_250ms,off_1s,on_1s,seek_then_play_s",
            FormattableString.Invariant($"{frozen-paused},{cleared-frozen},{off-disabled},{on-off},{position:F3}")
        });
    }

#endif
    public async Task<PlayerSmokeReport> RunSmokeProbeAsync(string localVideoPath, string? saveImagePath = null)
    {
        for (var i = 0; i < 40 && (VideoSwapChainPanel.ActualWidth < 64 || VideoSwapChainPanel.ActualHeight < 64); i++)
            await Task.Delay(50);

        EnsureEngineInitialized();
        if (_engine == null || !_engine.IsInitialized)
            return new PlayerSmokeReport(false, "", "", "", 0, 0, 0, 0, 0, 0, 0, 0, 0, null, "libmpv 未初始化");

        await PlayLocalFileAsync(localVideoPath, "v0.4 Full Player Smoke Probe", muted: true);
        _engine.Danmaku.SetEnabled(true);
        _engine.Danmaku.Engine.AreaFraction = 0.85f;
        _engine.Danmaku.Engine.BaseFontSize = 24f;
        _engine.Danmaku.Engine.Opacity = 1.0f;
        _engine.Danmaku.Engine.ShowOutline = true;
        _engine.Danmaku.EmitComment("Win2D + D3D11 全量版弹幕可见性实测！", 0xFB7299, mode: 5, isSelf: true);
        _engine.Danmaku.EmitComment("前方高能预警！！", 0xFB7299, mode: 4, isSelf: false);
        _engine.Danmaku.EmitBurstTest(60);

        var peakActive = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2200)
        {
            await Task.Delay(120);
            peakActive = Math.Max(peakActive, _engine.Danmaku.ActiveCount);
            var st = _engine.GetStats();
            if (sw.ElapsedMilliseconds > 1100 && st.RenderedFrames >= 12 && _engine.Danmaku.TotalDrawFrames >= 20 && st.VideoWidth > 0)
                break;
        }

        var probe = await _engine.ProbeRenderedBackBufferAsync(saveImagePath);
        var stats = _engine.GetStats();
        var initDetail = _engine.GetDetailedStats();
        var initOutRes = $"{initDetail.VideoWidth}x{initDetail.VideoHeight}";
        var initColorInfo = $"{initDetail.PixelFormat} {initDetail.ColorPrimaries}/{initDetail.ColorTrc} | {initDetail.ColorManagementSummary}";
        var initEnhSummary = initDetail.EnhancementSummary;

        // 同一静止帧画质增强 A/B 像素差实证（关闭 vs 开启 EWA+CAS 锐化）
        var enhVerified = false;
        var enhMad = 0.0;
        var enhChangedRatio = 0.0;
        var enhSummary = "";
        try
        {
            _engine.Pause();
            await Task.Delay(160);
            _engine.SetEnhancementPreset(VideoEnhancementPreset.None);
            await Task.Delay(160);
            var (bw, bh, baseBgra) = await _engine.ProbePureVideoFrameAsync();

            _engine.ApplyEnhancementSettings(experimentalEnabled: true, active: true, mode: "自动厂商增强", hdrToneMap: false);
            await Task.Delay(160);
            var (ew, eh, enhBgra) = await _engine.ProbePureVideoFrameAsync();
            enhSummary = _engine.EnhancementSummary;

            if (baseBgra != null && enhBgra != null && bw == ew && bh == eh && baseBgra.Length == enhBgra.Length && bw > 0 && bh > 0)
            {
                long totalDelta = 0;
                long changedPixels = 0;
                var pixelCount = bw * bh;
                for (var idx = 0; idx < baseBgra.Length; idx += 4)
                {
                    var d = Math.Abs(baseBgra[idx] - enhBgra[idx])
                          + Math.Abs(baseBgra[idx + 1] - enhBgra[idx + 1])
                          + Math.Abs(baseBgra[idx + 2] - enhBgra[idx + 2]);
                    totalDelta += d;
                    if (d >= 6) changedPixels++;
                }
                enhMad = Math.Round(totalDelta / (pixelCount * 3.0), 3);
                enhChangedRatio = Math.Round((double)changedPixels / pixelCount, 4);
                enhVerified = enhMad > 0.05 && changedPixels > 100;
            }
        }
        catch (Exception ex)
        {
            enhSummary = "增强探测异常: " + ex.Message;
        }

        var passed = stats.RenderedFrames > 0 && stats.VideoWidth > 0 && stats.VideoHeight > 0
            && _engine.Danmaku.TotalDrawFrames > 0 && peakActive > 0
            && probe.NonBlackPixels > 10000 && probe.AccentDanmakuPixels > 200;

        _engine.Stop();
        return new PlayerSmokeReport(
            passed, stats.EngineVersion, stats.VideoOutput, stats.HwdecActive,
            stats.VideoWidth, stats.VideoHeight, stats.RenderedFrames,
            _engine.Danmaku.TotalDrawFrames, Math.Round(_engine.Danmaku.MeasuredFps, 1),
            Math.Round(_engine.Danmaku.LastDrawMs, 3), peakActive,
            probe.NonBlackPixels, probe.AccentDanmakuPixels, probe.SavedImagePath,
            passed ? null : $"像素/帧数未达预期 (nonBlack={probe.NonBlackPixels}, pink={probe.AccentDanmakuPixels})",
            enhVerified, enhMad, enhChangedRatio, _engine.GpuAdapterName, enhSummary,
            initEnhSummary, initOutRes, initColorInfo);
    }

    // ---- 四态布局引擎：Split(并排) / Web(网页含平滑右栏停靠) / Portrait(竖屏三列) / TabletPortrait ----
    // 铁律：桌面 Split / Web / Portrait 三种模式下右侧 400px 信息栏始终保持展开，绝不自动收起！

    private void OnLayoutSettingChanged() => DispatcherQueue.TryEnqueue(ApplyLayoutMode);

    public void SetLayoutForAudit(bool useWebLayout)
    {
        _detectedVideoWidth = 0;
        _detectedVideoHeight = 0;
        _videoSizeFromMetadata = false;
        CoreSvc.Settings.SetWebPlayerLayout(useWebLayout);
        ApplyLayoutMode();
        if (useWebLayout) UpdateWebVideoGeometry();
    }

    public void ScrollWebCommentsForAudit(double offsetY)
    {
        if (_mountedLayout != PlayerLayoutMode.Web) return;
        StopWebMorphClock();
        WebLeftScroll.UpdateLayout();
        var maxScroll = Math.Max(0, WebLeftScroll.ScrollableHeight);
        var target = maxScroll > 10 ? Math.Min(offsetY, maxScroll) : offsetY;
        WebLeftScroll.ChangeView(null, target, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateWebMeasurements(forceCommitProgress: offsetY > 180 ? 1.0 : 0.0);
        });
    }

    public void SetWebMorphProgressForAudit(double progress)
    {
        if (_mountedLayout != PlayerLayoutMode.Web) return;
        StopWebMorphClock();
        _webDockProgress = Math.Clamp(progress, 0.0, 1.0);
        _webDockTarget = _webDockProgress;
        _webDockVelocity = 0;
        _webDocked = _webDockProgress >= 0.5;
        UpdateWebMeasurements(forceCommitProgress: _webDockProgress);
    }

    public void PreviewSeamlessMorphForAudit(Windows.Foundation.Rect startLocalDipRect, string? coverUrl, double progress, ImageSource? backdropImage = null)
    {
        StopSeamlessMorph(restoreUi: false);
        var targetRect = ResolveVideoStageTargetRectInRoot();
        if (targetRect.Width < 32 || targetRect.Height < 32) return;

        _seamlessStartRect = startLocalDipRect;
        _seamlessEndRect = targetRect;
        _seamlessCurrentRect = startLocalDipRect;
        _seamlessShellStartRect = startLocalDipRect;
        _seamlessShellEndRect = new Windows.Foundation.Rect(0, 0, Math.Max(64, LayoutRoot.ActualWidth), Math.Max(64, LayoutRoot.ActualHeight));
        _seamlessStartRadius = 8.0;
        _seamlessEndRadius = 0.0;
        _seamlessLastHeroRadius = -1;
        _seamlessProgress = Math.Clamp(progress, 0.0, 1.0);
        _seamlessHasBackdropImg = backdropImage != null;
        SeamlessBackdropImg.Source = backdropImage;
        if (!string.IsNullOrWhiteSpace(coverUrl))
        {
            WinUiImageCache.SetDecodeWidth(SeamlessHeroImg, 640);
            WinUiImageCache.SetUrl(SeamlessHeroImg, coverUrl);
        }
        SeamlessMorphOverlay.Visibility = Visibility.Visible;
        SeamlessMorphOverlay.Opacity = 1.0;
        SeamlessHeroCard.Opacity = 1.0;
        ApplySeamlessMorphFrame(_seamlessProgress);
    }

    public void ClearSeamlessMorphForAudit() => StopSeamlessMorph(restoreUi: true);

    public void PreviewDesktopSideScaleForAudit(double factor)
    {
        SidePanelScaleHost.ScaleFactor = factor;
        WebCommentsScaleHost.ScaleFactor = factor;
        SidePanelHost.UpdateLayout();
        MoveSideTabIndicator(animate: false);
    }

    private bool _webDocked;

    private void OnLayoutRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitIslandHeader(e.NewSize.Width);
        if (Math.Abs(e.NewSize.Width - _lastLayoutRootW) < 1.0 && Math.Abs(e.NewSize.Height - _lastLayoutRootH) < 1.0)
            return;
        _lastLayoutRootW = e.NewSize.Width;
        _lastLayoutRootH = e.NewSize.Height;
        UpdateBodyClip();
        ApplyLayoutMode();
        MoveSideTabIndicator(animate: false);
        UpdatePictureSplitGeometry();
        UpdateInlinePictureSize();
    }

    private void OnVideoStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        UpdateControlBarCompactness(e.NewSize.Width, e.NewSize.Height);
    }

    public void PreviewPortraitLayoutForAudit(int vw = 1080, int vh = 1920)
    {
        CoreSvc.Settings.PortraitVideoOptimization = true;
        UpdateDetectedVideoSize(vw, vh, fromMetadata: true);
    }

    private void UpdateBodyClip()
    {
        var w = BodyGrid.ActualWidth;
        var h = BodyGrid.ActualHeight;
        if (w <= 0 || h <= 0) return;
        if (Math.Abs(_bodyClip.Rect.Width - w) >= 0.5 || Math.Abs(_bodyClip.Rect.Height - h) >= 0.5)
            _bodyClip.Rect = new Windows.Foundation.Rect(0, 0, w, h);
        if (!ReferenceEquals(BodyGrid.Clip, _bodyClip))
            BodyGrid.Clip = _bodyClip;
    }

    private PlayerLayoutMode ComputeDesiredLayout()
    {
        var w = LayoutRoot.ActualWidth;
        if (_embeddedMode && WinUiResponsive.CurrentPosture == WinUiLayoutPosture.TabletPortrait)
            return PlayerLayoutMode.TabletPortrait;
        // 仅在已完成首帧布局且窗口被用户缩得非常窄时退化到上下排，绝不在 ActualWidth==0 时误收起右栏！
        if (w > 100 && w < 820)
            return PlayerLayoutMode.TabletPortrait;

        if (CanSwitchPortrait)
            return _portraitWebOverride ? PlayerLayoutMode.Web : PlayerLayoutMode.Portrait;

        if (CoreSvc.Settings.UseWebPlayerLayout && !_listenMode)
            return PlayerLayoutMode.Web;

        return PlayerLayoutMode.Split;
    }

    private void ApplyLayoutMode()
    {
        if (_disposed) return;

        // 全屏、画中画或用户手动点击「铺满窗口」：先卸载网页/竖屏重挂载，再纯全幅展示视频
        if (_isFullscreen || _isFillWindow || _isPip)
        {
            if (_mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait)
                UnmountDetachedLayout();
            _mountedLayout = PlayerLayoutMode.Split;

            VideoCol.Width = new GridLength(1, GridUnitType.Star);
            SideCol.Width = new GridLength(0);
            VideoRow.Height = new GridLength(1, GridUnitType.Star);
            BottomInfoRow.Height = new GridLength(0);
            SidePanelHost.Visibility = Visibility.Collapsed;
            WebLeftPane.Visibility = Visibility.Collapsed;
            ResetVideoStageToGridCell();
            ApplyCompactControls(false);
            return;
        }

        SidePanelHost.Visibility = Visibility.Visible;
        var desired = ComputeDesiredLayout();
        // Only the desktop split view scrolls metadata with the introduction.
        bool topTabs = desired == PlayerLayoutMode.Split;
        SideTabsRow.Margin = new Thickness(18, topTabs ? 0 : 12, 18, 0);
        SideTabsRow.BorderThickness = new Thickness(0, topTabs ? 0 : 1, 0, 1);
        SideTabsRow.Padding = new Thickness(0, topTabs ? 0 : 4, 0, 0);
        if (desired == PlayerLayoutMode.Split && SideMetadata.Parent == SidePanelContentRoot)
        {
            SidePanelContentRoot.Children.Remove(SideMetadata);
            SideMetadata.Padding = new Thickness(0);
            IntroContentStack.Children.Insert(0, SideMetadata);
        }
        else if (desired != PlayerLayoutMode.Split && SideMetadata.Parent == IntroContentStack)
        {
            IntroContentStack.Children.Remove(SideMetadata);
            SideMetadata.Padding = new Thickness(18, 14, 18, 0);
            SidePanelContentRoot.Children.Add(SideMetadata);
        }

        // 更新顶栏布局切换按钮的高亮与提示
        var webPref = desired==PlayerLayoutMode.Web;
        BtnLayoutSwitch.Background = Application.Current.Resources[webPref ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush;
        LayoutSwitchGlyph.Foreground = Application.Current.Resources[webPref ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush;
        ToolTipService.SetToolTip(BtnLayoutSwitch, CanSwitchPortrait
            ? (webPref ? "切换为竖屏布局" : "切换为网页布局") : webPref ? "当前：网页布局（点击切换并排布局）" : "当前：并排布局（点击切换网页布局）");

        if (desired == PlayerLayoutMode.TabletPortrait)
        {
            if (_mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait)
                UnmountDetachedLayout();
            _mountedLayout = PlayerLayoutMode.TabletPortrait;

            VideoCol.Width = new GridLength(1, GridUnitType.Star);
            SideCol.Width = new GridLength(0);
            var refW = LayoutRoot.ActualWidth > 100 ? LayoutRoot.ActualWidth : 540;
            var refH = LayoutRoot.ActualHeight > 100 ? LayoutRoot.ActualHeight : 860;
            var targetVideoH = Math.Clamp(refW * 9.0 / 16.0, 220, Math.Max(260, refH * 0.52));
            VideoRow.Height = new GridLength(targetVideoH);
            BottomInfoRow.Height = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(SidePanelHost, 1);
            Grid.SetColumn(SidePanelHost, 0);
            SidePanelHost.BorderThickness = new Thickness(0, 1, 0, 0);
            WebLeftPane.Visibility = Visibility.Collapsed;
            ResetVideoStageToGridCell();
            ApplyCompactControls(false);
            SyncDescExpandForLayout(desired);
            return;
        }

        // 桌面三态（Split / Web / Portrait）：右侧 400px 信息栏始终可见！
        VideoCol.Width = new GridLength(1, GridUnitType.Star);
        SideCol.Width = new GridLength(400);
        VideoRow.Height = new GridLength(1, GridUnitType.Star);
        BottomInfoRow.Height = new GridLength(0);
        Grid.SetRow(SidePanelHost, 0);
        Grid.SetColumn(SidePanelHost, 1);
        SidePanelHost.BorderThickness = new Thickness(1, 0, 0, 0);

        if (desired == PlayerLayoutMode.Split)
        {
            if (_mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait)
                UnmountDetachedLayout();
            _mountedLayout = PlayerLayoutMode.Split;
            WebLeftPane.Visibility = Visibility.Collapsed;
            WebDockAnchor.Visibility = Visibility.Collapsed;
            WebDockAnchor.Height = 0;
            ResetVideoStageToGridCell();
            ApplyCompactControls(false);
        }
        else if (desired == PlayerLayoutMode.Web)
        {
            if (_mountedLayout != PlayerLayoutMode.Web)
            {
                _mountedLayout = PlayerLayoutMode.Web;
                MountDetachedLayout(isPortrait: false);
            }
            UpdateWebMeasurements();
        }
        else if (desired == PlayerLayoutMode.Portrait)
        {
            if (_mountedLayout != PlayerLayoutMode.Portrait)
            {
                _mountedLayout = PlayerLayoutMode.Portrait;
                MountDetachedLayout(isPortrait: true);
            }
            UpdatePortraitVideoGeometry();
        }
        SyncDescExpandForLayout(desired);
    }

    private void MountDetachedLayout(bool isPortrait)
    {
        _sideSwipe?.CancelImmediate();

        // 1. 评论区搬迁到左侧 WebCommentsHost，悬浮 FAB 与输入面板同步迁入 WebLeftPane
        if (ReferenceEquals(CommentsScroll.Content, CommentsPaneRoot))
        {
            CommentsScroll.Content = null;
            WebCommentsHost.Content = CommentsPaneRoot;
        }
        MountCommentFloatingChrome(detached: true);
        UpdateCommentPicturePlacement();

        // 2. 相关视频搬迁到右侧「推荐」页签
        if (IntroContentStack.Children.Contains(RelatedSection))
        {
            IntroContentStack.Children.Remove(RelatedSection);
            RecommendedHost.Children.Add(RelatedSection);
            RelatedDivider.Visibility = Visibility.Collapsed;
            RelatedHeading.Visibility = Visibility.Collapsed;
        }

        // 3. 右侧标签栏切换为「简介 | 推荐」
        SideTabComments.Visibility = Visibility.Collapsed;
        SideTabRecommended.Visibility = Visibility.Visible;
        CommentsScroll.Visibility = Visibility.Collapsed;
        RecommendedScroll.Visibility = Visibility.Visible;

        // 4. 配置左侧滚动区与视频浮层
        WebLeftPane.Visibility = Visibility.Visible;
        WebVideoPlaceholder.Visibility = isPortrait ? Visibility.Collapsed : Visibility.Visible;
        WebDockAnchor.Visibility = isPortrait ? Visibility.Collapsed : Visibility.Visible;
        if (isPortrait)
        {
            StopWebMorphClock();
            _webVideoTransform.ScaleX = 1.0;
            _webVideoTransform.ScaleY = 1.0;
            _webVideoTransform.TranslateX = 0.0;
            _webVideoTransform.TranslateY = 0.0;
            VideoStageHost.RenderTransform = null;
            WebMiniOverlay.Visibility = Visibility.Collapsed;
            SideTabsRow.Translation = Vector3.Zero;
            SideSwipeHost.Translation = Vector3.Zero;
            WebDockAnchor.Height = 0;
            WebDockAnchor.Margin = new Thickness(18, 0, 18, 0);
        }

        Grid.SetColumnSpan(VideoStageHost, isPortrait ? 1 : 2);
        Canvas.SetZIndex(VideoStageHost, 10);
        VideoStageHost.HorizontalAlignment = HorizontalAlignment.Left;
        VideoStageHost.VerticalAlignment = VerticalAlignment.Top;
        _webDockProgress = _webDockVelocity = _webDockTarget = _webAnchorLayoutGap = 0;
        _webDocked = false;
        UpdateBodyClip();

        SelectSideTab(_sideTab);
        MoveSideTabIndicator(animate: false);

        if (!_commentsLoaded && _activeAid > 0)
            _ = LoadCommentsAsync(reset: true);
    }

    private void UnmountDetachedLayout()
    {
        _sideSwipe?.CancelImmediate();

        if (ReferenceEquals(WebCommentsHost.Content, CommentsPaneRoot))
        {
            WebCommentsHost.Content = null;
            CommentsScroll.Content = CommentsPaneRoot;
        }
        MountCommentFloatingChrome(detached: false);
        UpdateCommentPicturePlacement();
        if (RecommendedHost.Children.Contains(RelatedSection))
        {
            RecommendedHost.Children.Remove(RelatedSection);
            IntroContentStack.Children.Add(RelatedSection);
            RelatedDivider.Visibility = Visibility.Visible;
            RelatedHeading.Visibility = Visibility.Visible;
        }

        SideTabComments.Visibility = Visibility.Visible;
        SideTabRecommended.Visibility = Visibility.Collapsed;
        CommentsScroll.Visibility = Visibility.Visible;
        RecommendedScroll.Visibility = Visibility.Collapsed;

        WebLeftPane.Visibility = Visibility.Collapsed;
        WebLeftPane.Margin = new Thickness(0);
        WebDockAnchor.Visibility = Visibility.Collapsed;
        WebDockAnchor.Height = 0;
        WebDockAnchor.Margin = new Thickness(18, 0, 18, 0);
        WebMiniOverlay.Visibility = Visibility.Collapsed;
        SideTabsRow.Translation = Vector3.Zero;
        SideSwipeHost.Translation = Vector3.Zero;
        StopWebMorphClock();
        _webDockProgress = 0;
        _webDockVelocity = 0;
        _webDockTarget = 0;
        _webAnchorLayoutGap = 0;
        _webDocked = false;

        ResetVideoStageToGridCell();
        ApplyCompactControls(false);
        SelectSideTab(_sideTab);
        MoveSideTabIndicator(animate: false);
    }

    private void ResetVideoStageToGridCell()
    {
        StopWebMorphClock();
        Grid.SetColumnSpan(VideoStageHost, 1);
        Canvas.SetZIndex(VideoStageHost, 0);
        _webVideoTransform.ScaleX = 1.0;
        _webVideoTransform.ScaleY = 1.0;
        _webVideoTransform.TranslateX = 0.0;
        _webVideoTransform.TranslateY = 0.0;
        VideoStageHost.RenderTransform = null;
        VideoStageHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        VideoStageHost.VerticalAlignment = VerticalAlignment.Stretch;
        VideoStageHost.Width = double.NaN;
        VideoStageHost.Height = double.NaN;
        VideoStageHost.Margin = new Thickness(0);
        VideoStageHost.CornerRadius = new CornerRadius(0);
        VideoStage.CornerRadius = new CornerRadius(0);
        _lastWebCornerRadius = -1;
        WebMiniOverlay.Visibility = Visibility.Collapsed;
        ControlBar.Opacity = _controlBarVisible ? 1.0 : 0.0;
        ControlBar.IsHitTestVisible = _controlBarVisible;
    }

    private void OnWebMiniOverlayTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideMiniControlsBar(e.OriginalSource as DependencyObject)) return;
        // 触屏单击停靠小窗切换迷你控制条显隐；鼠标单击直接切换播放/暂停
        if (e.PointerDeviceType == PointerDeviceType.Touch)
        {
            _miniControlsVisible = !_miniControlsVisible;
            UpdateMiniControlsVisibility();
        }
        else
        {
            _engine?.TogglePlayPause();
        }
        e.Handled = true;
    }

    private void OnWebMiniPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _pointerOverMiniOverlay = true;
        _miniControlsVisible = true;
        UpdateMiniControlsVisibility();
    }

    private void OnWebMiniPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _pointerOverMiniOverlay = false;
        UpdateMiniControlsVisibility();
    }

    // 只有用户主动静音才播放表情。首帧静音、后台音频焦点和换流沿用引擎原路径。
    private readonly BrandMotion _hudMotion = new();
    internal void ToggleUserMute()
    {
        if (_engine == null) return;
        _engine.SetMuted(!_engine.IsMuted);
        UpdateVolumeIconVisual();
        ShowHud(_engine.IsMuted ? "已静音" : "取消静音", _engine.IsMuted ? "\uE74F" : "\uE767");
        if (_engine.IsMuted) PlayMuteReaction();
    }

    private void PlayMuteReaction()
    {
        if (_disposed || _islandParked || !BrandMark.CanAnimate) return;
        if (_hudMotion.Request(BrandCue.Mute, CoreSvc.Settings.BrandMotionMode, GreetingPeriod.At(DateTime.Now),
            Environment.TickCount64, MuteBrand.Busy) is { } clip) MuteBrand.Play(clip);
    }

    private void SetUserVolume(int volume, bool slider = false)
    {
        var wasAudible = _engine is { IsMuted: false, Volume: > 0 };
        _engine?.SetVolume(volume);
        if (slider && volume > 0 && _engine?.IsMuted == true) _engine.SetMuted(false);
        if (!slider || (wasAudible && volume == 0))
        {
            if (volume == 0 && MuteBrand.Busy) return;
            ShowHud($"音量 {volume}%", volume == 0 ? "\uE74F" : "\uE767");
            if (volume == 0 && wasAudible) PlayMuteReaction();
        }
        else if (volume > 0 && MuteBrand.Busy)
        {
            MuteBrand.Reset();
            GestureHud.Visibility = Visibility.Collapsed;
        }
    }

    private void OnMiniMuteClick(object sender, RoutedEventArgs e)
    {
        if (_engine == null) return;
        ToggleUserMute();
    }

    private void UpdateMiniControlsVisibility()
    {
        var playing = _engine?.State == PlaybackState.Playing;
        var show = _miniControlsVisible || _pointerOverMiniOverlay || !playing;
        WebMiniControls.Opacity = show ? 1.0 : 0.0;
        WebMiniControls.IsHitTestVisible = show;
    }

    private void SyncMiniTimeAndProgress(double posSec, double maxSec)
    {
        SetTimeLabel(MiniTimeText, ref _miniTime, TimeSpan.FromSeconds(Math.Max(0, posSec)), TimeSpan.FromSeconds(Math.Max(0, maxSec)));
        var frac = maxSec > 0.5 ? Math.Clamp(posSec / maxSec, 0.0, 1.0) : 0.0;
        var totalW = WebMiniOverlay.Width > 10 ? WebMiniOverlay.Width : 364.0;
        MiniProgressFill.Width = Math.Round(totalW * frac, 1);
    }

    private bool IsInsideMiniControlsBar(DependencyObject? d)
    {
        for (; d != null && !ReferenceEquals(d, WebMiniOverlay); d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, WebMiniControls)) return true;
        return false;
    }

    private void OnWebLeftScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        TryPrefetchComments(WebLeftScroll);
        if (_mountedLayout != PlayerLayoutMode.Web) return;

        var inlineH = _webCachedInlineH > 100 ? _webCachedInlineH : WebVideoPlaceholder.Height;
        if (inlineH <= 100) { UpdateWebMeasurements(); return; }

        var scrollY = WebLeftScroll.VerticalOffset;
        var start = inlineH * 0.12;
        var band = Math.Max(110.0, inlineH * 0.56);
        var p = Math.Clamp((scrollY - start) / band, 0.0, 1.0);

        // 顶部未进入缩放带时仅做 0 成本 GPU TranslateY 跟随评论上移，零重排零 SwapChain 改动
        if (!_webTracking && !_webSettling && Math.Abs(p - _webDockProgress) < 0.001)
        {
            if (_webDockProgress <= 0.001)
                ApplyWebVideoTransformOnly(0.0);
            return;
        }

        if (!_webTracking && !_webSettling)
            PrepareWebMorphBase();

        _webSettling = false;
        _webTracking = true;
        _webDockTarget = p;
        _webLastScrollMs = Environment.TickCount64;
        EnsureWebMorphClock();
    }

    private void UpdateWebVideoGeometry() => UpdateWebMeasurements();

    /// <summary>
    /// 网页布局测量入口（仅在窗口尺寸变化 / 首次挂载 / 布局切换时更新一次基座尺寸）：
    /// 铁律：大小窗切换全程 VideoStageHost 维持恒定 (leftW x inlineH) 物理基座，
    /// 仅由 GPU CompositeTransform 驱动缩放到 (364 x 205)，SwapChainPanel 零 ResizeBuffers，彻底杜绝闪黑与掉帧！
    /// </summary>
    private void UpdateWebMeasurements(double? forceCommitProgress = null)
    {
        if (_mountedLayout != PlayerLayoutMode.Web || _disposed) return;
        var bodyW = BodyGrid.ActualWidth;
        var bodyH = BodyGrid.ActualHeight;
        if (bodyW < 500 || bodyH < 240) return;

        UpdateBodyClip();

        var leftW = Math.Max(320, bodyW - 400);
        var inlineH = Math.Round(Math.Clamp(leftW * 9.0 / 16.0, 260, Math.Max(300, bodyH - 88)));
        _webCachedLeftW = leftW;
        _webCachedInlineH = inlineH;
        if (Math.Abs(WebVideoPlaceholder.Height - inlineH) > 0.5)
            WebVideoPlaceholder.Height = inlineH;
        WebLeftPane.Margin = new Thickness(0);

        // 固定 VideoStageHost 尺寸为左栏 16:9 基准（仅窗口真实改变大小时才变动）
        if (double.IsNaN(VideoStageHost.Width) || Math.Abs(VideoStageHost.Width - leftW) > 0.5)
            VideoStageHost.Width = leftW;
        if (double.IsNaN(VideoStageHost.Height) || Math.Abs(VideoStageHost.Height - inlineH) > 0.5)
            VideoStageHost.Height = inlineH;
        if (VideoStageHost.Margin != new Thickness(0))
            VideoStageHost.Margin = new Thickness(0);
        VideoStageHost.RenderTransformOrigin = new Windows.Foundation.Point(0, 0);
        if (!ReferenceEquals(VideoStageHost.RenderTransform, _webVideoTransform))
            VideoStageHost.RenderTransform = _webVideoTransform;

        if (forceCommitProgress.HasValue)
        {
            var p = Math.Clamp(forceCommitProgress.Value, 0.0, 1.0);
            _webDockProgress = p;
            _webDockTarget = p;
            _webDockVelocity = 0;
            _webDocked = p >= 0.5;
            if (p <= 0.001 || p >= 0.999)
            {
                CommitWebDockRestingLayout(p >= 0.999);
            }
            else
            {
                PrepareWebMorphBase();
                ApplyWebMorphFrame(p);
            }
            return;
        }

        if (_webTracking || _webSettling)
        {
            StopWebMorphClock();
            _webDockProgress = _webDockTarget >= 0.5 ? 1.0 : 0.0;
            _webDockTarget = _webDockProgress;
            _webDockVelocity = 0;
        }
        else
        {
            var scrollY = WebLeftScroll.VerticalOffset;
            var shouldDock = _webDocked ? scrollY >= inlineH * 0.24 : scrollY >= inlineH * 0.36;
            _webDockProgress = shouldDock ? 1.0 : 0.0;
            _webDockTarget = _webDockProgress;
        }
        _webDocked = _webDockProgress >= 0.5;
        CommitWebDockRestingLayout(_webDocked);
    }

    private double MeasureDockAnchorY()
    {
        try
        {
            var pt = WebDockAnchor.TransformToVisual(BodyGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (!double.IsNaN(pt.Y) && pt.Y > 36)
            {
                // WebDockAnchor 在停靠前 Margin.Top=0、停靠后 Margin.Top=12/scale，统一换算成停靠槽位真实顶部 Y
                var topGap = WebDockAnchor.Margin.Top < 1.0 ? 12.0 : 0.0;
                _webCachedDockY = pt.Y + topGap;
            }
        }
        catch { }
        return _webCachedDockY;
    }

    private void PrepareWebMorphBase()
    {
        // 记录手势开始前 WebDockAnchor 在布局中已经占用的高度（0 或 217/scale px），
        // 动画全程绝不改写 WebDockAnchor.Height（零右栏 164 集重排卡顿！），仅用 GPU Translation.Y 丝滑推开下方列表。
        _webAnchorLayoutGap = WebDockAnchor.Height > 1 ? (WebDockAnchor.Height + WebDockAnchor.Margin.Top) : 0.0;
        MeasureDockAnchorY();

        var leftW = _webCachedLeftW > 100 ? _webCachedLeftW : Math.Max(320, BodyGrid.ActualWidth - 400);
        var inlineH = _webCachedInlineH > 100 ? _webCachedInlineH : Math.Round(leftW * 9.0 / 16.0);
        if (double.IsNaN(VideoStageHost.Width) || Math.Abs(VideoStageHost.Width - leftW) > 0.5)
            VideoStageHost.Width = leftW;
        if (double.IsNaN(VideoStageHost.Height) || Math.Abs(VideoStageHost.Height - inlineH) > 0.5)
            VideoStageHost.Height = inlineH;
        VideoStageHost.Margin = new Thickness(0);
        VideoStageHost.RenderTransformOrigin = new Windows.Foundation.Point(0, 0);
        if (!ReferenceEquals(VideoStageHost.RenderTransform, _webVideoTransform))
            VideoStageHost.RenderTransform = _webVideoTransform;
    }

    private void ApplyWebMorphFrame(double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        const double dockW = 364.0;
        var dockH = Math.Round(dockW * 9.0 / 16.0); // 205px
        var sideScale = Math.Max(0.5, ActiveSideScaleFactor);

        // 纯 GPU 位移推开右栏「简介 | 推荐」与下方列表（自动折算 SidePanelScaleHost 缩放倍率）：0 次重排，满帧 120Hz！
        var desiredGap = ((dockH + 12.0) / sideScale) * p;
        var shiftY = (float)(desiredGap - _webAnchorLayoutGap);
        SideTabsRow.Translation = new Vector3(0, shiftY, 0);
        SideSwipeHost.Translation = new Vector3(0, shiftY, 0);

        ApplyWebVideoTransformOnly(p);
        WebMiniOverlay.Visibility = Visibility.Collapsed;
    }

    private void ApplyWebVideoTransformOnly(double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        var leftW = _webCachedLeftW > 100 ? _webCachedLeftW : Math.Max(320, BodyGrid.ActualWidth - 400);
        var inlineH = _webCachedInlineH > 100 ? _webCachedInlineH : Math.Round(leftW * 9.0 / 16.0);
        const double dockW = 364.0;
        var dockH = Math.Round(dockW * 9.0 / 16.0);
        var dockY = _webCachedDockY > 40 ? _webCachedDockY : 188.0;

        var scrollY = WebLeftScroll.VerticalOffset;
        var startY = -Math.Min(scrollY, inlineH * 0.12);
        var targetX = leftW + 18.0;
        var curX = targetX * p;
        var curY = startY + (dockY - startY) * p;
        var curW = leftW + (dockW - leftW) * p;
        var curH = inlineH + (dockH - inlineH) * p;

        var sx = Math.Clamp(curW / Math.Max(1.0, leftW), 0.15, 2.0);
        var sy = Math.Clamp(curH / Math.Max(1.0, inlineH), 0.15, 2.0);

        _webVideoTransform.ScaleX = sx;
        _webVideoTransform.ScaleY = sy;
        _webVideoTransform.TranslateX = curX;
        _webVideoTransform.TranslateY = curY;

        // 仅在圆角发生明显变化时刷新单层宿主 CornerRadius，避免 120Hz 反复重建 SwapChainPanel 圆角裁切导致闪烁
        var radius = p <= 0.02 ? 0.0 : Math.Round(12.0 * p / Math.Max(0.25, Math.Min(sx, sy)), 0);
        if ((radius == 0 && _lastWebCornerRadius != 0) || Math.Abs(radius - _lastWebCornerRadius) >= 1.5)
        {
            _lastWebCornerRadius = radius;
            VideoStageHost.CornerRadius = new CornerRadius(radius);
        }

        // 缩小过程中平滑淡出全幅底栏，防止底栏被 0.41x 压扁发糊；完全停靠后由原生 1:1 WebMiniOverlay 接管
        if (p > 0.02)
        {
            var barAlpha = Math.Clamp(1.0 - p * 3.0, 0.0, 1.0);
            ControlBar.Opacity = barAlpha;
            ControlBar.IsHitTestVisible = barAlpha > 0.5;
        }
        else
        {
            ControlBar.Opacity = _controlBarVisible ? 1.0 : 0.0;
            ControlBar.IsHitTestVisible = _controlBarVisible;
        }
    }

    private void CommitWebDockRestingLayout(bool docked)
    {
        _webDocked = docked;
        var leftW = _webCachedLeftW > 100 ? _webCachedLeftW : Math.Max(320, BodyGrid.ActualWidth - 400);
        const double dockW = 364.0;
        var dockH = Math.Round(dockW * 9.0 / 16.0); // 205px
        var sideScale = Math.Max(0.5, ActiveSideScaleFactor);

        // 仅在完全静止时一次性落位 WebDockAnchor 并原子归零 GPU Translation.Y（像素无缝重合，零跳动）
        if (docked)
        {
            var anchorH = dockH / sideScale;
            var anchorTop = 12.0 / sideScale;
            WebDockAnchor.Height = anchorH;
            WebDockAnchor.Margin = new Thickness(18 / sideScale, anchorTop, 18 / sideScale, 0);
            _webAnchorLayoutGap = anchorH + anchorTop;
        }
        else
        {
            WebDockAnchor.Height = 0;
            WebDockAnchor.Margin = new Thickness(18 / sideScale, 0, 18 / sideScale, 0);
            _webAnchorLayoutGap = 0.0;
        }
        SideTabsRow.Translation = Vector3.Zero;
        SideSwipeHost.Translation = Vector3.Zero;

        // 刷新一次真实停靠 Y（仅在落位这一帧执行 1 次），绝不改动 VideoStageHost.Width/Height（零 SwapChain 闪黑！）
        SidePanelHost.UpdateLayout();
        var dockY = MeasureDockAnchorY();

        ApplyWebVideoTransformOnly(docked ? 1.0 : 0.0);

        if (docked)
        {
            WebMiniOverlay.Width = dockW;
            WebMiniOverlay.Height = dockH;
            WebMiniOverlay.Margin = new Thickness(leftW + 18, dockY, 0, 0);
            WebMiniOverlay.Visibility = Visibility.Visible;
            _miniControlsVisible = true;
            UpdateMiniControlsVisibility();
            SyncMiniTimeAndProgress(_engine?.Position.TotalSeconds ?? SeekSlider.Value, SeekSlider.Maximum);
            SyncMiniBufferingVisual();
        }
        else
        {
            WebMiniOverlay.Visibility = Visibility.Collapsed;
            SyncMiniBufferingVisual();
        }
    }

    private void EnsureWebMorphClock()
    {
        if (_webFrameAttached) return;
        _webFrameAttached = true;
        _webLastFrameTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnWebMorphFrame;
    }

    private void StopWebMorphClock()
    {
        _webTracking = false;
        _webSettling = false;
        if (!_webFrameAttached) return;
        _webFrameAttached = false;
        CompositionTarget.Rendering -= OnWebMorphFrame;
    }

    private void OnWebMorphFrame(object? sender, object e)
    {
        if (_disposed || _mountedLayout != PlayerLayoutMode.Web)
        {
            StopWebMorphClock();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_webLastFrameTicks, now).TotalSeconds, 0.001, 0.05);
        _webLastFrameTicks = now;

        if (_webTracking)
        {
            var omega = Math.Abs(_webDockTarget - _webDockProgress) > 0.55 ? 20.0 : 34.0;
            (_webDockProgress, _webDockVelocity) = SpringMotion.Advance(_webDockProgress, _webDockVelocity, _webDockTarget, dt, omega);
            ApplyWebMorphFrame(_webDockProgress);

            if (Environment.TickCount64 - _webLastScrollMs >= 140)
            {
                _webTracking = false;
                _webSettling = true;
                _webDockTarget = _webDockTarget >= 0.45 ? 1.0 : 0.0;
            }
            return;
        }

        if (_webSettling)
        {
            (_webDockProgress, _webDockVelocity) = SpringMotion.Advance(_webDockProgress, _webDockVelocity, _webDockTarget, dt, 22.0);
            ApplyWebMorphFrame(_webDockProgress);

            if (Math.Abs(_webDockProgress - _webDockTarget) < 0.002 && Math.Abs(_webDockVelocity) < 0.04)
            {
                _webDockProgress = _webDockTarget;
                _webDockVelocity = 0;
                StopWebMorphClock();
                CommitWebDockRestingLayout(_webDockProgress >= 0.5);
            }
        }
    }

    // ---- 金标联盟「一镜到底」120Hz 全场景共享元素展开/重定向/逆向收拢（1:1 复刻 WPF 澎湃 OS 4 双层绽放） ----

    /// <summary>
    /// 1:1 复刻原版 WPF PlayerWindow.WebLayout.cs UpdateDetectedVideoSize：
    /// 稿件元数据（已结合 dimension.rotate 校正）为权威真源，一旦写入则不再被底层解码器回调覆盖，
    /// 彻底杜绝旋转竖屏视频在「横屏 ↔ 竖屏」之间来回重排！
    /// </summary>
    private void UpdateDetectedVideoSize(int width, int height, bool fromMetadata = false)
    {
        if (_disposed || width <= 0 || height <= 0) return;
        if (!fromMetadata && _videoSizeFromMetadata && _detectedVideoWidth > 0 && _detectedVideoHeight > 0) return;

        var changed = _detectedVideoWidth != width || _detectedVideoHeight != height || (fromMetadata && !_videoSizeFromMetadata);
        _detectedVideoWidth = width;
        _detectedVideoHeight = height;
        if (fromMetadata) _videoSizeFromMetadata = true;
        if (!changed) return;

        ApplyLayoutMode();
        RetargetSeamlessTargetIfNeeded();
    }

    private void OnEngineVideoSizeChanged(int width, int height) =>
        UpdateDetectedVideoSize(width, height, fromMetadata: false);

    private async void OnFirstFramePresented()
    {
        if (_disposed) return;
        if (_awaitingStream) return;
        _readyForResume = true;
        CompleteVideoReturnIfReady();
        ResetStallTracking();
        var isBufferingNow = _engine?.State == PlaybackState.Buffering;
        if (!isBufferingNow)
        {
            _customLoadingText = null;
            HideLoadingOverlay();
        }
        HideErrorOverlay();
        if (LoadingPosterImg.Visibility == Visibility.Visible)
        {
            LoadingPosterImg.Opacity = 0.0;
            await Task.Delay(160);
            if (!_disposed && LoadingPosterImg.Opacity <= 0.01)
                LoadingPosterImg.Visibility = Visibility.Collapsed;
        }
        if (!_disposed && _engine?.State == PlaybackState.Buffering)
            RefreshBufferingOverlayLabels(forceShow: true);
    }

    public void RefreshScaleMetrics()
    {
        if (_disposed) return;
        ApplyLayoutMode();
        if (_engine != null && VideoSwapChainPanel.ActualWidth > 32 && VideoSwapChainPanel.ActualHeight > 32)
        {
            var dpi = CurrentMonitorDpiScale();
            _engine.ResizeViewport(VideoSwapChainPanel.ActualWidth, VideoSwapChainPanel.ActualHeight, dpi, dpi);
        }
    }

    /// <summary>逆向一镜到底关闭瞬间立刻静音暂停（<1ms），不阻塞主线程。</summary>
    public void PauseForSeamlessClose()
    {
        try
        {
            _engine?.Pause();
            _engine?.SetMuted(true);
        }
        catch { }
    }

    /// <summary>关闭播放器时在主窗口 GPU 合成层触发 120Hz 逆向一镜到底（容器壳体 + 等比封面同步收回源视频卡片 + 源卡回弹）。</summary>
    public bool TriggerReturnMorphToMainWindow(Action? onReadyToHideSource = null, Action? onComplete = null,
        WinUiSeamlessTransition.SeamlessAnchor? destination = null)
    {
        if (_disposed || _isFullscreen) return false;
        var mainWin = WinUiSeamlessTransition.MainWindow;
        if (mainWin == null) return false;
        if (mainWin.Content is not FrameworkElement mainContent) return false;
        var hostPanel = mainContent is Panel p ? p : null;
        if (hostPanel is ScaleLayoutHost slh && slh.Children.Count > 0 && slh.Children[0] is Panel inner)
            hostPanel = inner;
        if (hostPanel == null) return false;

        var srcWin = _hostWindow ?? mainWin;
        if (!WinUiSeamlessTransition.TryGetScreenPixelRect(srcWin, _pullHandoff ? VideoStage : VideoStageHost, out var stageScreenRect))
            return false;

        Windows.Foundation.Rect? playerWinScreenRect = null;
        if (WinUiSeamlessTransition.TryGetScreenPixelRect(srcWin, LayoutRoot, out var winRect))
            playerWinScreenRect = winRect;

        var startRadius = _pullHandoff ? VideoStage.CornerRadius.TopLeft*_pullTransform.ScaleX : _mountedLayout == PlayerLayoutMode.Web && _webDockProgress >= 0.5 ? 12.0 : 0.0;
        var anchor = destination ?? (_returnAnchor?.Bvid == _activeBvid ? _returnAnchor : null);
        var img = _currentCoverImage ?? LoadingPosterImg.Source ?? anchor?.CoverImage;
        var url = _currentCoverUrl ?? anchor?.CoverUrl;
        return WinUiSeamlessTransition.PlayReturnMorph(
            mainWin, hostPanel, stageScreenRect, startRadius, img, url, anchor, playerWinScreenRect,
            onReadyToHideSource, onComplete, fromPull: _pullHandoff, stage: VideoStage, player: LayoutRoot, engine: _engine);
    }

    private void ShowLoadingPoster(ImageSource? coverImage, string? coverUrl)
    {
        _currentCoverImage = coverImage;
        if (!string.IsNullOrWhiteSpace(coverUrl)) _currentCoverUrl = coverUrl;
        if (coverImage != null)
        {
            LoadingPosterImg.Source = coverImage;
            LoadingPosterImg.Opacity = 1.0;
            LoadingPosterImg.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(coverUrl))
        {
            WinUiImageCache.SetDecodeWidth(LoadingPosterImg, 720);
            WinUiImageCache.SetUrl(LoadingPosterImg, coverUrl);
            LoadingPosterImg.Opacity = 1.0;
            LoadingPosterImg.Visibility = Visibility.Visible;
        }
    }

    private void ArmSeamlessEntry(string bvid, WinUiSeamlessTransition.SeamlessAnchor previewAnchor)
    {
        StopSeamlessMorph(restoreUi: false);
        _pendingSeamlessBvid = bvid;

        // 尽早注入列表/封面携带的视频宽高，让「竖屏优化」在首帧起飞时即指向左侧竖屏列
        if (previewAnchor.VideoWidth > 0 && previewAnchor.VideoHeight > 0)
        {
            _detectedVideoWidth = previewAnchor.VideoWidth;
            _detectedVideoHeight = previewAnchor.VideoHeight;
        }
        else if (previewAnchor.CoverImage is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bs &&
                 bs.PixelWidth > 0 && bs.PixelHeight > bs.PixelWidth * 1.05)
        {
            _detectedVideoWidth = bs.PixelWidth;
            _detectedVideoHeight = bs.PixelHeight;
        }

        // 首帧同步复用已解码封面到英雄卡片 + 视频舞台 LoadingPoster（动画落位后到首帧出画全程零黑闪！）
        if (previewAnchor.CoverImage != null)
            SeamlessHeroImg.Source = previewAnchor.CoverImage;
        else if (!string.IsNullOrWhiteSpace(previewAnchor.CoverUrl))
        {
            WinUiImageCache.SetDecodeWidth(SeamlessHeroImg, 720);
            WinUiImageCache.SetUrl(SeamlessHeroImg, previewAnchor.CoverUrl);
        }
        ShowLoadingPoster(previewAnchor.CoverImage, previewAnchor.CoverUrl);

        _seamlessHasBackdropImg = previewAnchor.SourceWindowBackdrop != null;
        SeamlessBackdropImg.Source = previewAnchor.SourceWindowBackdrop;
        SeamlessBackdropImg.Opacity = _seamlessHasBackdropImg ? 1.0 : 0.0;

        SeamlessMorphOverlay.Visibility = Visibility.Visible;
        SeamlessMorphOverlay.Opacity = 1.0;
        SeamlessHeroCard.Opacity = 0.0;
        SeamlessPlayerShell.Visibility = Visibility.Collapsed;
        SeamlessBackdrop.Opacity = 0.0;

        if (IsLoaded && LayoutRoot.ActualWidth > 64 && XamlRoot != null)
        {
            TryStartPendingSeamlessEntry();
        }
    }

    private void TryStartPendingSeamlessEntry()
    {
        var bvid = _pendingSeamlessBvid;
        if (_disposed || string.IsNullOrWhiteSpace(bvid)) return;

        if (LayoutRoot.ActualWidth < 64 || XamlRoot == null)
        {
            // 最多退避等待 20 帧，避免窗口未就绪或已隐藏时在 UI Dispatcher 上无限自旋
            if (++_seamlessRetryCount > 20)
            {
                _pendingSeamlessBvid = null;
                StopSeamlessMorph(restoreUi: true);
                return;
            }
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryStartPendingSeamlessEntry);
            return;
        }
        _seamlessRetryCount = 0;

        _pendingSeamlessBvid = null;
        if (!WinUiSeamlessTransition.TryConsume(bvid, _hostWindow, LayoutRoot, out var anchor, out var startRect))
        {
            StopSeamlessMorph(restoreUi: true);
            return;
        }

        if (anchor.VideoWidth > 0 && anchor.VideoHeight > 0)
        {
            _detectedVideoWidth = anchor.VideoWidth;
            _detectedVideoHeight = anchor.VideoHeight;
        }
        ApplyLayoutMode();
        LayoutRoot.UpdateLayout();

        var targetRect = ResolveVideoStageTargetRectInRoot();
        if (targetRect.Width < 32 || targetRect.Height < 32)
        {
            StopSeamlessMorph(restoreUi: true);
            return;
        }

        _seamlessStartRect = startRect;
        _seamlessEndRect = targetRect;
        _seamlessCurrentRect = startRect;
        _seamlessShellStartRect = startRect;
        _seamlessShellEndRect = new Windows.Foundation.Rect(0, 0, Math.Max(64, LayoutRoot.ActualWidth), Math.Max(64, LayoutRoot.ActualHeight));
        _seamlessStartRadius = Math.Max(6.0, anchor.CornerRadius);
        _seamlessEndRadius = _mountedLayout == PlayerLayoutMode.Web && _webDockProgress >= 0.5 ? 12.0 : 0.0;
        _seamlessLastHeroRadius = -1;
        _seamlessProgress = 0.0;
        _seamlessVelocity = 0.0;
        _seamlessOmega = SpringMotion.HyperOmegaContainer;
        _seamlessRunning = true;
        _seamlessFadingOut = false;
        _seamlessHoldFrames = _seamlessHasBackdropImg ? 2 : 0;
        _seamlessStartedAtMs = Environment.TickCount64;

        if (anchor.CoverImage != null)
            SeamlessHeroImg.Source = anchor.CoverImage;
        else if (!string.IsNullOrWhiteSpace(anchor.CoverUrl))
        {
            WinUiImageCache.SetDecodeWidth(SeamlessHeroImg, 720);
            WinUiImageCache.SetUrl(SeamlessHeroImg, anchor.CoverUrl);
        }
        ShowLoadingPoster(anchor.CoverImage, anchor.CoverUrl);

        _seamlessHasBackdropImg = anchor.SourceWindowBackdrop != null;
        SeamlessBackdropImg.Source = anchor.SourceWindowBackdrop;

        SeamlessMorphOverlay.Visibility = Visibility.Visible;
        SeamlessMorphOverlay.Opacity = 1.0;
        SeamlessHeroCard.Opacity = 1.0;
        SeamlessPlayerShell.Visibility = _seamlessHasBackdropImg ? Visibility.Visible : Visibility.Collapsed;
        ApplySeamlessMorphFrame(0.0);

        if (!_seamlessFrameAttached)
        {
            _seamlessFrameAttached = true;
            _seamlessLastFrameTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnSeamlessMorphFrame;
        }
    }

    private void RetargetSeamlessTargetIfNeeded()
    {
        if (!_seamlessRunning || _seamlessFadingOut || _disposed) return;
        LayoutRoot.UpdateLayout();
        var nextEnd = ResolveVideoStageTargetRectInRoot();
        if (nextEnd.Width < 32 || nextEnd.Height < 32) return;
        if (Math.Abs(nextEnd.X - _seamlessEndRect.X) < 4 && Math.Abs(nextEnd.Y - _seamlessEndRect.Y) < 4 &&
            Math.Abs(nextEnd.Width - _seamlessEndRect.Width) < 4 && Math.Abs(nextEnd.Height - _seamlessEndRect.Height) < 4)
            return;

        // 播放元数据中途抵达触发场景切换（如普通→竖屏优化）：保留当前位置与速度向量丝滑改道
        _seamlessStartRect = _seamlessCurrentRect.Width >= 8 ? _seamlessCurrentRect : _seamlessStartRect;
        _seamlessStartRadius = SpringMotion.InterpolateRadius(_seamlessStartRadius, _seamlessEndRadius, _seamlessProgress);
        _seamlessEndRect = nextEnd;
        _seamlessEndRadius = _mountedLayout == PlayerLayoutMode.Web && _webDockProgress >= 0.5 ? 12.0 : 0.0;
        _seamlessProgress = 0.0;
        _seamlessVelocity = Math.Clamp(_seamlessVelocity * 0.5, 0, 3.0);
        _seamlessOmega = SpringMotion.HyperOmegaInterrupt;
    }

    private Windows.Foundation.Rect ResolveVideoStageTargetRectInRoot()
    {
        var rootW = LayoutRoot.ActualWidth > 100 ? LayoutRoot.ActualWidth : 1280;
        var rootH = LayoutRoot.ActualHeight > 100 ? LayoutRoot.ActualHeight : 760;
        var topH = _isFullscreen ? 0.0 : TopBarRow.Height.Value;
        var bodyH = Math.Max(200, rootH - topH);

        if (_mountedLayout == PlayerLayoutMode.TabletPortrait)
        {
            var th = Math.Clamp(rootW * 9.0 / 16.0, 220, Math.Max(260, rootH * 0.52));
            return new Windows.Foundation.Rect(0, topH, rootW, th);
        }
        var railW = (_isFullscreen || _isFillWindow) ? 0.0 : 400.0;
        var leftW = Math.Max(320, rootW - railW);
        if (_mountedLayout == PlayerLayoutMode.Portrait)
        {
            var aspect = _detectedVideoHeight > 0 ? (double)_detectedVideoWidth / _detectedVideoHeight : 9.0 / 16.0;
            var portraitW = Math.Round(Math.Clamp(bodyH * aspect, 260, Math.Max(280, leftW * 0.56)));
            return new Windows.Foundation.Rect(0, topH, portraitW, bodyH);
        }
        if (_mountedLayout == PlayerLayoutMode.Web)
        {
            var inlineH = Math.Round(Math.Clamp(leftW * 9.0 / 16.0, 260, Math.Max(300, bodyH - 88)));
            return new Windows.Foundation.Rect(0, topH, leftW, inlineH);
        }
        try
        {
            if (VideoStageHost.ActualWidth >= 32 && VideoStageHost.ActualHeight >= 32)
            {
                var pt = VideoStageHost.TransformToVisual(LayoutRoot).TransformPoint(new Windows.Foundation.Point(0, 0));
                return new Windows.Foundation.Rect(pt.X, pt.Y, VideoStageHost.ActualWidth, VideoStageHost.ActualHeight);
            }
        }
        catch { }
        return new Windows.Foundation.Rect(0, topH, leftW, bodyH);
    }

    private void ApplySeamlessMorphFrame(double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        var rect = SpringMotion.InterpolateRect(_seamlessStartRect, _seamlessEndRect, p);
        _seamlessCurrentRect = rect;

        var baseW = Math.Max(16.0, Math.Max(_seamlessStartRect.Width, _seamlessEndRect.Width));
        var baseH = Math.Max(16.0, Math.Max(_seamlessStartRect.Height, _seamlessEndRect.Height));
        if (Math.Abs(SeamlessHeroCard.Width - baseW) > 0.5) SeamlessHeroCard.Width = baseW;
        if (Math.Abs(SeamlessHeroCard.Height - baseH) > 0.5) SeamlessHeroCard.Height = baseH;

        var sx = Math.Max(0.02, rect.Width / baseW);
        var sy = Math.Max(0.02, rect.Height / baseH);
        SeamlessHeroTransform.ScaleX = sx;
        SeamlessHeroTransform.ScaleY = sy;
        SeamlessHeroTransform.TranslateX = rect.X;
        SeamlessHeroTransform.TranslateY = rect.Y;

        // 等比 UniformToFill 补偿，确保 16:9 横卡 ↔ 9:16 竖屏优化舞台零拉伸变形
        var (artSx, artSy) = SpringMotion.ComputeAspectPreservingInnerScale(sx, sy);
        SeamlessHeroArtScale.ScaleX = artSx;
        SeamlessHeroArtScale.ScaleY = artSy;

        var r = Math.Clamp(SpringMotion.InterpolateRadius(_seamlessStartRadius, _seamlessEndRadius, p) / Math.Max(0.2, Math.Min(sx, sy)), 0, 28);
        if (Math.Abs(r - _seamlessLastHeroRadius) >= 1.2 || (r <= 0.1 && _seamlessLastHeroRadius != 0))
        {
            _seamlessLastHeroRadius = r;
            SeamlessHeroCard.CornerRadius = new CornerRadius(r);
        }

        if (_seamlessHasBackdropImg)
        {
            // 跨窗新开场景：主窗口快照作为底景，澎湃 OS 4 容器壳体与封面同步从被点卡片绽放到全窗口
            var shellW = Math.Max(64.0, _seamlessShellEndRect.Width);
            var shellH = Math.Max(64.0, _seamlessShellEndRect.Height);
            if (Math.Abs(SeamlessPlayerShell.Width - shellW) > 0.5) SeamlessPlayerShell.Width = shellW;
            if (Math.Abs(SeamlessPlayerShell.Height - shellH) > 0.5) SeamlessPlayerShell.Height = shellH;

            var shellP = SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.0, 0.88));
            var shellRect = SpringMotion.InterpolateRect(_seamlessShellStartRect, _seamlessShellEndRect, shellP);
            SeamlessShellTransform.ScaleX = Math.Max(0.02, shellRect.Width / shellW);
            SeamlessShellTransform.ScaleY = Math.Max(0.02, shellRect.Height / shellH);
            SeamlessShellTransform.TranslateX = shellRect.X;
            SeamlessShellTransform.TranslateY = shellRect.Y;
            SeamlessPlayerShell.Visibility = Visibility.Visible;
            SeamlessPlayerShell.Opacity = 0.52 + 0.48 * shellP;

            var dim = SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.0, 0.55));
            SeamlessBackdrop.Opacity = dim * 0.28;
            SeamlessBackdropImg.Opacity = 1.0 - SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.78, 1.0));

            // 保持底层 TopBar / SidePanel 全程 Opacity=1（零整棵子树离屏重绘卡顿），由上层 SeamlessPlayerShell 统一绽放过渡
            PlayerTopBar.Opacity = 1.0;
            SidePanelHost.Opacity = 1.0;
            SidePanelHost.Translation = Vector3.Zero;
            VideoStageHost.Opacity = 1.0;
        }
        else
        {
            // 同窗/平板内嵌/右侧推荐连播场景：轻柔景深浮层 + 英雄封面原地飞跃，绝不整窗变黑
            SeamlessPlayerShell.Visibility = Visibility.Collapsed;
            SeamlessBackdropImg.Opacity = 0.0;
            var lift = SpringMotion.SmoothStep(Math.Sin(p * Math.PI));
            SeamlessBackdrop.Opacity = lift * 0.30;
            var dissolve = SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.82, 1.0));
            SeamlessHeroCard.Opacity = 1.0 - dissolve * 0.95;
            PlayerTopBar.Opacity = 1.0;
            SidePanelHost.Opacity = 1.0;
            SidePanelHost.Translation = Vector3.Zero;
            VideoStageHost.Opacity = 1.0;
        }
    }

    private void OnSeamlessMorphFrame(object? sender, object e)
    {
        if (_disposed)
        {
            StopSeamlessMorph(restoreUi: false);
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_seamlessHoldFrames > 0)
        {
            _seamlessHoldFrames--;
            _seamlessLastFrameTicks = now;
            ApplySeamlessMorphFrame(0.0);
            return;
        }

        var rawDt = Stopwatch.GetElapsedTime(_seamlessLastFrameTicks, now).TotalSeconds;
        var dt = _seamlessProgress < 0.0001 ? 0.008 : Math.Clamp(rawDt, 0.001, 0.033);
        _seamlessLastFrameTicks = now;

        if (_seamlessRunning && !_seamlessFadingOut)
        {
            (_seamlessProgress, _seamlessVelocity) = SpringMotion.Advance(
                _seamlessProgress, _seamlessVelocity, 1.0, dt, _seamlessOmega);
            ApplySeamlessMorphFrame(_seamlessProgress);

            if (Math.Abs(1.0 - _seamlessProgress) < 0.0045 && Math.Abs(_seamlessVelocity) < 0.06)
            {
                _seamlessProgress = 1.0;
                ApplySeamlessMorphFrame(1.0);
                _seamlessFadingOut = true;
                _seamlessFadeStartTicks = now;
            }
            return;
        }

        if (_seamlessFadingOut)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_seamlessFadeStartTicks, now).TotalMilliseconds;
            var alpha = 1.0 - Math.Clamp(elapsedMs / 130.0, 0.0, 1.0);
            SeamlessMorphOverlay.Opacity = alpha;
            if (elapsedMs >= 130.0)
                StopSeamlessMorph(restoreUi: true);
        }
    }

    private void StopSeamlessMorph(bool restoreUi)
    {
        _pendingSeamlessBvid = null;
        _seamlessRunning = false;
        _seamlessFadingOut = false;
        _seamlessHasBackdropImg = false;
        _seamlessHoldFrames = 0;
        _seamlessLastHeroRadius = -1;
        if (_seamlessFrameAttached)
        {
            _seamlessFrameAttached = false;
            CompositionTarget.Rendering -= OnSeamlessMorphFrame;
        }
        SeamlessMorphOverlay.Visibility = Visibility.Collapsed;
        SeamlessMorphOverlay.Opacity = 1.0;
        SeamlessPlayerShell.Visibility = Visibility.Collapsed;
        SeamlessHeroCard.Opacity = 1.0;
        SeamlessHeroArtScale.ScaleX = 1.0;
        SeamlessHeroArtScale.ScaleY = 1.0;
        SeamlessBackdropImg.Source = null;
        SeamlessBackdropImg.Opacity = 0.0;
        SeamlessBackdrop.Opacity = 0.0;
        if (restoreUi)
        {
            PlayerTopBar.Opacity = 1.0;
            SidePanelHost.Opacity = 1.0;
            SidePanelHost.Translation = Vector3.Zero;
            VideoStageHost.Opacity = 1.0;
        }
    }

    private void UpdatePortraitVideoGeometry()
    {
        if (_mountedLayout != PlayerLayoutMode.Portrait) return;
        var bodyW = BodyGrid.ActualWidth;
        var bodyH = BodyGrid.ActualHeight;
        if (bodyW < 500 || bodyH < 240) return;

        var leftW = Math.Max(320, bodyW - 400);
        var aspect = _detectedVideoHeight > 0 ? (double)_detectedVideoWidth / _detectedVideoHeight : 9.0 / 16.0;
        var portraitW = Math.Round(Math.Clamp(bodyH * aspect, 260, Math.Max(280, leftW * 0.56)));

        VideoStageHost.Width = portraitW;
        VideoStageHost.Height = bodyH;
        VideoStageHost.Margin = new Thickness(0);
        VideoStageHost.CornerRadius = new CornerRadius(0);
        VideoStage.CornerRadius = new CornerRadius(0);
        WebLeftPane.Margin = new Thickness(portraitW, 0, 0, 0);

        UpdateControlBarCompactness(portraitW, bodyH);
        WebMiniOverlay.Visibility = Visibility.Collapsed;
    }

    private void ApplyCompactControls(bool compact)
    {
        if (compact)
        {
            UpdateControlBarCompactness(360, 480);
            return;
        }
        var w = VideoStageHost.ActualWidth > 32 ? VideoStageHost.ActualWidth : 900;
        var h = VideoStageHost.ActualHeight > 32 ? VideoStageHost.ActualHeight : 540;
        UpdateControlBarCompactness(w, h);
    }

    /// <summary>
    /// 响应任意小窗/窄屏/竖屏三列/分屏赏图 34% 视频舞台尺寸，逐级折叠非核心按钮与弹幕输入框，
    /// 确保播控栏在小窗状态下始终居中对齐、零裁剪、零重叠！
    /// </summary>
    private void UpdateControlBarCompactness(double stageW, double stageH)
    {
        if (stageW <= 0) return;
        var hideDanmakuInput = stageW < 760;
        var hideSecondaryBtns = stageW < 540;
        var ultraCompact = stageW < 430;
        var shortStage = stageH > 0 && stageH < 250;

        DanmakuInputBoxHost.Visibility = hideDanmakuInput ? Visibility.Collapsed : Visibility.Visible;
        BtnCompactSendDanmaku.Visibility = hideDanmakuInput ? Visibility.Visible : Visibility.Collapsed;
        BtnSubtitle.Visibility = hideSecondaryBtns ? Visibility.Collapsed : Visibility.Visible;
        BtnDanmakuSettings.Visibility = hideSecondaryBtns ? Visibility.Collapsed : Visibility.Visible;
        BtnRate.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        UpdateEnhancementButtonVisual();

        ControlBar.Padding = shortStage
            ? new Thickness(10, 4, 10, 4)
            : (hideSecondaryBtns ? new Thickness(10, 6, 10, 6) : new Thickness(14, 8, 14, 8));
        TimeText.FontSize = ultraCompact ? 11 : 12;
        var btnDim = ultraCompact ? 32.0 : 36.0;
        BtnPlayPause.Width = ultraCompact ? 34.0 : 38.0;
        BtnPlayPause.Height = ultraCompact ? 34.0 : 38.0;
        BtnVolume.Width = BtnVolume.Height = btnDim;
        BtnDanmakuToggle.Width = BtnDanmakuToggle.Height = btnDim;
        BtnFullscreen.Width = BtnFullscreen.Height = btnDim;
    }

    private void OnWebBackToVideoClick(object sender, RoutedEventArgs e)
    {
        WebLeftScroll.ChangeView(null, 0, null);
    }

    // ---- 引擎回调与控制 ----

    private float CurrentMonitorDpiScale()
    {
        // 仅平板内嵌模式位于 MainWindow.UiScaleHost 内；桌面独立播放器视频区始终保持原生 1:1 清晰度，不受右侧栏软件缩放影响
        var uiFactor = _embeddedMode ? WinUiScale.Factor : 1.0;
        if (_hostWindow != null)
            return (float)Math.Clamp(WindowChromeHelper.GetDpiScale(_hostWindow) * uiFactor, 0.5, 4.0);
        if (XamlRoot != null && XamlRoot.RasterizationScale > 0)
            return (float)Math.Clamp(XamlRoot.RasterizationScale * uiFactor, 0.5, 4.0);
        return MathF.Max(1f, VideoSwapChainPanel.CompositionScaleX);
    }

    private void OnSwapChainSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var dpi = CurrentMonitorDpiScale();
        _engine?.ResizeViewport(e.NewSize.Width, e.NewSize.Height, dpi, dpi);
    }

    private void OnSwapChainScaleChanged(SwapChainPanel sender, object args)
    {
        // 关键修复：网页布局大小窗 GPU 缩放会连续触发 CompositionScaleChanged！
        // 若此时调用 ResizeViewport 会每帧触发 DXGI SwapChain.ResizeBuffers，正是严重卡顿与闪黑的直接元凶！
        if (_mountedLayout == PlayerLayoutMode.Web || HasHomePull) return;
        var dpi = CurrentMonitorDpiScale();
        _engine?.ResizeViewport(sender.ActualWidth, sender.ActualHeight, dpi, dpi);
    }

    private (long, long)? _mainTime, _miniTime;

    private static void SetTimeLabel(TextBlock text, ref (long, long)? previous, TimeSpan position, TimeSpan duration)
    {
        var key = (position.Ticks / TimeSpan.TicksPerSecond, duration.Ticks / TimeSpan.TicksPerSecond);
        if (previous == key) return;
        previous = key;
        text.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
    }

    private void OnPositionChanged(TimeSpan pos)
    {
        if (_videoHistory.HasPreparedReturn) CompleteVideoReturnIfReady();
        if (_disposed) return;
        if (Environment.TickCount64 - _islandProgressTick >= 500)
        {
            _islandProgressTick = Environment.TickCount64;
            Owner?.UpdateProgress(this);
            SampleMusic(_islandProgressTick);
        }
        if (_islandParked || _seekingByDrag || _ptpVideoActive || _touchSession?.Action == PlayerTouchAction.Seek) return;
        bool mini = WebMiniOverlay.Visibility == Visibility.Visible;
#if WINDOWS
        if (_engine != null) _engine.HiddenTimeline = !_controlBarVisible && !mini;
#endif
        if (!_controlBarVisible && !mini) return;
        var max = SeekSlider.Maximum;
        var val = Math.Clamp(pos.TotalSeconds, SeekSlider.Minimum, max);
        if (_controlBarVisible)
        {
            _updatingSlider = true;
            try { SeekSlider.Value = val; }
            finally { _updatingSlider = false; }
            SetTimeLabel(TimeText, ref _mainTime, pos, TimeSpan.FromSeconds(max));
        }
        if (mini) SyncMiniTimeAndProgress(val, max);
    }

    private void OnDurationChanged(TimeSpan dur)
    {
        _updatingSlider = true;
        SeekSlider.Maximum = Math.Max(1, dur.TotalSeconds);
        _mainTime = null;
        TimeText.Text = $"{FormatTime(TimeSpan.FromSeconds(SeekSlider.Value))} / {FormatTime(dur)}";
        SyncMiniTimeAndProgress(SeekSlider.Value, SeekSlider.Maximum);
        _updatingSlider = false;
        RenderSponsorMarks();
        UpdateResumeHint();
    }

    private void OnStateChanged(PlaybackState state)
    {
        var playing = state == PlaybackState.Playing;
        if (state is PlaybackState.Playing or PlaybackState.Paused) CompleteVideoReturnIfReady();
        if (!playing)
        {
            LeaveMusicDomain();
        }
        if (playing && _islandParked) ScheduleIslandCooling();
        if (playing && IsPlayingInIsland) Owner?.FocusAudio(this);
        else Owner?.RenderIslands();
        var showPause = PlaybackStateResolver.ShouldShowPauseIcon(state, _engine?.IsPausedByUser ?? false);
        PlayPauseIcon.IsPause = showPause;
        PlayPauseIcon.Refresh();
        MiniPlayPauseIcon.IsPause = showPause;
        MiniPlayPauseIcon.Refresh();
        UpdateMiniControlsVisibility();

        if (state == PlaybackState.Opening)
        {
            _bufferingDelayTimer?.Stop();
            _softStallBuffering = false;
            ResetStallTracking();
            ShowLoadingOverlay(_customLoadingText ?? "正在加载视频…", isMidPlaybackBuffering: false);
        }
        else if (state == PlaybackState.Buffering)
        {
            _softStallBuffering = false;
            ResetStallTracking();
            // paused-for-cache 或遮罩本已可见时立即显示缓冲转圈与文字；
            // 短暂 seek / core-idle 延迟 160ms 显示，避免已缓存片段快进时闪屏，同时不错过任何真实网络卡顿
            if (_engine?.IsPausedForCache == true || LoadingOverlay.Visibility == Visibility.Visible)
            {
                _bufferingDelayTimer?.Stop();
                RefreshBufferingOverlayLabels(forceShow: true);
            }
            else
            {
                ScheduleDelayedBufferingOverlay();
            }
        }
        else
        {
            _bufferingDelayTimer?.Stop();
            _softStallBuffering = false;
            _customLoadingText = null;
            ResetStallTracking();
            HideLoadingOverlay();
        }

        if (playing)
        {
            EndOverlay.Visibility = Visibility.Collapsed;
            ResetControlAutoHide();
        }
        else
        {
            SetControlBarVisible(true);
        }

        if (_smtc == null || (_detail == null && !string.IsNullOrWhiteSpace(TopTitleText.Text)))
            SyncSmtcMetadata();
        _smtc?.UpdatePlaybackState(state);
        if (_engine != null && state is PlaybackState.Playing or PlaybackState.Paused)
            _smtc?.UpdateTimeline(_engine.Position, _engine.Duration, force: true);
    }

    private void ScheduleDelayedBufferingOverlay()
    {
        if (_bufferingDelayTimer == null)
        {
            _bufferingDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            _bufferingDelayTimer.Tick += (_, _) =>
            {
                _bufferingDelayTimer.Stop();
                if (!_disposed && _engine?.State == PlaybackState.Buffering)
                    RefreshBufferingOverlayLabels(forceShow: true);
            };
        }
        _bufferingDelayTimer.Stop();
        _bufferingDelayTimer.Start();
    }

    private void ResetStallTracking()
    {
        _lastProgressPosSec = _engine?.Position.TotalSeconds ?? -1;
        _lastProgressRenderedFrames = _engine?.RenderedFrames ?? -1;
        _progressStallStartTick = 0;
    }

    private void RefreshBufferingOverlayLabels(bool forceShow)
    {
        if (_disposed || _engine == null || !_engine.IsInitialized) return;
        var st = _softStallBuffering ? PlaybackState.Buffering : _engine.State;
        if (st is not (PlaybackState.Opening or PlaybackState.Buffering)) return;

        var snap = _engine.GetBufferingSnapshot();
        var isMidBuffering = st == PlaybackState.Buffering && string.IsNullOrEmpty(_customLoadingText);
        var (primary, secondary) = PlaybackStateResolver.FormatBufferingLabels(
            st,
            snap.BufferingPercent,
            snap.CacheSpeedBytesPerSec,
            snap.IsSeeking,
            isLive: false,
            customPrimary: st == PlaybackState.Opening ? _customLoadingText : null);
        _lastBufferingLabelRefreshTick = Environment.TickCount64;

        if (forceShow || LoadingOverlay.Visibility == Visibility.Visible)
        {
            ShowLoadingOverlay(primary, isMidPlaybackBuffering: isMidBuffering, subText: secondary, preserveCustomText: true);
        }
    }

    private void ShowLoadingOverlay(string text, bool isMidPlaybackBuffering = false, string? subText = null, bool preserveCustomText = false)
    {
        if (!preserveCustomText)
            _customLoadingText = isMidPlaybackBuffering ? null : text;

        // 首帧封面承接期间绝不用重黑遮罩盖住封面（消除一镜到底落位瞬间的暗闪）；
        // 播放中途网络缓冲采用轻柔压暗 + 居中清晰磨砂胶囊，既看清画面又明确提示正在缓冲。
        var posterHolding = LoadingPosterImg.Visibility == Visibility.Visible && LoadingPosterImg.Opacity > 0.1;
        var alpha = posterHolding ? (byte)0x24 : (isMidPlaybackBuffering ? (byte)0x52 : (byte)0x8A);
        LoadingOverlay.Background = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        LoadingKaomoji.Visibility = isMidPlaybackBuffering ? Visibility.Collapsed : Visibility.Visible;
        LoadingText.Text = text;
        var hasSub = !string.IsNullOrWhiteSpace(subText);
        LoadingSubText.Text = hasSub ? subText! : "";
        LoadingSubText.Visibility = hasSub ? Visibility.Visible : Visibility.Collapsed;
        MiniBufferingText.Text = text;
        VideoBufferingRing.IsActive = true;
        LoadingOverlay.Visibility = Visibility.Visible;
        SyncMiniBufferingVisual();
    }

    private void HideLoadingOverlay()
    {
        VideoBufferingRing.IsActive = false;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        LoadingSubText.Visibility = Visibility.Collapsed;
        SyncMiniBufferingVisual();
    }

    private void SyncMiniBufferingVisual()
    {
        var active = LoadingOverlay.Visibility == Visibility.Visible;
        var miniVisible = WebMiniOverlay.Visibility == Visibility.Visible && _webDocked;
        var showMini = active && miniVisible;
        MiniBufferingBadge.Visibility = showMini ? Visibility.Visible : Visibility.Collapsed;
        MiniBufferingRing.IsActive = showMini;
        // 停靠小窗时由原生 1:1 MiniBufferingBadge 承接缓冲提示，隐藏被 0.41x 缩小的 LoadingCard 避免重影
        LoadingCard.Visibility = showMini ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnErrorOccurred(string msg)
    {
        if (_disposed) return;

        // 主 CDN 节点 403 / 断流 / 连接失败时，先按顺序自动切换备用 CDN 线路重试，全部耗尽后再弹出错误浮层
        var isGpuReset = !string.IsNullOrEmpty(msg) && msg.Contains("显卡渲染设备", StringComparison.Ordinal);
        if (!isGpuReset
            && _activeStreamSessionGen == _playbackSessionGen
            && _activeStreamMyGen == _streamGen
            && _activeStreamBackupIndex < _activeStreamTotalBackups
            && _engine != null && _engine.IsInitialized)
        {
            var idx = _activeStreamBackupIndex++;
            var nextVideo = idx < _activeStreamBackups.Count ? _activeStreamBackups[idx] : _activeVideoUrl;
            var nextAudio = idx < _activeAudioBackups.Count ? _activeAudioBackups[idx] : _activeAudioUrl;
            if (!string.IsNullOrWhiteSpace(nextVideo))
            {
                var attempt = _activeStreamBackupIndex;
                var total = _activeStreamTotalBackups;
                var resumeSec = PendingVideoReturn?.Position ??
                    (_engine.Position.TotalSeconds > 1.0 ? _engine.Position.TotalSeconds : _activeStreamStartSec);
                ShowLoadingOverlay($"主线路异常，自动切换备用线路 ({attempt}/{total})…");
                ShowHud($"自动切换备用线路 ({attempt}/{total})…", "\uE72C");
                _ = RetryBackupStreamAsync(nextVideo, nextAudio, resumeSec, _activeStreamSessionGen, _activeStreamMyGen);
                return;
            }
        }

        HideLoadingOverlay();
        ShowErrorOverlay("播放出错", msg);
    }

    private async Task RetryBackupStreamAsync(string videoUrl, string? audioUrl, double resumeSec, int sessionGen, int myStreamGen)
    {
        try
        {
            var eng = _engine;
            if (_disposed || sessionGen != _playbackSessionGen || myStreamGen != _streamGen || eng == null || !eng.IsInitialized)
                return;

            var streamTitle = _detail?.Title ?? (!string.IsNullOrWhiteSpace(_activeBvid) ? _activeBvid : $"ep{_activeEpId}");
            await eng.OpenAsync(new MediaSourceRequest
            {
                VideoUri = videoUrl,
                AudioUri = audioUrl,
                Title = streamTitle,
                Referer = _activeStreamReferer,
                UserAgent = HttpDefaults.UserAgent,
                InitialVolume = CoreSvc.Settings.PlayerVolume,
                InitialMuted = eng.IsMuted,
                InitialRate = eng.PlaybackRate,
                StartPositionSeconds = resumeSec
            });
            if (IsCurrentVideoSource(sessionGen) && myStreamGen == _streamGen &&
                eng.State != PlaybackState.Error && PendingVideoReturn is { } previous)
                PrepareVideoReturn(previous, sessionGen);
        }
        catch (Exception ex)
        {
            if (_disposed || sessionGen != _playbackSessionGen || myStreamGen != _streamGen) return;
            CoreHost.ReportError(ex);
            HideLoadingOverlay();
            ShowErrorOverlay("备用线路播放失败", ex.Message);
        }
    }

    private void OnEndReached()
    {
        if (_awaitingStream || (_watchLater is { } queue && !IsCurrentLaterQueue(queue))) return;
        ResetVideoZoom();
        PlayNextEpisode(forceAdvance: false);
    }

    private void PlayNextEpisode(bool forceAdvance)
    {
        if (_disposed) return;
        if (!forceAdvance && !_autoPlayNext)
        {
            EndOverlay.Visibility = Visibility.Visible;
            return;
        }
        if (_detail != null && _detail.Pages.Count > 1)
        {
            var idx = _detail.Pages.FindIndex(p => p.Cid == _activeCid);
            if (idx >= 0 && idx + 1 < _detail.Pages.Count)
            {
                SwitchToPart(_detail, _detail.Pages[idx + 1]);
                return;
            }
        }
        if (MoveInWatchLater(1)) return;
        if (_seasonEpisodes is { Count: > 1 } eps && !string.IsNullOrEmpty(_activeBvid))
        {
            var sIdx = eps.FindIndex(ep => string.Equals(ep.Bvid, _activeBvid, StringComparison.OrdinalIgnoreCase));
            if (sIdx >= 0 && sIdx + 1 < eps.Count)
            {
                var nextEp = eps[sIdx + 1];
                _ = PlayInPlaceAsync(nextEp.Bvid, nextEp.Title, nextEp.Cid);
                return;
            }
        }
        if (!forceAdvance)
            EndOverlay.Visibility = Visibility.Visible;
        else
            ShowHud("已经是最后一集了");
    }

    private void PlayPreviousEpisode()
    {
        if (_disposed) return;
        if (_detail != null && _detail.Pages.Count > 1)
        {
            var idx = _detail.Pages.FindIndex(p => p.Cid == _activeCid);
            if (idx > 0)
            {
                SwitchToPart(_detail, _detail.Pages[idx - 1]);
                return;
            }
        }
        if (MoveInWatchLater(-1)) return;
        if (_seasonEpisodes is { Count: > 1 } eps && !string.IsNullOrEmpty(_activeBvid))
        {
            var sIdx = eps.FindIndex(ep => string.Equals(ep.Bvid, _activeBvid, StringComparison.OrdinalIgnoreCase));
            if (sIdx > 0)
            {
                var prevEp = eps[sIdx - 1];
                _ = PlayInPlaceAsync(prevEp.Bvid, prevEp.Title, prevEp.Cid);
                return;
            }
        }
        SeekByUser(TimeSpan.Zero);
        _engine?.Danmaku.ResetClock(0);
    }

    private void OnReplayClick(object sender, RoutedEventArgs e)
    {
        EndOverlay.Visibility = Visibility.Collapsed;
        SeekByUser(TimeSpan.Zero);
        _engine?.Danmaku.ResetClock(0);
        _engine?.Play();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => _engine?.TogglePlayPause();
    private void OnNextEpisodeClick(object sender, RoutedEventArgs e) => PlayNextEpisode(forceAdvance: true);

    private void OnSeekSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider) return;
        CancelResume();
        _mainTime = null;
        TimeText.Text = $"{FormatTime(TimeSpan.FromSeconds(e.NewValue))} / {FormatTime(TimeSpan.FromSeconds(SeekSlider.Maximum))}";
        // 仅当指针实际按下拖拽（存在 PointerCapture）时延迟至抬手提交；键盘方向键/直接点按无捕获时立刻生效，避免锁死 _seekingByDrag
        if (SeekSlider.PointerCaptures is { Count: > 0 })
        {
            _seekingByDrag = true;
        }
        else
        {
            _seekingByDrag = false;
            SeekByUser(TimeSpan.FromSeconds(e.NewValue));
            _engine?.Danmaku.ResetClock(e.NewValue);
        }
    }

    private void OnSeekCommit(object sender, PointerRoutedEventArgs e)
    {
        if (!_seekingByDrag) return;
        _seekingByDrag = false;
        SeekByUser(TimeSpan.FromSeconds(SeekSlider.Value));
        _engine?.Danmaku.ResetClock(SeekSlider.Value);
    }

    // ---- 弹幕开关与完整弹幕设置 ----

    private void OnToggleDanmakuClick(object sender, RoutedEventArgs e)
    {
        var next = !CoreSvc.Settings.DanmakuEnabled;
        CoreSvc.Settings.DanmakuEnabled = next;
        CoreSvc.Settings.Save();
        _engine?.Danmaku.SetEnabled(next);
        UpdateDanmakuIconVisual();
        ShowHud(next ? "弹幕已开启" : "弹幕已关闭", "\uE90A");
    }

    private void UpdateDanmakuIconVisual()
    {
        var on = CoreSvc.Settings.DanmakuEnabled;
        DanmakuGlyphPath.Fill = on
            ? Application.Current.Resources["BiliAccentBrush"] as Brush
            : new SolidColorBrush(Color.FromArgb(0xB3, 255, 255, 255));
        DanmakuOffSlash.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateVolumeIconVisual()
    {
        var muted = (_engine?.IsMuted ?? false) || (_engine?.Volume ?? 80) == 0;
        var glyph = muted ? "\uE74F" : "\uE767";
        VolumeIcon.Text = glyph;
        if (muted)
        {
            LeaveMusicDomain();
        }
        VolumeSkinGlyph.IsMuted = muted;
        MiniVolumeGlyph.Text = glyph;
        MiniVolumeSkinGlyph.IsMuted = muted;
    }

    private void BindControlBarFlyout(FlyoutBase flyout, Action? onClosed = null)
    {
        flyout.Opened += (_, _) =>
        {
            _flyoutOpen = true;
            _controlAutoHideTimer?.Stop();
        };
        flyout.Closed += (_, _) =>
        {
            _flyoutOpen = false;
            onClosed?.Invoke();
            ResetControlAutoHide();
        };
    }

    private void OnDanmakuSettingsClick(object sender, RoutedEventArgs e)
    {
        var s = CoreSvc.Settings;
        var sp = new StackPanel { Spacing = 10, Width = 300 };
        sp.Children.Add(new TextBlock { Text = "Win2D 硬件弹幕设置", FontSize = 14, FontWeight = FontWeights.Bold });
        var dirty = false;

        void ApplyPreview()
        {
            dirty = true;
            _engine?.Danmaku.ApplySettings(CoreSvc.Settings);
        }

        var op = new Slider { Header = $"不透明度 ({s.DanmakuOpacityPercent}%)", Minimum = 20, Maximum = 100, Value = s.DanmakuOpacityPercent };
        op.ValueChanged += (_, args) => { s.DanmakuOpacityPercent = (int)args.NewValue; op.Header = $"不透明度 ({s.DanmakuOpacityPercent}%)"; ApplyPreview(); };

        var area = new Slider { Header = $"显示区域 ({s.DanmakuAreaPercent}%)", Minimum = 25, Maximum = 100, Value = s.DanmakuAreaPercent };
        area.ValueChanged += (_, args) => { s.DanmakuAreaPercent = (int)args.NewValue; area.Header = $"显示区域 ({s.DanmakuAreaPercent}%)"; ApplyPreview(); };

        var font = new Slider { Header = $"字号缩放 ({s.DanmakuFontScalePercent}%)", Minimum = 50, Maximum = 200, Value = s.DanmakuFontScalePercent };
        font.ValueChanged += (_, args) => { s.DanmakuFontScalePercent = (int)args.NewValue; font.Header = $"字号缩放 ({s.DanmakuFontScalePercent}%)"; ApplyPreview(); };

        var spd = new Slider { Header = $"滚动速度 ({s.DanmakuSpeedLevel})", Minimum = 0, Maximum = 4, StepFrequency = 1, Value = s.DanmakuSpeedLevel };
        spd.ValueChanged += (_, args) => { s.DanmakuSpeedLevel = (int)args.NewValue; spd.Header = $"滚动速度 ({s.DanmakuSpeedLevel})"; ApplyPreview(); };

        var typesRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var cbScroll = new CheckBox { Content = "滚动", IsChecked = s.DanmakuFilterScroll, MinWidth = 0 };
        var cbFixed = new CheckBox { Content = "顶部/底部", IsChecked = s.DanmakuFilterFixed, MinWidth = 0 };
        var cbColor = new CheckBox { Content = "彩色", IsChecked = s.DanmakuFilterColorful, MinWidth = 0 };
        var cbAdv = new CheckBox { Content = "高级", IsChecked = s.DanmakuFilterAdvanced, MinWidth = 0 };
        cbScroll.Click += (_, _) => { s.DanmakuFilterScroll = cbScroll.IsChecked == true; ApplyLiveDmSettings(); };
        cbFixed.Click += (_, _) => { s.DanmakuFilterFixed = cbFixed.IsChecked == true; ApplyLiveDmSettings(); };
        cbColor.Click += (_, _) => { s.DanmakuFilterColorful = cbColor.IsChecked == true; ApplyLiveDmSettings(); };
        cbAdv.Click += (_, _) => { s.DanmakuFilterAdvanced = cbAdv.IsChecked == true; ApplyLiveDmSettings(); };
        typesRow.Children.Add(cbScroll);
        typesRow.Children.Add(cbFixed);
        typesRow.Children.Add(cbColor);
        typesRow.Children.Add(cbAdv);

        var outline = new ToggleSwitch { Header = "深色描边", IsOn = s.DanmakuOutline };
        outline.Toggled += (_, _) => { s.DanmakuOutline = outline.IsOn; ApplyLiveDmSettings(); };

        var kwBox = new TextBox { Header = "屏蔽关键词（逗号或换行分隔）", Text = s.DanmakuBlockKeywords, PlaceholderText = "剧透, 前方高能" };
        kwBox.LostFocus += (_, _) => { s.DanmakuBlockKeywords = kwBox.Text; ApplyLiveDmSettings(); };

        sp.Children.Add(op);
        sp.Children.Add(area);
        sp.Children.Add(font);
        sp.Children.Add(spd);
        sp.Children.Add(typesRow);
        sp.Children.Add(outline);
        sp.Children.Add(kwBox);

        var flyout = new Flyout { Content = sp };
        BindControlBarFlyout(flyout, () => { if (dirty) CoreSvc.Settings.Save(); });
        flyout.ShowAt(BtnDanmakuSettings);
    }

    private void ApplyLiveDmSettings()
    {
        CoreSvc.Settings.Save();
        _engine?.Danmaku.ApplySettings(CoreSvc.Settings);
    }

    private void UpdateDanmakuStyleVisual()
    {
        if (DmStyleColorDot != null)
            DmStyleColorDot.Background = new SolidColorBrush(DanmakuComposerHelper.RgbToColor(_dmSendColor));
        if (BtnDanmakuStyle != null)
            ToolTipService.SetToolTip(BtnDanmakuStyle,
                $"弹幕样式：{DanmakuComposerHelper.ModeShortLabel(_dmSendMode)} · #{_dmSendColor:X6}（点击修改）");
    }

    private void OnDanmakuInputGotFocus(object sender, RoutedEventArgs e)
    {
        _danmakuInputFocused = true;
        _controlAutoHideTimer?.Stop();
        SetControlBarVisible(true);
    }

    private void OnDanmakuInputLostFocus(object sender, RoutedEventArgs e)
    {
        _danmakuInputFocused = false;
        ResetControlAutoHide();
    }

    private void OnDanmakuInputTextChanged(object sender, TextChangedEventArgs e)
    {
        var len = (DanmakuInput.Text ?? "").Length;
        DmCharCountText.Visibility = len >= 50 ? Visibility.Visible : Visibility.Collapsed;
        if (len >= 50)
        {
            DmCharCountText.Text = $"{len}/100";
            DmCharCountText.Foreground = len >= 95
                ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush)
                : new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        }
    }

    private void InsertTextIntoDanmakuInput(TextBox target, string text)
    {
        var current = target.Text ?? "";
        var start = Math.Clamp(target.SelectionStart, 0, current.Length);
        var len = Math.Clamp(target.SelectionLength, 0, current.Length - start);
        var next = current.Remove(start, len).Insert(start, text);
        if (target.MaxLength > 0 && next.Length > target.MaxLength)
        {
            ShowHud($"弹幕不能超过 {target.MaxLength} 字", "\uE783");
            return;
        }
        target.Text = next;
        target.SelectionStart = Math.Min(next.Length, start + text.Length);
        target.Focus(FocusState.Programmatic);
    }

    private void OnDanmakuStyleClick(object sender, RoutedEventArgs e)
    {
        var content = DanmakuComposerHelper.BuildStyleFlyoutContent(
            _dmSendColor,
            _dmSendMode,
            _dmSendFontSize,
            (color, mode, size) =>
            {
                _dmSendColor = color;
                _dmSendMode = mode;
                _dmSendFontSize = size;
                CoreSvc.Settings.UpdateDanmakuSendStyle(color: color, mode: mode, fontSize: size);
                UpdateDanmakuStyleVisual();
            });
        if (_dmStyleFlyout == null)
        {
            _dmStyleFlyout = new Flyout();
            BindControlBarFlyout(_dmStyleFlyout);
        }
        _dmStyleFlyout.Content = content;
        _dmStyleFlyout.ShowAt(BtnDanmakuStyle);
    }

    private void OnDanmakuKaomojiClick(object sender, RoutedEventArgs e)
    {
        var content = DanmakuComposerHelper.BuildKaomojiFlyoutContent(kaomoji =>
        {
            InsertTextIntoDanmakuInput(DanmakuInput, kaomoji);
            _dmKaomojiFlyout?.Hide();
        });
        if (_dmKaomojiFlyout == null)
        {
            _dmKaomojiFlyout = new Flyout();
            BindControlBarFlyout(_dmKaomojiFlyout);
        }
        _dmKaomojiFlyout.Content = content;
        _dmKaomojiFlyout.ShowAt(BtnDanmakuKaomoji);
    }

    private void OnCompactSendDanmakuClick(object sender, RoutedEventArgs e)
    {
        var root = new StackPanel { Spacing = 8, Width = 320 };
        root.Children.Add(new TextBlock { Text = "发送弹幕", FontSize = 13, FontWeight = FontWeights.Bold });

        var input = new TextBox
        {
            PlaceholderText = "发个友善的弹幕见证当下…",
            Text = DanmakuInput.Text ?? "",
            MaxLength = 100,
            FontSize = 12.5
        };
        var countText = new TextBlock
        {
            Text = $"{(input.Text ?? "").Length}/100",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
        };
        input.TextChanged += (_, _) => countText.Text = $"{(input.Text ?? "").Length}/100";

        var dot = new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(DanmakuComposerHelper.RgbToColor(_dmSendColor)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x88, 0x88, 0x88)),
            BorderThickness = new Thickness(1)
        };
        var modeLabel = new TextBlock { Text = DanmakuComposerHelper.ModeShortLabel(_dmSendMode), FontSize = 11.5 };
        var styleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        styleRow.Children.Add(dot);
        styleRow.Children.Add(modeLabel);
        var styleBtn = new Button
        {
            Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
            Padding = new Thickness(8, 4, 8, 4),
            Content = styleRow
        };
        styleBtn.Click += (_, _) =>
        {
            var sf = new Flyout
            {
                Content = DanmakuComposerHelper.BuildStyleFlyoutContent(_dmSendColor, _dmSendMode, _dmSendFontSize, (c, m, sz) =>
                {
                    _dmSendColor = c;
                    _dmSendMode = m;
                    _dmSendFontSize = sz;
                    CoreSvc.Settings.UpdateDanmakuSendStyle(color: c, mode: m, fontSize: sz);
                    UpdateDanmakuStyleVisual();
                    dot.Background = new SolidColorBrush(DanmakuComposerHelper.RgbToColor(c));
                    modeLabel.Text = DanmakuComposerHelper.ModeShortLabel(m);
                })
            };
            sf.ShowAt(styleBtn);
        };

        var kaoBtn = new Button
        {
            Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
            Padding = new Thickness(8, 4, 8, 4),
            Content = "颜文字",
            FontSize = 11.5
        };
        kaoBtn.Click += (_, _) =>
        {
            Flyout? kf = null;
            kf = new Flyout
            {
                Content = DanmakuComposerHelper.BuildKaomojiFlyoutContent(k =>
                {
                    InsertTextIntoDanmakuInput(input, k);
                    kf?.Hide();
                })
            };
            kf.ShowAt(kaoBtn);
        };

        var toolBar = new Grid();
        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        leftTools.Children.Add(styleBtn);
        leftTools.Children.Add(kaoBtn);
        toolBar.Children.Add(leftTools);
        toolBar.Children.Add(countText);
        root.Children.Add(toolBar);

        var sendBtn = new Button
        {
            Content = "发送",
            Style = Application.Current.Resources["BiliAccentButtonStyle"] as Style,
            Padding = new Thickness(14, 6, 14, 6),
            FontSize = 12
        };

        async Task SubmitCompactAsync()
        {
            var t = (input.Text ?? "").Trim();
            if (string.IsNullOrEmpty(t)) return;
            sendBtn.IsEnabled = false;
            try
            {
                await SendDanmakuAsync(t, onSentSuccess: () =>
                {
                    input.Text = "";
                    DanmakuInput.Text = "";
                    _compactDmFlyout?.Hide();
                });
            }
            finally
            {
                sendBtn.IsEnabled = true;
            }
        }

        sendBtn.Click += (_, _) => _ = SubmitCompactAsync();
        input.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter) { args.Handled = true; _ = SubmitCompactAsync(); }
        };

        var inputGrid = new Grid { ColumnSpacing = 6 };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(sendBtn, 1);
        inputGrid.Children.Add(input);
        inputGrid.Children.Add(sendBtn);
        root.Children.Add(inputGrid);

        var compactFlyout = new Flyout { Content = root };
        _compactDmFlyout = compactFlyout;
        BindControlBarFlyout(compactFlyout, () => DanmakuInput.Text = input.Text ?? "");
        compactFlyout.ShowAt(BtnCompactSendDanmaku);
        input.Focus(FocusState.Programmatic);
    }

    private void OnDanmakuInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SendDanmakuAsync();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            DanmakuInput.IsEnabled = false;
            DanmakuInput.IsEnabled = true;
        }
    }

    private void OnSendDanmakuClick(object sender, RoutedEventArgs e) => _ = SendDanmakuAsync();

    private async Task SendDanmakuAsync(string? overrideText = null, Action? onSentSuccess = null)
    {
        if (_disposed || _sendingDanmaku) return;
        var txt = (overrideText ?? DanmakuInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(txt)) return;
        if (txt.Length > 100)
        {
            ShowHud("弹幕内容不能超过 100 字", "\uE783");
            return;
        }
        if (!CoreSvc.Session.HasLogin)
        {
            ShowHud("请先登录后再发送弹幕", "\uE77B");
            return;
        }
        if (string.IsNullOrEmpty(_activeBvid) || _activeCid <= 0)
        {
            ShowHud("当前为本地或无弹幕视频，无法发送云端弹幕", "\uE783");
            return;
        }

        _sendingDanmaku = true;
        BtnSendDanmaku.IsEnabled = false;
        try
        {
            var ms = (long)((_engine?.Position.TotalMilliseconds) ?? 0);
            var res = await CoreSvc.Api.SendDanmakuAsync(
                _activeCid,
                _activeBvid,
                txt,
                ms,
                color: _dmSendColor,
                mode: _dmSendMode,
                fontSize: _dmSendFontSize);
            if (_disposed) return;

            if (res.ok)
            {
                if (onSentSuccess != null) onSentSuccess();
                else DanmakuInput.Text = "";
                _engine?.Danmaku.EmitComment(txt, _dmSendColor, mode: _dmSendMode, isSelf: true);
                ShowHud("弹幕已发送", "\uE8FB");
            }
            else
            {
                ShowHud($"弹幕发送失败：{res.err ?? "请稍后重试"}", "\uE783");
            }
        }
        finally
        {
            _sendingDanmaku = false;
            if (!_disposed) BtnSendDanmaku.IsEnabled = true;
        }
    }

    private MenuFlyoutSubItem BuildCodecMenu()
    {
        var current = _actualCodec?.ToString() ?? "未知";
        var sub = new MenuFlyoutSubItem { Text = $"视频编码（当前 {current}）" };
        foreach (var codec in Enum.GetValues<VideoCodecPreference>())
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = codec == VideoCodecPreference.Auto ? "自动" : codec.ToString(),
                IsChecked = CoreSvc.Settings.PreferredVideoCodec == codec
            };
            item.Click += async (_, _) =>
            {
                if (_disposed || _activeVideoUrl == null) return;
                var changed = CoreSvc.Settings.PreferredVideoCodec != codec;
                CoreSvc.Settings.PreferredVideoCodec = codec;
                if (changed) CoreSvc.Settings.Save();
                if (!_awaitingStream && codec == _actualCodec)
                {
                    ShowHud($"视频编码偏好已设为 {codec}");
                    return;
                }
                try
                {
                    if (!await OpenStreamAsync(_activeBvid, _activeCid, _activeQn, 0, switching: true)) return;
                    var actual = _actualCodec?.ToString() ?? "未知";
                    ShowHud(codec != VideoCodecPreference.Auto && codec != _actualCodec
                        ? $"当前清晰度未取得 {codec}，实际编码：{actual}"
                        : $"当前视频编码：{actual}");
                }
                catch (Exception ex) { CoreHost.ReportError(ex); }
            };
            sub.Items.Add(item);
        }
        return sub;
    }

    private void AddQualityChoices(ICollection<MenuFlyoutItemBase> items)
    {
        var list = _availableQualities.Count > 0
            ? _availableQualities
            : [(120, "4K 超清"), (116, "1080P 60帧"), (112, "1080P+"), (80, "1080P"), (64, "720P"), (32, "480P")];
        foreach (var (qn, desc) in list)
        {
            var item = new ToggleMenuFlyoutItem { Text = desc, IsChecked = qn == _activeQn };
            item.Click += async (_, _) =>
            {
                try
                {
                    if (_disposed || _activeVideoUrl == null || (!_awaitingStream && qn == _activeQn)) return;
                    if (await OpenStreamAsync(_activeBvid, _activeCid, qn, 0, switching: true))
                        ShowHud($"当前画质：{QualityLabel(_activeQn)}");
                }
                catch (Exception ex) { CoreHost.ReportError(ex); }
            };
            items.Add(item);
        }
    }

    private void OnQualityMenuClick(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        if (_activeVideoUrl != null)
        {
            AddQualityChoices(menu.Items);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(BuildCodecMenu());
        }
        menu.Items.Add(BuildEnhancementSubMenu());
        menu.Items.Add(BuildHdrColorSubMenu());
        BindControlBarFlyout(menu);
        menu.ShowAt(BtnQuality);
    }

    private MenuFlyoutSubItem BuildEnhancementSubMenu()
    {
        var s = CoreSvc.Settings;
        var active = _engine?.IsEnhancementActive ?? (s.ExperimentalVideoEnhancement && s.VideoEnhancementActive);
        var sub = new MenuFlyoutSubItem { Text = $"超分与画质增强（{(active ? "已开" : "已关")}）" };

        var offItem = new ToggleMenuFlyoutItem { Text = "关闭画质增强", IsChecked = !active };
        offItem.Click += (_, _) =>
        {
            s.UpdateVideoEnhancement(active: false);
            ApplyEnhancementFromSettings();
            ShowHud("画质增强已关闭", "\uE790");
        };
        sub.Items.Add(offItem);

        (string tag, string label)[] hwModes =
        [
            ("显卡硬件VSR", "显卡硬件 AI 超分（自动 · d3d11vpp）"),
            ("NVIDIA_VSR", "NVIDIA RTX VSR（显卡硬件 AI 超分）"),
            ("INTEL_VSR", "Intel VSR（核显/独显硬件 AI 超分）")
        ];
        foreach (var (tag, label) in hwModes)
        {
            var m = tag;
            var mi = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = active && string.Equals(s.VideoEnhancementMode, m, StringComparison.Ordinal)
            };
            mi.Click += (_, _) =>
            {
                s.UpdateVideoEnhancement(experimental: true, active: true, mode: m);
                ApplyEnhancementFromSettings();
                if (m == "NVIDIA_VSR" && _engine != null && _engine.GpuVendorId != 0x10DE)
                    ShowHud("已选 NVIDIA RTX VSR（当前非 N 卡，重开播放器自动切至 RTX 显卡）", "\uE790");
                else if (m == "INTEL_VSR" && _engine != null && _engine.GpuVendorId != 0x8086)
                    ShowHud("已选 Intel VSR（当前非 Intel 显卡，重开播放器自动切至 Intel 显卡）", "\uE790");
                else
                    ShowHud($"画质增强：{label}", "\uE790");
            };
            sub.Items.Add(mi);
        }

        sub.Items.Add(new MenuFlyoutSeparator());

        (string tag, string label)[] modes =
        [
            ("自动厂商增强", "EWA + CAS 综合超分锐化"),
            ("视频处理器缩放", "Spline36 温和综合锐化"),
            ("仅EWA超分", "仅 EWA 纯超分（单一算法）"),
            ("仅Spline36超分", "仅 Spline36 纯缩放（单一算法）"),
            ("自定义超分", "自定义组合（按设置页配置）")
        ];
        foreach (var (tag, label) in modes)
        {
            var m = tag;
            var mi = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = active && string.Equals(s.VideoEnhancementMode, m, StringComparison.Ordinal)
            };
            mi.Click += (_, _) =>
            {
                s.UpdateVideoEnhancement(experimental: true, active: true, mode: m);
                ApplyEnhancementFromSettings();
                ShowHud($"画质增强：{label}", "\uE790");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildHdrColorSubMenu()
    {
        var s = CoreSvc.Settings;
        var cur = SettingsStore.NormalizeHdrOutputMode(s.HdrOutputMode);
        var hdrTag = _engine?.IsHdrSurfaceActive == true ? "HDR 直通中" : "SDR/映射";
        var sub = new MenuFlyoutSubItem { Text = $"HDR 与色彩（{hdrTag}）" };

        (string mode, string label)[] modes =
        [
            ("Auto", "自动（跟随显示器 HDR 状态）"),
            ("Passthrough", "HDR 原生直通（16-bit Float scRGB）"),
            ("ToneMap", "HDR → SDR 色调映射")
        ];
        foreach (var (mode, label) in modes)
        {
            var m = mode;
            var mi = new ToggleMenuFlyoutItem { Text = label, IsChecked = cur == m };
            mi.Click += (_, _) =>
            {
                s.UpdateColorSettings(hdrOutputMode: m);
                _engine?.ApplyColorAndHdrSettings(s);
                ShowHud($"色彩模式：{label}", "\uE790");
            };
            sub.Items.Add(mi);
        }

        sub.Items.Add(new MenuFlyoutSeparator());
        var rtxHdrItem = new ToggleMenuFlyoutItem
        {
            Text = "NVIDIA RTX Video HDR（SDR → HDR）",
            IsChecked = s.NvidiaTrueHdrEnabled
        };
        rtxHdrItem.Click += (_, _) =>
        {
            var next = !s.NvidiaTrueHdrEnabled;
            s.UpdateColorSettings(nvidiaTrueHdr: next);
            _engine?.ApplyColorAndHdrSettings(s);
            if (next && _engine != null && _engine.GpuVendorId != 0x10DE)
                ShowHud("已开 RTX Video HDR（当前非 N 卡，重开播放器自动切至 RTX 显卡）", "\uE790");
            else
                ShowHud(next ? "已开启 NVIDIA RTX Video HDR（SDR → HDR）" : "已关闭 NVIDIA RTX Video HDR", "\uE790");
        };
        sub.Items.Add(rtxHdrItem);

        sub.Items.Add(new MenuFlyoutSeparator());
        var curAlgo = SettingsStore.NormalizeToneMappingAlgorithm(s.HdrToneMappingAlgorithm);
        (string algo, string label)[] algos =
        [
            ("spline", "映射算法：Spline（推荐）"),
            ("bt.2446a", "映射算法：BT.2446a"),
            ("st2094-40", "映射算法：ST2094-40"),
            ("hable", "映射算法：Hable"),
            ("mobius", "映射算法：Mobius"),
            ("clip", "映射算法：无压缩直截 (Clip)")
        ];
        foreach (var (algo, label) in algos)
        {
            var a = algo;
            var mi = new ToggleMenuFlyoutItem { Text = label, IsChecked = curAlgo == a };
            mi.Click += (_, _) =>
            {
                s.UpdateColorSettings(toneMapAlgo: a);
                _engine?.ApplyColorAndHdrSettings(s);
                ShowHud($"色调映射算法：{a}", "\uE790");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildAudioOutputSubMenu()
    {
        var s = CoreSvc.Settings;
        var cur = SettingsStore.NormalizeAudioOutputMode(s.AudioOutputMode);
        var sub = new MenuFlyoutSubItem { Text = "音频与全景声输出" };
        (string mode, string label)[] modes =
        [
            ("Auto", "自动兼容（默认立体声/安全通道）"),
            ("Multichannel51", "多声道 5.1 PCM 直出（适配笔记本杜比空间音效）"),
            ("SpdifBitstream", "HDMI 源码直通（WASAPI 独占 E-AC-3/AC-3）")
        ];
        foreach (var (mode, label) in modes)
        {
            var m = mode;
            var mi = new ToggleMenuFlyoutItem { Text = label, IsChecked = cur == m };
            mi.Click += (_, _) =>
            {
                s.UpdateAudioOutputSettings(mode: m);
                _engine?.ApplyAudioOutputSettings(s);
                ShowHud($"音频输出：{label}", "\uE767");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private void OnSubtitleMenuClick(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var off = new ToggleMenuFlyoutItem
        {
            Text = "关闭字幕",
            IsChecked = string.IsNullOrEmpty(_activeSubtitleKey) && _activeSubCues.Count == 0
        };
        off.Click += (_, _) =>
        {
            _activeSubCues = Array.Empty<SubtitleCue>();
            _activeSubtitleKey = "";
            _engine?.Danmaku.SetSubtitleText("");
            CoreSvc.Settings.UpdateSubtitleSettings(enabled: false);
            ShowHud("字幕已关闭");
        };
        menu.Items.Add(off);

        foreach (var tr in _subtitleTracks)
        {
            var track = tr;
            var mi = new ToggleMenuFlyoutItem
            {
                Text = track.DisplayLabel,
                IsChecked = string.Equals(_activeSubtitleKey, track.Lan, StringComparison.OrdinalIgnoreCase) && _activeSubCues.Count > 0
            };
            mi.Click += async (_, _) =>
            {
                try
                {
                    var gen = _playbackSessionGen;
                    var cues = await CoreSvc.Api.DownloadSubtitleCuesAsync(track.SubtitleUrl);
                    if (_disposed || gen != _playbackSessionGen) return;
                    _activeSubCues = cues;
                    _activeSubtitleKey = track.Lan;
                    CoreSvc.Settings.UpdateSubtitleSettings(enabled: true, preferredLang: track.Lan);
                    ShowHud($"已加载字幕：{track.DisplayLabel} ({_activeSubCues.Count} 条)");
                }
                catch (Exception ex) { CoreHost.ReportError(ex); }
            };
            menu.Items.Add(mi);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var scaleSub = new MenuFlyoutSubItem { Text = $"字幕字号（{CoreSvc.Settings.SubtitleFontScalePercent}%）" };
        foreach (var pct in new[] { 80, 90, 100, 115, 130, 150, 175 })
        {
            var p = pct;
            var si = new ToggleMenuFlyoutItem { Text = $"{p}%", IsChecked = CoreSvc.Settings.SubtitleFontScalePercent == p };
            si.Click += (_, _) =>
            {
                CoreSvc.Settings.UpdateSubtitleSettings(fontScalePercent: p);
                ShowHud($"字幕字号：{p}%");
            };
            scaleSub.Items.Add(si);
        }
        menu.Items.Add(scaleSub);

        menu.Items.Add(new MenuFlyoutSeparator());
        var importSub = new MenuFlyoutItem
        {
            Text = "导入本地字幕 (.srt / .vtt / .ass)…",
            Icon = new FontIcon { Glyph = "\uE8E5" }
        };
        importSub.Click += (_, _) => _ = ImportLocalSubtitleAsync();
        menu.Items.Add(importSub);

        BindControlBarFlyout(menu);
        menu.ShowAt(BtnSubtitle);
    }

    private async Task ImportLocalSubtitleAsync()
    {
        try
        {
            var host = _hostWindow ?? App.MainWindow;
            if (host == null) return;
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".srt");
            picker.FileTypeFilter.Add(".vtt");
            picker.FileTypeFilter.Add(".ass");
            picker.FileTypeFilter.Add(".ssa");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(host));

            var file = await picker.PickSingleFileAsync();
            if (_disposed || file == null) return;

            var ext = IOPath.GetExtension(file.Path).ToLowerInvariant();
            if (ext is ".srt" or ".vtt")
            {
                var content = await File.ReadAllTextAsync(file.Path);
                var cues = SubtitleParser.ParseSrtOrVtt(content);
                if (cues.Count == 0)
                {
                    ShowHud("字幕文件解析为空，请确认编码为 UTF-8");
                    return;
                }
                _activeSubCues = cues;
                _activeSubtitleKey = "local:" + file.Name;
                SubtitleBtnText.Text = "外挂";
                ShowHud($"已导入本地字幕：{file.Name} ({cues.Count} 条)");
            }
            else
            {
                _activeSubCues = Array.Empty<SubtitleCue>();
                _engine?.Danmaku.SetSubtitleText("");
                _engine?.AddSubtitleTrack(file.Path);
                _activeSubtitleKey = "mpv:" + file.Name;
                SubtitleBtnText.Text = "外挂";
                ShowHud($"已挂载外挂字幕：{file.Name}");
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowHud($"导入字幕失败：{ex.Message}");
        }
    }

    private void OnRateMenuClick(object sender, RoutedEventArgs e)
    {
        var sp = new StackPanel { Spacing = 6, Width = 180 };
        var flyout = new Flyout { Content = sp };

        foreach (var r in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0 })
        {
            var rate = r;
            var active = Math.Abs((_engine?.PlaybackRate ?? 1.0) - rate) < 0.01;
            var btn = new Button
            {
                Content = $"{rate:0.##}x",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = Application.Current.Resources[active ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style,
                Padding = new Thickness(8, 5, 8, 5)
            };
            btn.Click += (_, _) =>
            {
                _engine?.SetRate(rate);
                RateText.Text = $"{rate:0.##}x";
                flyout.Hide();
            };
            sp.Children.Add(btn);
        }

        sp.Children.Add(new Border { Height = 1, Background = Application.Current.Resources["BiliDividerBrush"] as Brush, Margin = new Thickness(0, 2, 0, 2) });
        var customRow = new Grid { ColumnSpacing = 4 };
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tb = new TextBox { PlaceholderText = "自定义 0.25-4", FontSize = 12 };
        var apply = new Button { Content = "应用", Style = Application.Current.Resources["BiliAccentButtonStyle"] as Style, Padding = new Thickness(8, 4, 8, 4), FontSize = 12 };
        void ApplyCustom()
        {
            var raw = tb.Text.Trim().TrimEnd('x', 'X');
            if (double.TryParse(raw, out var val) && val is >= 0.25 and <= 4.0)
            {
                _engine?.SetRate(val);
                RateText.Text = $"{val:0.##}x";
                flyout.Hide();
            }
        }
        apply.Click += (_, _) => ApplyCustom();
        tb.KeyDown += (_, ke) => { if (ke.Key == VirtualKey.Enter) ApplyCustom(); };
        Grid.SetColumn(apply, 1);
        customRow.Children.Add(tb);
        customRow.Children.Add(apply);
        sp.Children.Add(customRow);

        BindControlBarFlyout(flyout);
        flyout.ShowAt(BtnRate);
    }

    private void OnVolumeBtnClick(object sender, RoutedEventArgs e)
    {
        var sp = new StackPanel { Spacing = 8, Width = 220 };
        var flyout = new Flyout { Content = sp };
        var volDirty = false;

        var curVol = _engine?.Volume ?? CoreSvc.Settings.PlayerVolume;
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = curVol, Header = $"音量 {curVol}%" };
        slider.ValueChanged += (_, args) =>
        {
            var v = (int)args.NewValue;
            slider.Header = $"音量 {v}%";
            SetUserVolume(v, slider: true);
            CoreSvc.Settings.PlayerVolume = v;
            volDirty = true;
            UpdateVolumeIconVisual();
        };
        var muteBtn = new Button { Content = (_engine?.IsMuted ?? false) ? "取消静音" : "静音", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, HorizontalAlignment = HorizontalAlignment.Stretch };
        muteBtn.Click += (_, _) =>
        {
            if (_engine == null) return;
            ToggleUserMute();
            muteBtn.Content = _engine.IsMuted ? "取消静音" : "静音";
        };
        sp.Children.Add(slider);
        sp.Children.Add(muteBtn);
        AddMixControls(sp);

        // 1:1 复刻原版 WPF 音量面板内嵌音质详情与音轨切换（标准 / 高品质 / Hi-Res / 杜比全景声）
        if (_activeVideoUrl != null && _availableAudioTracks.Count > 0)
        {
            sp.Children.Add(new Border { Height = 1, Background = Application.Current.Resources["BiliDividerBrush"] as Brush, Margin = new Thickness(0, 2, 0, 2) });
            var curAudioCodec = _engine?.GetStats().AudioCodec ?? "";
            var audioHeader = string.IsNullOrWhiteSpace(curAudioCodec)
                ? "音质轨道"
                : $"音质轨道（{curAudioCodec.ToUpperInvariant()}）";
            sp.Children.Add(new TextBlock { Text = audioHeader, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush });

            var seenQualities = new HashSet<AudioQuality>();
            foreach (var tr in _availableAudioTracks)
            {
                if (!seenQualities.Add(tr.Quality)) continue;
                var track = tr;
                var active = track.Quality == _actualAudioQuality;
                var kbps = track.Bandwidth > 0 ? $" · {track.Bandwidth / 1000}kbps" : "";
                var btn = new Button
                {
                    Content = $"{track.Label}{kbps}",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Style = Application.Current.Resources[active ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style,
                    Padding = new Thickness(10, 6, 10, 6),
                    FontSize = 12
                };
                btn.Click += async (_, _) =>
                {
                    try
                    {
                        flyout.Hide();
                        CoreSvc.Settings.PreferredAudioQuality = track.Quality;
                        CoreSvc.Settings.Save();
                        if (!_disposed && _activeVideoUrl != null &&
                            await OpenStreamAsync(_activeBvid, _activeCid, _activeQn, 0, switching: true))
                            ShowHud(_actualAudioQuality == track.Quality ? $"已切换音质：{track.Label}" : "所选音质不可用，已回退", "\uE767");
                    }
                    catch (Exception ex) { CoreHost.ReportError(ex); }
                };
                sp.Children.Add(btn);
            }
        }

        BindControlBarFlyout(flyout, () => { if (volDirty) CoreSvc.Settings.Save(); });
        flyout.ShowAt(BtnVolume);
    }

    // ---- 侧栏 Tab、三连长按、互动与评论 ----

    private void OnSideTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingSideTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx)) SelectSideTab(idx);
    }

    private RadioButton SecondaryTabButton =>
        _mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait ? SideTabRecommended : SideTabComments;

    public void SelectSideTab(int idx)
    {
        _sideTab = Math.Clamp(idx, 0, 1);
        RadioButton[] tabs = [SideTabIntro, SecondaryTabButton];
        _syncingSideTabs = true;
        try
        {
            if (tabs[_sideTab].IsChecked != true) tabs[_sideTab].IsChecked = true;
        }
        finally
        {
            _syncingSideTabs = false;
        }

        var detached = _mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait;
        if (_sideSwipe != null)
        {
            _sideSwipe.SyncSelectedIndex(_sideTab);
        }
        else
        {
            IntroScroll.Visibility = _sideTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            SecondaryPaneHost.Visibility = _sideTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        CommentsScroll.Visibility = detached ? Visibility.Collapsed : Visibility.Visible;
        RecommendedScroll.Visibility = detached ? Visibility.Visible : Visibility.Collapsed;
        if (!detached && _sideTab == 0)
            CloseCommentDetail(restoreScroll: false);
        else if (!detached && _sideTab == 1 && _pendingTabRestoreCommentOffset is double savedY)
        {
            _pendingTabRestoreCommentOffset = null;
            RestoreCommentsScrollPosition(savedY);
        }
        UpdateCommentFloatingChromeVisibility();
        MoveSideTabIndicator(animate: true);

        if (!detached && _sideTab == 1 && !_commentsLoaded) _ = LoadCommentsAsync(reset: true);
    }

    private bool _animateSideIndicator;

    private void MoveSideTabIndicator(bool animate)
    {
        // 全屏切回网页布局时侧栏还在重新挂载，强制 UpdateLayout 会重入尺寸变更。
        // 合并同一帧的请求，等实际布局完成再对齐指示条。
        _animateSideIndicator = animate;
        SideTabsRow.LayoutUpdated -= PositionSideIndicator;
        SideTabsRow.LayoutUpdated += PositionSideIndicator;
        SideTabsRow.InvalidateArrange();
    }

    private void PositionSideIndicator(object? sender, object e)
    {
        SideTabsRow.LayoutUpdated -= PositionSideIndicator;
        if (_disposed || SidePanelHost.Visibility != Visibility.Visible) return;
        var target = _sideTab == 0 ? SideTabIntro : SecondaryTabButton;
        WinUiTabIndicator.MoveToTab(SideTabIndicator, target, SideTabsRow, _animateSideIndicator);
    }

    private void OnSideTabSwipeProgress(int fromIdx, int toIdx, double fraction)
    {
        RadioButton[] tabs = [SideTabIntro, SecondaryTabButton];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(SideTabIndicator, tabs[fromIdx], tabs[toIdx], SideTabsRow, fraction);
    }

    private long _tripleRingStartTick;
    private long _favRingStartTick;
    private bool _ringAnimActive;

    private void StartPressRingClock()
    {
        if (_ringAnimActive) return;
        _ringAnimActive = true;
        CompositionTarget.Rendering += OnPressRingTick;
    }

    private void StopPressRingClockIfIdle()
    {
        if (_tripleRingStartTick == 0 && _favRingStartTick == 0 && _ringAnimActive)
        {
            _ringAnimActive = false;
            CompositionTarget.Rendering -= OnPressRingTick;
        }
    }

    private void ResetTripleRings()
    {
        _tripleRingStartTick = 0;
        LikePressRing.Progress = 0;
        CoinPressRing.Progress = 0;
        FavPressRing.Progress = 0;
        StopPressRingClockIfIdle();
    }

    private void ResetFavRing()
    {
        _favRingStartTick = 0;
        FavPressRing.Progress = 0;
        StopPressRingClockIfIdle();
    }

    private void OnPressRingTick(object? sender, object e)
    {
        var now = Environment.TickCount64;
        if (_tripleRingStartTick > 0)
        {
            var p = Math.Clamp((now - _tripleRingStartTick) / 1200.0, 0, 1);
            LikePressRing.Progress = p;
            CoinPressRing.Progress = p;
            FavPressRing.Progress = p;
        }
        if (_favRingStartTick > 0)
        {
            FavPressRing.Progress = Math.Clamp((now - _favRingStartTick) / 500.0, 0, 1);
        }
    }

    private void OnLikePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(BtnLike).Properties.IsRightButtonPressed) return;
        _tripleTriggered = false;
        _holdStillCurrent = CaptureInteraction();
        _tripleRingStartTick = Environment.TickCount64;
        StartPressRingClock();
        _tripleHoldTimer ??= CreateTripleHoldTimer();
        _tripleHoldTimer.Stop();
        _tripleHoldTimer.Start();
    }

    private void OnLikePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _tripleHoldTimer?.Stop();
        ResetTripleRings();
    }

    private DispatcherTimer CreateTripleHoldTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        t.Tick += async (_, _) =>
        {
            try
            {
                t.Stop();
                ResetTripleRings();
                _tripleTriggered = true;
                if (_holdStillCurrent?.Invoke() != true) return;
                await RunTripleAsync();
            }
            catch (Exception ex) { CoreHost.ReportError(ex); }
        };
        return t;
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_disposed) return;
            if (_tripleTriggered) { _tripleTriggered = false; return; }
            if (string.IsNullOrEmpty(_activeBvid)) return;
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var bvid = _activeBvid;
            var current = CaptureInteraction();
            var next = !_isLiked;
            var res = await CoreSvc.Api.LikeVideoAsync(bvid, next);
            if (!current() || _activeBvid != bvid) return;
            if (res.ok)
            {
                _isLiked = next;
                if (next)
                {
                    WinUiThemeAudio.PlayLike();
                    SpringMotion.Confirm(LikeActionIcon);
                }
                UpdateInteractionButtons();
                if (!next || !ThemeReactionHost.Show(WinUiThemeReaction.Like, BtnLike))
                    ShowHud(next ? "点赞成功" : "已取消点赞");
            }
            else ShowHud($"点赞失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void OnTripleRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType == PointerDeviceType.Touch) { e.Handled = true; return; }
        e.Handled = true;
        _ = RunTripleAsync();
    }

    internal void ShowTripleResult(bool complete, bool changed)
    {
        if (!complete) { ShowHud("已提交三连，部分操作未生效"); return; }
        if (!changed) { ShowHud("已三连"); return; }
        WinUiThemeAudio.PlayLike();
        ThemeReactionHost.ShowTriple(BtnLike);
    }

    private async Task RunTripleAsync()
    {
        if (string.IsNullOrEmpty(_activeBvid)) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
        if (_coinOrTripleBusy) return;
        var current = CaptureInteraction();
        _coinOrTripleBusy = true;
        try
        {
            var res = await CoreSvc.Api.TripleLikeAsync(_activeBvid);
            if (!current()) return;
            if (!res.Ok) { ShowHud($"三连失败：{res.Error}"); return; }
            _isLiked |= res.Like;
            _isFav |= res.Fav;
            if (res.Coin) _coinCount = Math.Clamp(_coinCount + Math.Max(1, res.Multiply), 1, 2);
            if (res.Like) SpringMotion.Confirm(LikeActionIcon);
            if (res.Coin) SpringMotion.Confirm(CoinActionIcon);
            if (res.Fav)
            {
                SpringMotion.Confirm(FavActionIcon);
                if (_activeAid > 0) CoreSvc.UserState.PublishFavorite(_activeAid, _activeBvid, true);
            }
            UpdateInteractionButtons();
            ShowTripleResult(_isLiked && _coinCount > 0 && _isFav, res.Like || res.Coin || res.Fav);
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally { _coinOrTripleBusy = false; }
    }

    private void OnCoinClick(object sender, RoutedEventArgs e)
    {
        if (_activeAid <= 0) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
        var sp = new StackPanel { Spacing = 8, Width = 190 };
        var flyout = new Flyout { Content = sp };
        sp.Children.Add(new TextBlock { Text = "给 UP 主投币", FontWeight = FontWeights.Bold });
        var b1 = new Button { Content = "投 1 个硬币", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, HorizontalAlignment = HorizontalAlignment.Stretch };
        var b2 = new Button { Content = "投 2 个硬币", Style = Application.Current.Resources["BiliAccentButtonStyle"] as Style, HorizontalAlignment = HorizontalAlignment.Stretch };
        var current = CaptureInteraction();
        var aid = _activeAid;
        var bvid = _activeBvid;
        async Task SubmitCoinAsync(int count)
        {
            flyout.Hide();
            if (!current() || _coinOrTripleBusy) return;
            _coinOrTripleBusy = true;
            try
            {
                var r = await CoreSvc.Api.CoinVideoAsync(aid, count, bvid, true);
                if (!current()) return;
                if (!r.ok) { ShowHud(r.err ?? "投币失败"); return; }
                _coinCount = Math.Min(2, _coinCount + count);
                _isLiked = true;
                SpringMotion.Confirm(CoinActionIcon);
                UpdateInteractionButtons();
                if (!ThemeReactionHost.Show(WinUiThemeReaction.Coin, BtnCoin)) ShowHud($"投币 {count} 个成功！");
            }
            catch (Exception ex) { CoreHost.ReportError(ex); }
            finally { _coinOrTripleBusy = false; }
        }
        b1.Click += async (_, _) => await SubmitCoinAsync(1);
        b2.Click += async (_, _) => await SubmitCoinAsync(2);
        sp.Children.Add(b1);
        sp.Children.Add(b2);
        flyout.ShowAt(BtnCoin);
    }

    private void OnFavPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(BtnFav).Properties.IsRightButtonPressed) return;
        _favHeld = false;
        _favHoldStillCurrent = CaptureInteraction();
        _favRingStartTick = Environment.TickCount64;
        StartPressRingClock();
        _favHoldTimer ??= CreateFavHoldTimer();
        _favHoldTimer.Stop();
        _favHoldTimer.Start();
    }

    private void OnFavPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _favHoldTimer?.Stop();
        ResetFavRing();
    }

    private void OnFavRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (e.PointerDeviceType == PointerDeviceType.Touch) return;
        _favHoldTimer?.Stop();
        ResetFavRing();
        _favHeld = false;
        _ = OpenFavFolderPickerAsync();
    }

    private DispatcherTimer CreateFavHoldTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            ResetFavRing();
            _favHeld = true;
            if (_favHoldStillCurrent?.Invoke() == true) _ = OpenFavFolderPickerAsync();
        };
        return t;
    }

    /// <summary>
    /// 1:1 复刻原版 WPF 收藏交互：短按直接一键收藏/取消收藏到「默认收藏夹」（零弹窗）；
    /// 长按 500ms 或右键弹出收藏夹选择器。
    /// </summary>
    private async void OnFavClick(object sender, RoutedEventArgs e)
    {
        _favHoldTimer?.Stop();
        if (_favHeld)
        {
            _favHeld = false;
            return;
        }
        if (_activeAid <= 0 || _favBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        var current = CaptureInteraction();
        _favBusy = true;
        var aid = _activeAid;
        var bvid = _activeBvid;
        try
        {
            var (ok, err, folders) = await CoreSvc.Api.GetVideoFavFoldersAsync(aid);
            if (!current() || _activeAid != aid) return;
            if (!ok || folders == null) { ShowHud(err ?? "获取收藏夹失败"); return; }

            var target = folders.FirstOrDefault(f => f.IsDefault) ?? folders.OrderBy(f => f.Id).FirstOrDefault();
            if (target == null) { ShowHud("请先去 B 站创建默认收藏夹"); return; }

            var existing = folders.Where(f => f.HasVideo).Select(f => f.Id).ToArray();
            var remove = existing.Length > 0;
            var res = await CoreSvc.Api.DealFavoriteAsync(
                aid,
                addIds: remove ? null : new[] { target.Id },
                delIds: remove ? existing : null);
            if (!current() || _activeAid != aid) return;
            if (!res.ok) { ShowHud($"收藏失败：{res.err}"); return; }

            _isFav = !remove;
            if (_detail != null)
            {
                _detail.FavoriteCount = Math.Max(0, _detail.FavoriteCount + (remove ? -1 : 1));
                FavActionText.Text = _detail.FavoriteCount > 0 ? VideoItem.FormatCount(_detail.FavoriteCount) : "收藏";
            }
            UpdateInteractionButtons();
            if (_isFav)
            {
                SpringMotion.Confirm(FavActionIcon);
            }
            CoreSvc.UserState.PublishFavorite(aid, bvid, _isFav);
            if (remove || !ThemeReactionHost.Show(WinUiThemeReaction.Favorite, BtnFav))
                ShowHud(remove ? "已取消收藏" : $"已收藏到「{target.Title}」", "\uE734");
        }
        finally
        {
            _favBusy = false;
        }
    }

    /// <summary>
    /// 长按 / 右键打开的收藏夹即时切换面板：可滚动列表 + 点击即刻提交生效（彻底取消藏在底部的二级确认按钮）。
    /// </summary>
    private async Task OpenFavFolderPickerAsync()
    {
        if (_activeAid <= 0 || _favBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        var current = CaptureInteraction();
        _favBusy = true;
        var aid = _activeAid;
        var bvid = _activeBvid;
        try
        {
            var (ok, err, folders) = await CoreSvc.Api.GetVideoFavFoldersAsync(aid);
            if (!current() || _activeAid != aid) return;
            if (!ok || folders == null) { ShowHud(err ?? "获取收藏夹失败"); return; }
            if (folders.Count == 0) { ShowHud("账号下还没有收藏夹"); return; }

            var root = new StackPanel { Spacing = 8, Width = 264 };
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.Children.Add(new TextBlock
            {
                Text = "选择收藏夹",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            });
            var statusHint = new TextBlock
            {
                Text = "点击即刻生效",
                FontSize = 11.5,
                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusHint, 1);
            headerGrid.Children.Add(statusHint);
            root.Children.Add(headerGrid);

            var listPanel = new StackPanel { Spacing = 4 };
            var stateMap = folders.ToDictionary(f => f.Id, f => f.HasVideo);
            var activeRowBg = new SolidColorBrush(Color.FromArgb(0x1E, FavBlue.R, FavBlue.G, FavBlue.B));
            var activeRowBorder = new SolidColorBrush(Color.FromArgb(0x4D, FavBlue.R, FavBlue.G, FavBlue.B));
            var normalRowBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
            var transparentBorder = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var favBlueBrush = new SolidColorBrush(FavBlue);
            var secondaryBrush = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
            var primaryBrush = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
            var tertiaryBrush = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;

            foreach (var folder in folders)
            {
                var f = folder;
                var rowGrid = new Grid { ColumnSpacing = 10 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var checkBoxBorder = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1.5),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var checkGlyph = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                checkBoxBorder.Child = checkGlyph;

                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var titleTb = new TextBlock
                {
                    Text = f.Title,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                titleRow.Children.Add(titleTb);
                if (f.IsDefault)
                {
                    titleRow.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(5, 1, 5, 1),
                        Background = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "默认",
                            FontSize = 10,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush
                        }
                    });
                }

                var countTb = new TextBlock
                {
                    Text = $"{f.MediaCount}",
                    FontSize = 11.5,
                    Foreground = tertiaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };

                Grid.SetColumn(checkBoxBorder, 0);
                Grid.SetColumn(titleRow, 1);
                Grid.SetColumn(countTb, 2);
                rowGrid.Children.Add(checkBoxBorder);
                rowGrid.Children.Add(titleRow);
                rowGrid.Children.Add(countTb);

                var rowBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                    Padding = new Thickness(10, 9, 10, 9),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Content = rowGrid
                };

                void ApplyRowVisual(bool isChecked, int count)
                {
                    rowBtn.Background = isChecked ? activeRowBg : normalRowBg;
                    rowBtn.BorderBrush = isChecked ? activeRowBorder : transparentBorder;
                    checkBoxBorder.Background = isChecked ? favBlueBrush : transparentBorder;
                    checkBoxBorder.BorderBrush = isChecked ? favBlueBrush : secondaryBrush;
                    checkGlyph.Visibility = isChecked ? Visibility.Visible : Visibility.Collapsed;
                    titleTb.FontWeight = isChecked ? FontWeights.SemiBold : FontWeights.Normal;
                    titleTb.Foreground = isChecked ? favBlueBrush : primaryBrush;
                    countTb.Text = $"{count}";
                }

                var curCount = f.MediaCount;
                ApplyRowVisual(f.HasVideo, curCount);

                var rowBusy = false;
                rowBtn.Click += async (_, _) =>
                {
                    if (rowBusy || !current() || _activeAid != aid) return;
                    rowBusy = true;
                    var prevChecked = stateMap[f.Id];
                    var nextChecked = !prevChecked;
                    var prevCount = curCount;
                    var wasAnyFav = stateMap.Values.Any(v => v);

                    // 乐观即时切换，零等待零二级确认
                    stateMap[f.Id] = nextChecked;
                    curCount = Math.Max(0, curCount + (nextChecked ? 1 : -1));
                    ApplyRowVisual(nextChecked, curCount);
                    statusHint.Text = nextChecked ? $"正在加入「{f.Title}」…" : $"正在移出「{f.Title}」…";

                    var res = await CoreSvc.Api.DealFavoriteAsync(
                        aid,
                        addIds: nextChecked ? new[] { f.Id } : null,
                        delIds: nextChecked ? null : new[] { f.Id });
                    rowBusy = false;
                    if (!current()) return;

                    if (!res.ok)
                    {
                        stateMap[f.Id] = prevChecked;
                        curCount = prevCount;
                        ApplyRowVisual(prevChecked, curCount);
                        statusHint.Text = res.err ?? "操作失败";
                        return;
                    }

                    f.HasVideo = nextChecked;
                    f.MediaCount = curCount;
                    var nowAnyFav = stateMap.Values.Any(v => v);
                    _isFav = nowAnyFav;
                    if (nowAnyFav && !wasAnyFav) SpringMotion.Confirm(FavActionIcon);
                    if (_detail != null && nowAnyFav != wasAnyFav)
                    {
                        _detail.FavoriteCount = Math.Max(0, _detail.FavoriteCount + (nowAnyFav ? 1 : -1));
                        FavActionText.Text = _detail.FavoriteCount > 0 ? VideoItem.FormatCount(_detail.FavoriteCount) : "收藏";
                    }
                    UpdateInteractionButtons();
                    CoreSvc.UserState.PublishFavorite(aid, bvid, _isFav);
                    if (nextChecked) ActionReaction.Show(rowBtn, BrandCue.Record);
                    statusHint.Text = nextChecked ? $"已加入「{f.Title}」" : $"已移出「{f.Title}」";
                };

                listPanel.Children.Add(rowBtn);
            }

            var scroll = new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = listPanel
            };
            root.Children.Add(scroll);

            var flyout = new Flyout { Content = root };
            flyout.ShowAt(BtnFav);
        }
        finally
        {
            _favBusy = false;
        }
    }

    private async void OnWatchLaterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_disposed || _activeAid <= 0) return;
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var aid = _activeAid;
            var bvid = _activeBvid;
            var current = CaptureInteraction();
            var next = !_isWatchLater;
            var res = next
                ? await CoreSvc.Api.AddWatchLaterAsync(aid)
                : await CoreSvc.Api.RemoveWatchLaterAsync(aid);
            if (!current() || _activeAid != aid) return;
            if (res.ok)
            {
                _isWatchLater = next;
                UpdateInteractionButtons();
                UserStateBus.Instance.PublishWatchLater(aid, bvid, _isWatchLater);
                if (!next || !ActionReaction.Show(BtnWatchLaterTop, BrandCue.Record))
                    ShowHud(_isWatchLater ? "已加入稍后再看" : "已移出稍后再看");
            }
            else ShowHud(res.err ?? "操作失败");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        var url = GetCurrentShareUrl();
        if (string.IsNullOrEmpty(url)) return;
        var dp = new DataPackage();
        dp.SetText(url);
        Clipboard.SetContent(dp);
        ShowHud("已复制视频链接");
    }

    private async void OnCacheVideoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_disposed || _detail == null || _activeCid <= 0) return;
            var detail = _detail;
            var pages = detail.Pages;
            var seasonEps = _seasonEpisodes;
            var hasMultiPages = pages.Count > 1;
            var hasSeasonEps = !hasMultiPages && seasonEps is { Count: > 1 };

            if (XamlRoot == null)
            {
                CoreOfflineDownloadService.Instance.Enqueue(detail.Bvid, _activeCid, detail.Title, detail.Owner, detail.Pic, _activeQn);
                ShowHud("已加入离线缓存队列");
                return;
            }

            // 画质选项列表：优先用当前视频返回的真实画质列表，兜底常用清晰度
            var qualityChoices = new List<(int qn, string label)>();
            if (_availableQualities.Count > 0)
            {
                foreach (var (qn, desc) in _availableQualities)
                    qualityChoices.Add((qn, desc));
            }
            else
            {
                qualityChoices.AddRange([
                    (120, "4K 超清"),
                    (116, "1080P 60帧"),
                    (112, "1080P+ 高码率"),
                    (80, "1080P 高清"),
                    (64, "720P 高清"),
                    (32, "480P 清晰")
                ]);
            }
            if (!qualityChoices.Any(q => q.qn == _activeQn))
                qualityChoices.Insert(0, (_activeQn, QualityLabel(_activeQn)));

            var qualityBox = new ComboBox
            {
                Header = "离线缓存画质",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var selectedIdx = 0;
            for (var i = 0; i < qualityChoices.Count; i++)
            {
                qualityBox.Items.Add(new ComboBoxItem { Content = qualityChoices[i].label, Tag = qualityChoices[i].qn });
                if (qualityChoices[i].qn == _activeQn) selectedIdx = i;
            }
            qualityBox.SelectedIndex = selectedIdx;

            var contentPanel = new StackPanel { Spacing = 10, MinWidth = 340 };
            contentPanel.Children.Add(qualityBox);

            var checkBoxes = new List<(CheckBox Box, string Bvid, long Cid, string Title, string PartTitle, int Page, string Cover)>();
            if (hasMultiPages)
            {
                var headerRow = new Grid();
                headerRow.Children.Add(new TextBlock { Text = $"选择分 P（共 {pages.Count} P）", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold });
                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
                var btnAll = new Button { Content = "全选", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                var btnInv = new Button { Content = "反选", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                btnAll.Click += (_, _) => { foreach (var item in checkBoxes) item.Box.IsChecked = true; };
                btnInv.Click += (_, _) => { foreach (var item in checkBoxes) item.Box.IsChecked = item.Box.IsChecked != true; };
                btnRow.Children.Add(btnAll);
                btnRow.Children.Add(btnInv);
                headerRow.Children.Add(btnRow);
                contentPanel.Children.Add(headerRow);

                var listStack = new StackPanel { Spacing = 4 };
                foreach (var p in pages)
                {
                    var partLabel = string.IsNullOrWhiteSpace(p.Part) ? $"P{p.Page}" : $"P{p.Page} · {p.Part}";
                    var cb = new CheckBox
                    {
                        Content = new TextBlock { Text = partLabel, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 310 },
                        IsChecked = p.Cid == _activeCid
                    };
                    listStack.Children.Add(cb);
                    checkBoxes.Add((cb, detail.Bvid, p.Cid, detail.Title, partLabel, p.Page, detail.Pic));
                }
                contentPanel.Children.Add(new ScrollViewer { MaxHeight = 260, Content = listStack });
            }
            else if (hasSeasonEps && seasonEps != null)
            {
                var headerRow = new Grid();
                headerRow.Children.Add(new TextBlock { Text = $"选择合集剧集（共 {seasonEps.Count} 集）", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold });
                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
                var btnAll = new Button { Content = "全选", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                var btnInv = new Button { Content = "反选", Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
                btnAll.Click += (_, _) => { foreach (var item in checkBoxes) item.Box.IsChecked = true; };
                btnInv.Click += (_, _) => { foreach (var item in checkBoxes) item.Box.IsChecked = item.Box.IsChecked != true; };
                btnRow.Children.Add(btnAll);
                btnRow.Children.Add(btnInv);
                headerRow.Children.Add(btnRow);
                contentPanel.Children.Add(headerRow);

                var listStack = new StackPanel { Spacing = 4 };
                for (var i = 0; i < seasonEps.Count; i++)
                {
                    var ep = seasonEps[i];
                    var label = $"第 {i + 1} 集 · {ep.Title}";
                    var cb = new CheckBox
                    {
                        Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 310 },
                        IsChecked = string.Equals(ep.Bvid, _activeBvid, StringComparison.OrdinalIgnoreCase)
                    };
                    listStack.Children.Add(cb);
                    checkBoxes.Add((cb, ep.Bvid, ep.Cid, ep.Title, label, i + 1, string.IsNullOrWhiteSpace(ep.Cover) ? detail.Pic : ep.Cover));
                }
                contentPanel.Children.Add(new ScrollViewer { MaxHeight = 260, Content = listStack });
            }
            else
            {
                contentPanel.Children.Add(new TextBlock
                {
                    Text = detail.Title,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
                });
            }

            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = hasMultiPages || hasSeasonEps ? "批量离线缓存" : "离线缓存视频",
                Content = contentPanel,
                PrimaryButtonText = "开始缓存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var chosenQn = qualityBox.SelectedItem is ComboBoxItem ci && ci.Tag is int qVal ? qVal : _activeQn;
            if (checkBoxes.Count > 0)
            {
                var queued = 0;
                foreach (var item in checkBoxes)
                {
                    if (item.Box.IsChecked != true || string.IsNullOrWhiteSpace(item.Bvid) || item.Cid <= 0) continue;
                    CoreOfflineDownloadService.Instance.Enqueue(item.Bvid, item.Cid, item.Title, detail.Owner, item.Cover, chosenQn, item.PartTitle, item.Page);
                    queued++;
                }
                if (queued > 0) ShowHud($"已加入 {queued} 集离线缓存队列（{QualityLabel(chosenQn)}）");
                else ShowHud("未勾选任何分集");
            }
            else
            {
                CoreOfflineDownloadService.Instance.Enqueue(detail.Bvid, _activeCid, detail.Title, detail.Owner, detail.Pic, chosenQn);
                ShowHud($"已加入离线缓存队列（{QualityLabel(chosenQn)}）");
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowHud($"加入缓存失败：{ex.Message}");
        }
    }

    private async void OnFollowUpClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_disposed || _detail == null || _detail.OwnerMid <= 0) return;
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var mid = _detail.OwnerMid;
            var next = !_isFollowing;
            var res = await CoreSvc.Api.FollowUpAsync(mid, next);
            if (_disposed || _detail?.OwnerMid != mid) return;
            if (res.ok)
            {
                _isFollowing = next;
                UpdateInteractionButtons();
                UserStateBus.Instance.PublishFollow(mid, next);
                ShowHud(next ? "已关注 UP 主" : "已取消关注");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void OnAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_detail != null && _detail.OwnerMid > 0) AppShell.OpenUserSpace(_detail.OwnerMid, _detail.Owner);
    }

    private static bool ShouldAutoExpandDescription(PlayerLayoutMode mode) =>
        mode == PlayerLayoutMode.Web
        || (mode == PlayerLayoutMode.Portrait && CoreSvc.Settings.UseWebPlayerLayout);

    private void ApplyDescExpandState(bool expanded)
    {
        _descExpanded = expanded;
        DetailDescText.TextMaxLines = _descExpanded ? 0 : 5;
        BtnDescFold.Visibility = _descFoldable ? Visibility.Visible : Visibility.Collapsed;
        DescFoldLabel.Text = _descExpanded ? "⌃ 收起简介" : "⌄ 展开简介";
    }

    private void SyncDescExpandForLayout(PlayerLayoutMode desired)
    {
        var prev = _lastNonFullscreenLayout;
        _lastNonFullscreenLayout = desired;
        var autoExpand = ShouldAutoExpandDescription(desired);
        var prevAutoExpand = prev.HasValue && ShouldAutoExpandDescription(prev.Value);
        if (prev.HasValue && prevAutoExpand != autoExpand)
        {
            _descUserToggled = false;
            ApplyDescExpandState(autoExpand);
        }
        else if (!_descUserToggled && _descExpanded != autoExpand)
        {
            ApplyDescExpandState(autoExpand);
        }
    }

    private void OnToggleDescExpand(object sender, RoutedEventArgs e)
    {
        _descUserToggled = true;
        ApplyDescExpandState(!_descExpanded);
    }

    private void OnTogglePagesClick(object sender, RoutedEventArgs e)
    {
        _pagesExpanded = !_pagesExpanded;
        PagesStack.Visibility = _pagesExpanded ? Visibility.Visible : Visibility.Collapsed;
        BtnTogglePages.Content = _pagesExpanded ? "收起" : "展开";
    }

    private void OnToggleSeasonClick(object sender, RoutedEventArgs e)
    {
        _seasonExpanded = !_seasonExpanded;
        SeasonStack.Visibility = _seasonExpanded ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleSeason.Content = _seasonExpanded ? "收起" : "展开";
    }

    private void UpdateCommentSortButtons()
    {
        var hotOn = _commentSort == 3;
        SortHotBtn.Background = Application.Current.Resources[hotOn ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush;
        SortHotBtn.Foreground = Application.Current.Resources[hotOn ? "BiliAccentTextStrongBrush" : "BiliTextSecondaryBrush"] as Brush;
        SortHotBtn.FontWeight = hotOn ? FontWeights.Bold : FontWeights.Normal;

        SortTimeBtn.Background = Application.Current.Resources[!hotOn ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush;
        SortTimeBtn.Foreground = Application.Current.Resources[!hotOn ? "BiliAccentTextStrongBrush" : "BiliTextSecondaryBrush"] as Brush;
        SortTimeBtn.FontWeight = !hotOn ? FontWeights.Bold : FontWeights.Normal;
    }

    private void OnCommentsHotClick(object sender, RoutedEventArgs e)
    {
        _commentSort = 3;
        UpdateCommentSortButtons();
        _ = LoadCommentsAsync(true);
    }

    private void OnCommentsTimeClick(object sender, RoutedEventArgs e)
    {
        _commentSort = 2;
        UpdateCommentSortButtons();
        _ = LoadCommentsAsync(true);
    }

    private void OnLoadMoreCommentsClick(object sender, RoutedEventArgs e) => _ = LoadCommentsAsync(false);

    // ---- 顶栏按钮与播控栏自动隐藏 ----

    private void OnEmbeddedBackClick(object sender, RoutedEventArgs e) => EmbeddedBackRequested?.Invoke();
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => FullscreenToggleRequested?.Invoke(!_isFullscreen);
    // Move the live video between the two layouts without stretching the image.
    // The surface is arranged only at its destination. Composition carries the
    // previous picture center and height while the new comments column settles.
    private void AnimatePortraitSwitch(Windows.Foundation.Rect from)
    {
        var to=VideoStageHost.TransformToVisual(LayoutRoot).TransformBounds(
            new Windows.Foundation.Rect(0,0,VideoStageHost.ActualWidth,VideoStageHost.ActualHeight));
        if (from.Height<32 || to.Height<32 || from.Width<32 || to.Width<32) return;
        var ratio=(float)(from.Height/to.Height);
        var shift=new Vector3((float)(from.X+from.Width*.5-to.X-to.Width*ratio*.5),(float)(from.Y-to.Y),0);
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(VideoStageHost,true);
        var visual=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(VideoStageHost);
        var compositor=visual.Compositor;
        var ease=compositor.CreateCubicBezierEasingFunction(new(.2f,.7f),new(.24f,1));
        var duration=TimeSpan.FromMilliseconds(240);
        void Travel(string property,Vector3 start,Vector3 end)
        {
            var motion=compositor.CreateVector3KeyFrameAnimation();
            motion.Duration=duration;
            motion.InsertKeyFrame(0,start);
            motion.InsertKeyFrame(1,end,ease);
            visual.StartAnimation(property,motion);
        }
        Travel("Scale",new(ratio,ratio,1),Vector3.One);
        Travel("Translation",shift,Vector3.Zero);
        // Crop the letterbox bars during expansion so they never cover the info rail.
        var inset=(float)Math.Max(0,(to.Width-from.Width/ratio)/2);
        if (inset>0 && visual.Clip==null)
        {
            var clip=compositor.CreateInsetClip();
            visual.Clip=clip;
            var reveal=compositor.CreateScalarKeyFrameAnimation();
            reveal.Duration=duration;
            reveal.InsertKeyFrame(0,inset);
            reveal.InsertKeyFrame(1,0,ease);
            var batch=compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            clip.StartAnimation("LeftInset",reveal);
            clip.StartAnimation("RightInset",reveal);
            batch.End();
            batch.Completed+=(_,_)=>{ if (!_disposed && visual.Clip==clip) visual.Clip=null; };
        }
    }

    private void OnToggleLayoutClick(object sender, RoutedEventArgs e)
    {
        if (CanSwitchPortrait && _mountedLayout is PlayerLayoutMode.Portrait or PlayerLayoutMode.Web)
        {
            var from=VideoStageHost.TransformToVisual(LayoutRoot).TransformBounds(
                new Windows.Foundation.Rect(0,0,VideoStageHost.ActualWidth,VideoStageHost.ActualHeight));
            _portraitWebOverride=!_portraitWebOverride;
            ApplyLayoutMode();
            LayoutRoot.UpdateLayout();
            AnimatePortraitSwitch(from);
            ShowHud(_portraitWebOverride ? "已切换为网页布局" : "已切换为竖屏布局");
            return;
        }
        var next = !CoreSvc.Settings.UseWebPlayerLayout;
        CoreSvc.Settings.SetWebPlayerLayout(next);
        ApplyLayoutMode();
        ShowHud(next ? "已切换为网页布局" : "已切换为并排布局");
    }

    private void OnFillWindowClick(object sender, RoutedEventArgs e) => ToggleFillWindow();

    private void ToggleFillWindow()
    {
        _isFillWindow = !_isFillWindow;
        if (_isFillWindow) CloseCommentPicture();
        FillWindowGlyph.Text = _isFillWindow ? "\uE73F" : "\uE9A6";
        ApplyLayoutMode();
    }

    private void OnListenModeClick(object sender, RoutedEventArgs e)
    {
        if (!_listenMode && string.IsNullOrWhiteSpace(_engine?.GetStats().AudioCodec))
        {
            ShowHud("暂无可播放的音轨", "\uE74F");
            return;
        }
        _listenMode = !_listenMode;
        ListenOverlay.Visibility = _listenMode ? Visibility.Visible : Visibility.Collapsed;
        // 听视频模式直接向 libmpv 下发 vid=no 停掉视频硬解与 D3D11 渲染，大幅降低 GPU 功耗
        _engine?.SetVideoOutputEnabled(!_listenMode);
        if (_listenMode)
        {
            _listenStartedAt = DateTime.Now;
            _listenLabelSecond = 0;
            ListenBtnLabel.Text = "正在聆听 0:00";
            if (IsPlayingInIsland)
            {
                if (_engine != null && Owner?.Music is { } previous && previous!=this)
                    _engine.SetMuted(false);
                Owner?.FocusAudio(this);
            }
            Owner?.Park(this);
            BtnListenMode.Background = Application.Current.Resources["BiliAccentBrush"] as Brush;
            BtnListenMode.Foreground = Application.Current.Resources["BiliTextOnAccentBrush"] as Brush;
            SetControlBarVisible(true);
        }
        else
        {
            ListenBtnLabel.Text = "听视频";
            BtnListenMode.Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
            BtnListenMode.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        }
        ApplyLayoutMode();
    }

    private void OnPinTopClick(object sender, RoutedEventArgs e)
    {
        _isPinnedTop = !_isPinnedTop;
        PinTopToggleRequested?.Invoke(_isPinnedTop);
        BtnPinTop.Background = Application.Current.Resources[_isPinnedTop ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush;
        PinTopGlyph.Foreground = Application.Current.Resources[_isPinnedTop ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush;
        ShowHud(_isPinnedTop ? "已置顶窗口" : "已取消置顶");
    }

    private long _lastTouchInputTick;
    private Windows.Foundation.Point _lastMouseMovePt;

    private void OnControlBarPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        _pointerOverControlBar = true;
        SetControlBarVisible(true);
    }

    private void OnControlBarPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        _pointerOverControlBar = false;
        if (_controlBarVisible) StartControlAutoHideCountdown();
    }

    private void SetControlBarVisible(bool visible)
    {
        if (visible && _controlBarVisible && ControlBar.IsHitTestVisible && ControlBar.Opacity == 1) return;
        bool reveal = visible && !_controlBarVisible;
        _controlBarVisible = visible;
        if (reveal && _engine is { IsInitialized: true } engine) OnPositionChanged(engine.Position);
        if (!visible && HistoryAnchor.Visibility == Visibility.Visible) CancelResume();
        ControlBar.Opacity = visible ? 1.0 : 0.0;
        ControlBar.IsHitTestVisible = visible;
        if (!visible) _controlAutoHideTimer?.Stop();
    }

    private void StartControlAutoHideCountdown()
    {
        if (_controlAutoHideTimer == null) return;
        _controlAutoHideTimer.Stop();
        if (_engine?.State == PlaybackState.Playing && !_listenMode && !_pointerOverControlBar && !_flyoutOpen && !_danmakuInputFocused)
            _controlAutoHideTimer.Start();
    }

    private void ResetControlAutoHide()
    {
        SetControlBarVisible(true);
        StartControlAutoHideCountdown();
    }

    // ---- 1:1 完整触屏 / 精密触控板 / 鼠标 / 键盘手势引擎（严格对齐 WPF 历史迭代） ----

    private bool IsInsideControlBar(DependencyObject? source, bool allowEndOverlay = false)
    {
        for (var d = source; d != null && !ReferenceEquals(d, VideoStage); d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ControlBar) || ReferenceEquals(d, SkipNoticeBorder)
                || (!allowEndOverlay && ReferenceEquals(d, EndOverlay))
                || ReferenceEquals(d, StatsBadge) || ReferenceEquals(d, BtnWebBackToVideo) || d is ButtonBase or Slider or TextBox)
                return true;
        return false;
    }

    private readonly TwoFingerTap _twoFingerTap = new();

    private double CurrentPinchDistance()
    {
        if (_activeTouches.Count < 2) return 0;
        Windows.Foundation.Point? first = null;
        foreach (var p in _activeTouches.Values)
        {
            if (first == null) first = p;
            else
            {
                var dx = p.X - first.Value.X;
                var dy = p.Y - first.Value.Y;
                return Math.Sqrt(dx * dx + dy * dy);
            }
        }
        return 0;
    }

    private void CheckPinchGesture()
    {
        if (!_pinchActive || _pinchTriggered || _pinchStartDist <= 24) return;
        var scale = CurrentPinchDistance() / _pinchStartDist;
        if (scale >= 1.6)
        {
            _pinchTriggered = true;
            if (!_isFullscreen)
            {
                FullscreenToggleRequested?.Invoke(true);
                ShowHud("双指张开 · 全屏", "\uE740");
            }
        }
        else if (scale <= 0.6)
        {
            _pinchTriggered = true;
            if (_isFullscreen)
            {
                FullscreenToggleRequested?.Invoke(false);
                ShowHud("双指捏合 · 退出全屏", "\uE73F");
            }
        }
    }

    private void CancelSingleTouchGesture()
    {
        _touchHoldTimer?.Stop();
        _touchTapTimer?.Stop();
        _touchLastTapTick = 0;
        if (_holdSpeedActive) EndHoldSpeed();
        if (_touchSession != null)
        {
            _touchSession.Cancel();
            _touchSession = null;
        }
    }

    private bool CanStartStageGesture(DependencyObject? source, PointerDeviceType device, out bool pinchOnly)
    {
        // 已播完时只放行全屏触摸捏合，重播按钮等交互控件仍优先处理输入。
        pinchOnly = device == PointerDeviceType.Touch && _isFullscreen && EndOverlay.Visibility == Visibility.Visible;
        return !IsInsideControlBar(source, allowEndOverlay: pinchOnly);
    }

    private bool TrackStageTouch(uint id, Windows.Foundation.Point position, PointerDeviceType device, bool pinchOnly)
    {
        _lastTouchInputTick = Environment.TickCount64;
        _controlAutoHideTimer?.Stop();
        if (_activeTouches.Count == 0) _touchOnly = true;
        _touchOnly &= device == PointerDeviceType.Touch;
        _activeTouches[id] = position;
        _twoFingerTap.Press(id, position.X, position.Y, _lastTouchInputTick,
            !pinchOnly && device == PointerDeviceType.Touch && !_holdSpeedActive, _activeTouches.Count);
        if (pinchOnly || _activeTouches.Count >= 2)
        {
            // 结束遮罩上的第一指或普通画面的第二指落下：立刻锁死本轮手势为双指捏合，彻底禁止单指音量/亮度误触发直到所有手指抬起
            _pinchSessionLocked = true;
            _pinchVolumeSuppressUntil = Environment.TickCount64 + 550;
            _wheelAccum = 0;
            CancelSingleTouchGesture();
            if (_activeTouches.Count >= 3)
                StartVideoZoom();
            else if (_activeTouches.Count == 2 && !_threeFingerSession)
            {
                _pinchStartDist = CurrentPinchDistance();
                _pinchActive = _pinchStartDist > 24;
                _pinchTriggered = false;
            }
        }
        return _pinchSessionLocked || Environment.TickCount64 < _pinchVolumeSuppressUntil;
    }

    private void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!CanStartStageGesture(e.OriginalSource as DependencyObject, e.Pointer.PointerDeviceType, out var pinchOnly)) return;
        if (!pinchOnly) Focus(FocusState.Programmatic);

        var pt = e.GetCurrentPoint(VideoStage);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            // 按 WPF 历史规范（commit f2fef02）：右键不做快进，更绝不自动收起侧边栏（交由 RightTapped 呼出视频详情菜单）
            if (!pt.Properties.IsLeftButtonPressed) return;

            var now = Environment.TickCount64;
            var dx = pt.Position.X - _mouseLastClickPt.X;
            var dy = pt.Position.Y - _mouseLastClickPt.Y;
            if (_mouseLastClickTick > 0 && now - _mouseLastClickTick <= 260 && (dx * dx + dy * dy) <= 64)
            {
                _mouseSingleClickTimer?.Stop();
                _mouseLastClickTick = 0;
                _mouseDoubleHandled = true;
                _mouseLeftDown = false;
                if (CoreSvc.Settings.PlayerMouseClickTogglesControls)
                {
                    // 触控同款点击逻辑：双击 = 播放 / 暂停
                    SetControlBarVisible(true);
                    _engine?.TogglePlayPause();
                }
                else
                {
                    // B 站网页端逻辑：双击 = 进/退全屏
                    FullscreenToggleRequested?.Invoke(!_isFullscreen);
                }
                return;
            }

            _mouseDoubleHandled = false;
            _mouseLeftDown = true;
            _mouseLastClickTick = now;
            _mouseLastClickPt = pt.Position;
            // 长按与横滑独立。未保存过该偏好时沿用旧版行为。
            if (CoreSvc.Settings.HoldToSpeed ?? !CoreSvc.Settings.PlayerTouchpadWebStyle)
                StartHoldSpeedTimer();
            return;
        }

        // ---- 触屏 / 触控笔：双指捏合全屏 + 单指四向手势 + 双击播放暂停（已移除首次弹窗干扰） ----
        if (VideoStage.CapturePointer(e.Pointer) && _activeTouches.Count == 0)
            _capturedTouchPointer = e.Pointer;
        if (TrackStageTouch(e.Pointer.PointerId, pt.Position, e.Pointer.PointerDeviceType, pinchOnly))
        {
            e.Handled = true;
            return;
        }

        var nowTick = Environment.TickCount64;
        var tdx = pt.Position.X - _touchLastTapPt.X;
        var tdy = pt.Position.Y - _touchLastTapPt.Y;
        _touchIsDoubleTap = _touchLastTapTick > 0 && nowTick - _touchLastTapTick <= 300 && (tdx * tdx + tdy * tdy) <= 1024;
        _touchTapTimer?.Stop();
        _touchLastTapTick = 0;

        _touchPointerId = e.Pointer.PointerId;
        _touchSession = new PlayerTouchSession(pt.Position.X, pt.Position.Y, VideoStage.ActualWidth, VideoStage.ActualHeight);
        _touchStartPosMs = (long)(_engine?.Position.TotalMilliseconds ?? 0);
        _touchStartVolume = _engine?.Volume ?? CoreSvc.Settings.PlayerVolume;
        _touchStartBrightness = _touchBrightness;
        StartHoldSpeedTimer();
        e.Handled = true;
    }

    private bool TrackStageMove(uint id, Windows.Foundation.Point pt)
    {
        _twoFingerTap.Move(id, pt.X, pt.Y);
        _activeTouches[id] = pt;

        if (_activeTouches.Count >= 2)
        {
            _pinchSessionLocked = true;
            _pinchVolumeSuppressUntil = Environment.TickCount64 + 550;
            if (_threeFingerSession) MoveVideoZoom();
            else CheckPinchGesture();
        }
        return _pinchSessionLocked || _pinchActive;
    }

    private void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            // 过滤触摸抬手后 Windows 合成的尾随鼠标移动事件，防止把刚单击收起的控制栏瞬间重新唤出！
            if (Environment.TickCount64 - _lastTouchInputTick < 550) return;
            var mpt = e.GetCurrentPoint(VideoStage).Position;
            if (Math.Abs(mpt.X - _lastMouseMovePt.X) < 2.0 && Math.Abs(mpt.Y - _lastMouseMovePt.Y) < 2.0) return;
            _lastMouseMovePt = mpt;
            ResetControlAutoHide();
            return;
        }

        _lastTouchInputTick = Environment.TickCount64;
        if (!_activeTouches.ContainsKey(e.Pointer.PointerId)) return;
        var pt = e.GetCurrentPoint(VideoStage).Position;
        if (TrackStageMove(e.Pointer.PointerId, pt))
        {
            e.Handled = true;
            return;
        }

        if (_touchSession == null || e.Pointer.PointerId != _touchPointerId) return;
        var prevAction = _touchSession.Action;
        _touchSession.Move(pt.X, pt.Y);

        if (_touchSession.Action != PlayerTouchAction.Pending && prevAction == PlayerTouchAction.Pending)
            _touchHoldTimer?.Stop();

        switch (_touchSession.Action)
        {
            case PlayerTouchAction.Seek:
                var durMs = (long)Math.Max(1000, SeekSlider.Maximum * 1000);
                var targetMs = _touchSession.SeekTarget(_touchStartPosMs, durMs);
                var deltaSec = (targetMs - _touchStartPosMs) / 1000.0;
                var sign = deltaSec >= 0 ? "+" : "";
                _updatingSlider = true;
                SeekSlider.Value = targetMs / 1000.0;
                _mainTime = null;
                TimeText.Text = $"{FormatTime(TimeSpan.FromMilliseconds(targetMs))} / {FormatTime(TimeSpan.FromMilliseconds(durMs))}";
                _updatingSlider = false;
                ShowHud($"{FormatTime(TimeSpan.FromMilliseconds(targetMs))} / {FormatTime(TimeSpan.FromMilliseconds(durMs))} ({sign}{deltaSec:F0}秒) · 松手跳转", deltaSec >= 0 ? "\uEB9D" : "\uEB9E");
                SetControlBarVisible(true);
                e.Handled = true;
                break;

            case PlayerTouchAction.Volume:
                var vol = _touchSession.VolumeTarget(_touchStartVolume);
                SetUserVolume(vol);
                CoreSvc.Settings.PlayerVolume = vol;
                UpdateVolumeIconVisual();
                e.Handled = true;
                break;

            case PlayerTouchAction.Brightness:
                _touchBrightness = _touchSession.BrightnessTarget(_touchStartBrightness);
                TouchDimmer.Opacity = Math.Clamp(1.0 - _touchBrightness, 0.0, 0.8);
                ShowHud($"画面亮度 {(int)Math.Round(_touchBrightness * 100)}%", "\uE706");
                e.Handled = true;
                break;
        }
    }

    private void FinishPinchContact()
    {
        // 双指捏合期间抬起手指：绝不触发单指音量/进度/双击；所有手指抬起后再给 400ms 尾包静默窗口
        _pinchVolumeSuppressUntil = Environment.TickCount64 + 400;
        _wheelAccum = 0;
        if (_activeTouches.Count == 0)
        {
            _pinchSessionLocked = false;
            _pinchTriggered = false;
        }
        CancelSingleTouchGesture();
    }

    private void OnStagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _touchHoldTimer?.Stop();

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            if (!_mouseLeftDown) return;
            _mouseLeftDown = false;
            if (_holdSpeedActive)
            {
                EndHoldSpeed();
                _mouseLastClickTick = 0;
                return;
            }
            if (_mouseDoubleHandled)
            {
                _mouseDoubleHandled = false;
                return;
            }
            // 鼠标左键单击：延迟 220ms 执行播放/暂停，给双击留足判定窗口
            _mouseSingleClickTimer ??= CreateMouseSingleClickTimer();
            _mouseSingleClickTimer.Stop();
            _mouseSingleClickTimer.Start();
            return;
        }

        _lastTouchInputTick = Environment.TickCount64;
        if (!RemoveStageContact(e.Pointer.PointerId)) return;
        var releasePoint = e.GetCurrentPoint(VideoStage).Position;
        bool twoFingerMenu = _twoFingerTap.Release(e.Pointer.PointerId, releasePoint.X, releasePoint.Y,
            _lastTouchInputTick, _activeTouches.Count, _pinchTriggered || _holdSpeedActive);
        try { VideoStage.ReleasePointerCapture(e.Pointer); } catch { }
        if (_pinchSessionLocked)
        {
            FinishPinchContact();
            e.Handled = true;
            if (twoFingerMenu) ShowStageContextMenu(releasePoint);
            return;
        }

        if (_holdSpeedActive)
        {
            EndHoldSpeed();
            _touchSession = null;
            return;
        }

        if (_touchSession != null && e.Pointer.PointerId == _touchPointerId)
        {
            var action = _touchSession.Action;
            if (action == PlayerTouchAction.Seek)
            {
                var durMs = (long)Math.Max(1000, SeekSlider.Maximum * 1000);
                var targetSec = _touchSession.SeekTarget(_touchStartPosMs, durMs) / 1000.0;
                SeekByUser(TimeSpan.FromSeconds(targetSec));
                _engine?.Danmaku.ResetClock(targetSec);
            }
            else if (action is PlayerTouchAction.Volume or PlayerTouchAction.Brightness)
            {
                CoreSvc.Settings.Save();
            }
            else if (action == PlayerTouchAction.Pending && _activeTouches.Count == 0)
            {
                if (_touchIsDoubleTap)
                {
                    // 1:1 对齐原版 commit a4a79a0：触屏双击 = 播放 / 暂停（绝不切全屏、绝不误跳 ±10s）
                    _touchIsDoubleTap = false;
                    _touchLastTapTick = 0;
                    _touchTapTimer?.Stop();
                    SetControlBarVisible(true);
                    _engine?.TogglePlayPause();
                }
                else
                {
                    _touchLastTapTick = Environment.TickCount64;
                    _touchLastTapPt = e.GetCurrentPoint(VideoStage).Position;
                    _touchTapTimer ??= CreateTouchSingleTapTimer();
                    _touchTapTimer.Stop();
                    _touchTapTimer.Start();
                }
            }
            _touchSession = null;
            if (action != PlayerTouchAction.Pending) ResetControlAutoHide();
        }
        e.Handled = true;
    }

    private void OnStagePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _twoFingerTap.Reset();
        RemoveStageContact(e.Pointer.PointerId);
        if (_activeTouches.Count == 0) { _pinchSessionLocked = false; _pinchTriggered = false; }
        _mouseLeftDown = false;
        CancelSingleTouchGesture();
    }

    private void OnStagePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedTouchPointer != null && e.Pointer.PointerId == _capturedTouchPointer.PointerId)
            _capturedTouchPointer = null;
        if (!RemoveStageContact(e.Pointer.PointerId)) return;
        _twoFingerTap.Reset();
        if (_activeTouches.Count == 0)
        {
            _pinchActive = false;
            _pinchSessionLocked = false;
            _pinchTriggered = false;
            CancelSingleTouchGesture();
        }
    }

    private void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        // 关键修复：触摸指针抬手瞬间 WinUI 3 会立即派发 PointerExited；若在这里调 ResetControlAutoHide() 会强行把控制栏弹出来，
        // 紧接着 260ms 后 _touchTapTimer 判定“控制栏当前可见”又把它立刻收起（“点一下出来马上收回”的真根因）！
        // 仅允许真实鼠标移出视频区时维持自动隐藏倒计时，绝不在 PointerExited 强行呼出已隐藏的控制栏。
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        if (Environment.TickCount64 - _lastTouchInputTick < 550) return;
        if (_touchSession == null && !_holdSpeedActive && _controlBarVisible)
            StartControlAutoHideCountdown();
    }

    private DispatcherTimer CreateMouseSingleClickTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_disposed || _mouseDoubleHandled) return;
            if (CoreSvc.Settings.PlayerMouseClickTogglesControls)
            {
                if (_controlBarVisible) SetControlBarVisible(false);
                else ResetControlAutoHide();
            }
            else
            {
                _engine?.TogglePlayPause();
            }
        };
        return t;
    }

    // ---- 触控板双指点按 / 鼠标右键：1:1 B 站网页端视频详情右键菜单 ----

    private void OnStageRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || _disposed || IsInsideControlBar(e.OriginalSource as DependencyObject)) return;
        // 触屏长按用于 2x 倍速快进，Windows 会将其合成为 PointerDeviceType.Touch 的 RightTapped（及偶发尾随合成右键）；
        // 必须拦截丢弃触屏触发，仅放行触控板双指点按 / 鼠标右键 / 触控笔侧键右键，彻底杜绝触屏长按加速后误弹菜单！
        if (e.PointerDeviceType == PointerDeviceType.Touch
            || _holdSpeedActive
            || Environment.TickCount64 - _lastTouchInputTick < 700)
        {
            e.Handled = true;
            return;
        }
        e.Handled = true;
        ShowStageContextMenu(e.GetPosition(VideoStage));
    }

    private void ShowStageContextMenu(Windows.Foundation.Point pos)
    {
        if (_disposed || _flyoutOpen || VideoStage.XamlRoot == null) return;
        var menu = new MenuFlyout();

        var isPlaying = _engine != null && PlaybackStateResolver.ShouldShowPauseIcon(_engine.State, _engine.IsPausedByUser);
        var playItem = new MenuFlyoutItem { Text = isPlaying ? "暂停播放 (Space / Enter)" : "继续播放 (Space / Enter)" };
        playItem.Click += (_, _) => _engine?.TogglePlayPause();
        menu.Items.Add(playItem);

        var isMuted = _engine?.IsMuted == true;
        var muteItem = new MenuFlyoutItem { Text = isMuted ? "取消静音 (M)" : "静音 (M)" };
        muteItem.Click += (_, _) =>
        {
            if (_engine == null) return;
            ToggleUserMute();
        };
        menu.Items.Add(muteItem);

        var endModeSub = new MenuFlyoutSubItem { Text = "播完行为" };
        var isLoopNow = _engine?.IsLooping == true;
        var modeAutoNext = new ToggleMenuFlyoutItem { Text = "自动连播下一集", IsChecked = !isLoopNow && _autoPlayNext };
        modeAutoNext.Click += (_, _) =>
        {
            ApplyEndMode(0);
            ShowHud("播完行为：自动连播下一集", "\uE893");
        };
        var modeLoop = new ToggleMenuFlyoutItem { Text = "单集循环 / 洗脑循环 (L)", IsChecked = isLoopNow };
        modeLoop.Click += (_, _) =>
        {
            ApplyEndMode(1);
            ShowHud("播完行为：单集循环", "\uE8EE");
        };
        var modeStop = new ToggleMenuFlyoutItem { Text = "播完暂停", IsChecked = !isLoopNow && !_autoPlayNext };
        modeStop.Click += (_, _) =>
        {
            ApplyEndMode(2);
            ShowHud("播完行为：播完暂停", "\uE769");
        };
        endModeSub.Items.Add(modeAutoNext);
        endModeSub.Items.Add(modeLoop);
        endModeSub.Items.Add(modeStop);
        menu.Items.Add(endModeSub);

        var mirrorItem = new ToggleMenuFlyoutItem { Text = "镜像画面（水平翻转）", IsChecked = _engine?.IsMirrored == true };
        mirrorItem.Click += (_, _) =>
        {
            if (_engine == null) return;
            var next = !_engine.IsMirrored;
            _engine.SetHorizontalMirror(next);
            ShowHud(next ? "已开启镜像画面" : "已恢复正常画面", "\uE8B4");
        };
        menu.Items.Add(mirrorItem);

        var aspectSub = new MenuFlyoutSubItem { Text = "画面比例与填充" };
        var curAspect = _engine?.AspectMode ?? "auto";
        foreach (var (mode, label) in new[] { ("auto", "默认比例（自适应）"), ("fill", "铺满画面（裁剪黑边）"), ("16:9", "强制 16:9"), ("4:3", "强制 4:3") })
        {
            var m = mode;
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = curAspect == m };
            item.Click += (_, _) =>
            {
                ResetVideoZoom();
                _engine?.SetVideoAspectMode(m);
                ShowHud($"画面比例：{label}", "\uE740");
            };
            aspectSub.Items.Add(item);
        }
        menu.Items.Add(aspectSub);

        var rotateSub = new MenuFlyoutSubItem { Text = $"画面旋转（{_engine?.VideoRotation ?? 0}°）" };
        var curRot = _engine?.VideoRotation ?? 0;
        foreach (var (deg, label) in new[] { (0, "0°（正常）"), (90, "90°（顺时针）"), (180, "180°（倒置）"), (270, "270°（逆时针）") })
        {
            var d = deg;
            var lbl = label;
            var item = new ToggleMenuFlyoutItem { Text = lbl, IsChecked = curRot == d };
            item.Click += (_, _) =>
            {
                ResetVideoZoom();
                _engine?.SetVideoRotation(d);
                ShowHud($"画面旋转：{lbl}", "\uE7AD");
            };
            rotateSub.Items.Add(item);
        }
        menu.Items.Add(rotateSub);

        var shotItem = new MenuFlyoutItem { Text = "截取当前画面 (Ctrl+S)", Icon = new FontIcon { Glyph = "\uE722" } };
        shotItem.Click += (_, _) => _ = CaptureScreenshotAsync();
        menu.Items.Add(shotItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        // 清晰度 / 倍速 / 超分 / HDR / 音频输出快捷入口
        if (_activeVideoUrl != null)
        {
            var qSub = new MenuFlyoutSubItem { Text = $"清晰度（{QualityLabel(_activeQn)}）" };
            AddQualityChoices(qSub.Items);
            menu.Items.Add(qSub);
            menu.Items.Add(BuildCodecMenu());
        }

        var rateSub = new MenuFlyoutSubItem { Text = $"播放倍速（{(_engine?.PlaybackRate ?? 1.0):0.##}x）" };
        foreach (var r in PlaybackRates)
        {
            var rate = r;
            var item = new ToggleMenuFlyoutItem { Text = $"{rate:0.##}x", IsChecked = Math.Abs((_engine?.PlaybackRate ?? 1.0) - rate) < 0.01 };
            item.Click += (_, _) =>
            {
                _engine?.SetRate(rate);
                RateText.Text = $"{rate:0.##}x";
                ShowHud($"倍速 {rate:0.##}x", "\uE7C1");
            };
            rateSub.Items.Add(item);
        }
        menu.Items.Add(rateSub);

        menu.Items.Add(BuildEnhancementSubMenu());
        menu.Items.Add(BuildHdrColorSubMenu());
        menu.Items.Add(BuildAudioOutputSubMenu());

        var viewSub = new MenuFlyoutSubItem { Text = "视图与窗口" };
        var fsItem = new ToggleMenuFlyoutItem { Text = "全屏播放 (F)", IsChecked = _isFullscreen };
        fsItem.Click += (_, _) => FullscreenToggleRequested?.Invoke(!_isFullscreen);
        viewSub.Items.Add(fsItem);

        var fillItem = new ToggleMenuFlyoutItem { Text = "铺满窗口 / 网页全屏 (W)", IsChecked = _isFillWindow };
        fillItem.Click += (_, _) => ToggleFillWindow();
        viewSub.Items.Add(fillItem);

        if (PipToggleRequested != null && !_embeddedMode)
        {
            if (_isPip)
            {
                var park = new MenuFlyoutItem { Text="收回超级岛" };
                park.Click += (_,_) => Owner?.Park(this);
                viewSub.Items.Add(park);
            }
            var pipItem = new ToggleMenuFlyoutItem { Text = "画中画小窗 (P)", IsChecked = _isPip };
            pipItem.Click += (_, _) => PipToggleRequested?.Invoke(!_isPip);
            viewSub.Items.Add(pipItem);
        }

        var listenItem = new ToggleMenuFlyoutItem { Text = "听视频模式", IsChecked = _listenMode };
        listenItem.Click += (_, _) => OnListenModeClick(this, new RoutedEventArgs());
        viewSub.Items.Add(listenItem);

        var pinItem = new ToggleMenuFlyoutItem { Text = "窗口置顶", IsChecked = _isPinnedTop };
        pinItem.Click += (_, _) => OnPinTopClick(this, new RoutedEventArgs());
        viewSub.Items.Add(pinItem);
        menu.Items.Add(viewSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        var statsItem = new ToggleMenuFlyoutItem { Text = "视频统计信息 (I)", IsChecked = StatsBadge.Visibility == Visibility.Visible };
        statsItem.Click += (_, _) => ToggleStatsOverlay();
        menu.Items.Add(statsItem);

        var shareUrl = GetCurrentShareUrl();
        if (!string.IsNullOrWhiteSpace(shareUrl))
        {
            var openBrowser = new MenuFlyoutItem { Text = "在浏览器中打开", Icon = new FontIcon { Glyph = "\uE8A7" } };
            openBrowser.Click += (_, _) => OpenCurrentVideoInExternalBrowser();
            menu.Items.Add(openBrowser);

            var copyUrl = new MenuFlyoutItem { Text = "复制视频链接" };
            copyUrl.Click += (_, _) => CopyTextToClipboard(shareUrl, "已复制视频链接");
            menu.Items.Add(copyUrl);

            var curSec = (int)Math.Max(0, _engine?.Position.TotalSeconds ?? 0);
            var sep = shareUrl.Contains('?') ? "&" : "?";
            var copyTimeUrl = new MenuFlyoutItem { Text = $"复制空降链接（{FormatTime(TimeSpan.FromSeconds(curSec))}）" };
            copyTimeUrl.Click += (_, _) => CopyTextToClipboard($"{shareUrl}{sep}t={curSec}", "已复制当前时间点链接");
            menu.Items.Add(copyTimeUrl);

            if (!string.IsNullOrWhiteSpace(_activeBvid))
            {
                var copyBv = new MenuFlyoutItem { Text = $"复制 BV 号（{_activeBvid}）" };
                copyBv.Click += (_, _) => CopyTextToClipboard(_activeBvid, $"已复制 {_activeBvid}");
                menu.Items.Add(copyBv);
            }
        }

        var helpItem = new MenuFlyoutItem { Text = "手势与快捷键" };
        helpItem.Click += (_, _) => _ = ShowShortcutsDialogAsync();
        menu.Items.Add(helpItem);

        BindControlBarFlyout(menu);
        menu.ShowAt(VideoStage, new FlyoutShowOptions { Position = pos });
    }

    private string? GetCurrentShareUrl()
    {
        if (!string.IsNullOrWhiteSpace(_activeRedirectUrl))
            return _activeRedirectUrl;
        if (_activeEpId > 0)
            return $"https://www.bilibili.com/bangumi/play/ep{_activeEpId}";
        if (!string.IsNullOrWhiteSpace(_activeBvid))
            return $"https://www.bilibili.com/video/{_activeBvid}";
        return null;
    }

    private string _lastErrorTitle = "";
    private string _lastErrorMessage = "";

    internal void ShowErrorOverlay(string title, string message)
    {
        _lastErrorTitle = title ?? "";
        _lastErrorMessage = message ?? "";
        ErrorOverlayTitle.Text = title;
        ErrorOverlayMessage.Text = message;
        BtnErrorOpenBrowser.Visibility = !string.IsNullOrWhiteSpace(GetCurrentShareUrl()) ? Visibility.Visible : Visibility.Collapsed;
        ErrorOverlay.Visibility = Visibility.Visible;
        StopHeaderSignal();
        if (BrandSignals.IsNetworkFailure(message)) Owner?.TrySignal(BrandSignal.Network, this);
    }

    private void HideErrorOverlay()
    {
        if (ErrorOverlay != null) ErrorOverlay.Visibility = Visibility.Collapsed;
        if (ErrorMood != null)
        {
            ErrorMood.Visibility = Visibility.Collapsed;
            (ErrorMood.Child as BrandMark)?.Reset();
        }
    }

    private async void OnErrorDiagnoseClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot == null) return;
        var summary = string.IsNullOrWhiteSpace(_lastErrorTitle)
            ? _lastErrorMessage
            : $"{_lastErrorTitle}：{_lastErrorMessage}";
        await NetworkDiagnosticDialog.ShowAsync(
            XamlRoot,
            targetBvid: _activeBvid,
            targetCid: _activeCid,
            targetEpId: _activeEpId,
            targetTitle: _detail?.Title,
            lastError: summary);
    }

    private void OnErrorRetryClick(object sender, RoutedEventArgs e)
    {
        HideErrorOverlay();
        if (PendingVideoReturn is { } previous)
        {
            _ = ReturnToVideoAsync(previous);
            return;
        }
        if (_activeEpId > 0 || !string.IsNullOrWhiteSpace(_activeBvid))
        {
            EnsureEngineInitialized();
            if (IsCurrentVideoSource(_playbackSessionGen) && (_activeEpId > 0 || (_activeCid > 0 && _detail != null)))
                _ = OpenStreamAsync(_activeBvid, _activeCid, CoreSvc.Settings.PreferredQualityQn, 0);
            else
                _ = PlayInPlaceAsync(_activeBvid, _detail?.Title, _activeCid, _activeEpId,
                    queue: _watchLater is { } queue && IsCurrentLaterQueue(queue) ? queue : null);
        }
    }

    private void OnErrorOpenBrowserClick(object sender, RoutedEventArgs e) => OpenCurrentVideoInExternalBrowser();

    private void OpenCurrentVideoInExternalBrowser()
    {
        var url = GetCurrentShareUrl();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!LinkLauncher.OpenInSystemBrowser(url))
            ShowHud("无法打开浏览器：链接无效或协议不受支持", "\uE783");
    }

    private void ToggleStatsOverlay()
    {
        var show = StatsBadge.Visibility != Visibility.Visible;
        StatsBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) RefreshStatsBadgeText();
    }

    private void RefreshStatsBadgeText()
    {
        if (_engine == null || !_engine.IsInitialized) return;
        var st = _engine.GetDetailedStats();
        var disp = _engine.DisplayInfo;
        var colorInfo = string.IsNullOrWhiteSpace(st.ColorPrimaries) && string.IsNullOrWhiteSpace(st.ColorTrc)
            ? "未知"
            : $"{st.ColorPrimaries} / {st.ColorTrc}";
        var audioInfo = string.IsNullOrWhiteSpace(st.AudioCodec)
            ? "无音轨"
            : $"{st.AudioCodec.ToUpperInvariant()} · {st.AudioChannels} · {st.AudioSampleRate}Hz";
        OverlayBadgeText.Text =
            $"引擎: {st.EngineVersion}\n" +
            $"显卡: {st.GpuAdapter}\n" +
            $"视频: {st.VideoCodec} · {st.VideoWidth}x{st.VideoHeight} @ {st.Fps:F1}fps · {st.PixelFormat} · 硬解={st.Hwdec}\n" +
            $"色彩: 源({colorInfo}) → 表面({st.SurfaceModeSummary})\n" +
            $"HDR/ICC: {st.ColorManagementSummary}\n" +
            $"屏幕: {(disp.IsHdrActive ? $"HDR {disp.BitsPerColor}-bit {disp.MaxLuminance:0} nits" : $"SDR {disp.BitsPerColor}-bit")}\n" +
            $"超分: {st.EnhancementSummary}\n" +
            $"音频: {audioInfo} | 输出: {st.AudioOutputSummary}\n" +
            $"缓冲: {st.CacheSeconds:F1}s · 帧数={st.RenderedFrames} · 丢帧={st.DroppedFrames} · 弹幕={_engine.Danmaku.MeasuredFps:F0}Hz ({_engine.Danmaku.ActiveCount}/{_engine.Danmaku.TotalLoaded})";
    }

    private void OnCopyStatsClick(object sender, RoutedEventArgs e)
    {
        RefreshStatsBadgeText();
        CopyTextToClipboard(OverlayBadgeText.Text, "已复制视频统计信息");
    }

    private void OnCloseStatsClick(object sender, RoutedEventArgs e)
    {
        StatsBadge.Visibility = Visibility.Collapsed;
    }

    private void CopyTextToClipboard(string text, string toast)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            ShowHud(toast, "\uE8C8");
        }
        catch { }
    }

    private async Task ShowShortcutsDialogAsync()
    {
        if (XamlRoot == null) return;
        var settings = CoreSvc.Settings;
        var body = $"画面滚动音量    每格 {settings.VolumeWheelStep}%{(settings.ReverseVolumeWheel ? "（反向）" : "")}\n" +
            "网页布局的大画面滚动时会浏览评论。\n" +
            $"双指横滑进度    {(settings.PlayerTouchpadWebStyle ? "已关闭" : "已开启")}\n" +
            $"鼠标长按加速    {((settings.HoldToSpeed ?? !settings.PlayerTouchpadWebStyle) ? "已开启" : "已关闭")}\n" +
            "以上操作可在「设置 → 播放」中调整。\n\n" +
            PlayerShortcuts.Help + "\nEsc    退出当前模式或返回\n\n" +
            "双指点按 / 右键      打开视频详情右键菜单\n" +
            "双指张开 / 捏合      进入 / 退出全屏\n" +
            "三指张开 / 捏合      缩放画面，三指移动可平移\n" +
            "Ctrl + 滚轮          以指针为中心缩放，轻点画面后可还原";
        var dlg = new ContentDialog
        {
            Title = "播放器快捷键与手势说明",
            Content = new ScrollViewer { MaxHeight = Math.Max(140, XamlRoot.Size.Height - 220),
                Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 21, IsTextSelectionEnabled = true } },
            CloseButtonText = "知道了",
            XamlRoot = XamlRoot
        };
        await WinUiDialogService.ShowAsync(dlg);
    }

    private DispatcherTimer CreateTouchSingleTapTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _touchLastTapTick = 0;
            if (_disposed) return;
            if (_controlBarVisible) SetControlBarVisible(false);
            else ResetControlAutoHide();
        };
        return t;
    }

    private void OnStagePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideControlBar(e.OriginalSource as DependencyObject)) return;
        var props = e.GetCurrentPoint(VideoStage).Properties;
        if (props.IsHorizontalMouseWheel) return;
        var delta = props.MouseWheelDelta;
        if (delta == 0) return;

        // Windows 也可能把触控板捏合投递成 Ctrl+滚轮。
        var ctrl = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ||
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl)
        {
            ZoomWithWheel(delta, e.GetCurrentPoint(VideoStage).Position);
            e.Handled = true;
            return;
        }

        if (_pinchSessionLocked || Environment.TickCount64 < _pinchVolumeSuppressUntil)
        {
            _wheelAccum = 0;
            e.Handled = true;
            return;
        }

        // 2. 网页布局下视频处于左栏大屏状态时：滚轮向上/下平滑滚动左侧评论页（触发视频平滑停靠右栏）
        if (_mountedLayout == PlayerLayoutMode.Web && _webDockProgress < 0.55)
        {
            if (!WinUiWheelScroll.HandleExternalWheel(WebLeftScroll, delta))
            {
                var nextOffset = Math.Clamp(WebLeftScroll.VerticalOffset - delta * 0.45, 0, WebLeftScroll.ScrollableHeight);
                WebLeftScroll.ChangeView(null, nextOffset, null, disableAnimation: true);
            }
            e.Handled = true;
            return;
        }

        // 3. 累加 ±120 为一格，按当前步长调音量（杜绝触控板小包导致音量乱跳！）
        if (Math.Sign(delta) != Math.Sign(_wheelAccum)) _wheelAccum = 0;
        _wheelAccum += delta;
        var notches = _wheelAccum / 120;
        if (notches != 0)
        {
            _wheelAccum -= notches * 120;
            var curVol = _engine?.Volume ?? CoreSvc.Settings.PlayerVolume;
            var v = Math.Clamp(curVol + notches * CoreSvc.Settings.VolumeWheelStep * (CoreSvc.Settings.ReverseVolumeWheel ? -1 : 1), 0, 100);
            SetUserVolume(v);
            VolumePreference.Remember(v);
            UpdateVolumeIconVisual();
        }
        e.Handled = true;
    }

    // ---- 统一横向触控板 / 横向滚轮路由（PlayerWindow / MainWindow 嵌入式播放器共用） ----

    public WinUiPrecisionTouchpadInput.Target? ResolvePrecisionTouchpadTarget(Window window, Windows.Foundation.Point screenPoint) => null;

    public bool HandleLegacyHorizontalWheel(Window window, int delta, Windows.Foundation.Point screenPoint)
    {
        if (_disposed || delta == 0 || _activeTouches.Count > 0) return false;

        // 0. 打开的弹层（表情面板分组条等）内原生横向 ScrollViewer 最高优先
        if (WinUiHorizontalSwipe.TryScrollOpenPopupHorizontal(window, delta, screenPoint))
            return true;

        // 1. 网页停靠时视频叠在右侧栏上方，先测视频区域再测右侧栏；仅在用户启用时处理视频区横滑
        if (_legacyHWheelRegion == 1 || WinUiPrecisionTouchpadInput.ContainsViewportPoint(window, VideoStage, screenPoint))
        {
            if (CoreSvc.Settings.PlayerTouchpadWebStyle)
            {
                if (_legacyHWheelRegion == 1) FinishLegacyHorizontalWheel(commit: false);
                return true;
            }
            if (_legacyHWheelRegion == 0)
            {
                _legacyHWheelRegion = 1;
                BeginPrecisionVideoSeek();
            }
            _legacyHWheelAccum += delta;
            if (_legacyHWheelIdle == null)
            {
                _legacyHWheelIdle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
                _legacyHWheelIdle.Tick += (_, _) => FinishLegacyHorizontalWheel(commit: true);
            }
            _legacyHWheelIdle.Stop();
            _legacyHWheelIdle.Start();
            PreviewPrecisionVideoSeek(Math.Clamp(_legacyHWheelAccum / 420.0, -1.0, 1.0));
            return true;
        }

        // 2. 光标下的原生横向 ScrollViewer（如合集/分P横向条）优先左右滚
        if (WinUiHorizontalSwipe.TryScrollHorizontalViewer(window, LayoutRoot, delta, screenPoint))
            return true;

        // 3. 右侧面板（并排：简介↔评论；网页/竖屏：简介↔推荐）优先直通横滑翻页器，不再把侧滚轮劫持成左栏上下竖滑
        if (SidePanelHost.Visibility == Visibility.Visible && _sideSwipe != null &&
            WinUiPrecisionTouchpadInput.ContainsViewportPoint(window, SidePanelHost, screenPoint))
        {
            return _sideSwipe.HandleExternalHorizontalWheel(delta);
        }

        // 吞掉未匹配的横向滚轮避免被鼠标驱动或竖向 ScrollViewer 误转为上下滑
        return true;
    }

    private void ResetLegacyHorizontalWheel()
    {
        _legacyHWheelIdle?.Stop();
        _legacyHWheelAccum = 0;
        _legacyHWheelRegion = 0;
    }

    private void FinishLegacyHorizontalWheel(bool commit)
    {
        var region = _legacyHWheelRegion;
        ResetLegacyHorizontalWheel();
        if (region == 1) EndPrecisionVideoSeek(commit);
    }

    private void BeginPrecisionVideoSeek()
    {
        _ptpVideoActive = true;
        _ptpVideoProgress = 0;
        _ptpVideoStartMs = _ptpVideoTargetMs = (long)Math.Max(0, _engine?.Position.TotalMilliseconds ?? 0);
    }

    private void PreviewPrecisionVideoSeek(double progress)
    {
        if (_disposed || _engine == null) return;
        var durMs = (long)Math.Max(0, SeekSlider.Maximum * 1000);
        if (durMs <= 1000) return;
        _ptpVideoProgress = progress;
        var range = Math.Clamp(durMs * 0.1, 30_000, 120_000);
        _ptpVideoTargetMs = (long)Math.Clamp(_ptpVideoStartMs - progress * range, 0, Math.Max(0, durMs - 250));

        _updatingSlider = true;
        SeekSlider.Value = _ptpVideoTargetMs / 1000.0;
        _mainTime = null;
        TimeText.Text = $"{FormatTime(TimeSpan.FromMilliseconds(_ptpVideoTargetMs))} / {FormatTime(TimeSpan.FromMilliseconds(durMs))}";
        _updatingSlider = false;
        ShowHud($"{FormatTime(TimeSpan.FromMilliseconds(_ptpVideoTargetMs))} / {FormatTime(TimeSpan.FromMilliseconds(durMs))} · 松手跳转", progress <= 0 ? "\uEB9D" : "\uEB9E");
    }

    private void EndPrecisionVideoSeek(bool commit)
    {
        if (!_ptpVideoActive) return;
        _ptpVideoActive = false;
        if (commit && Math.Abs(_ptpVideoProgress) > 0.0001 && SeekSlider.Maximum > 1)
        {
            var sec = _ptpVideoTargetMs / 1000.0;
            SeekByUser(TimeSpan.FromSeconds(sec));
            _engine?.Danmaku.ResetClock(sec);
        }
    }

    private void StartHoldSpeedTimer()
    {
        _touchHoldTimer ??= CreateTouchHoldTimer();
        _touchHoldTimer.Stop();
        _touchHoldTimer.Start();
    }

    private DispatcherTimer CreateTouchHoldTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_touchSession != null && !_touchSession.TryHold()) return;
            if (_engine == null || _holdSpeedActive || _engine.State != PlaybackState.Playing) return;
            StartFastForwardHold();
        };
        return t;
    }

    private void StartFastForwardHold()
    {
        if (_engine == null || _holdSpeedActive) return;
        _preHoldRate = _engine.PlaybackRate;
        _holdSpeedActive = true;
        _engine.SetRate(2.0);
        SpeedOsdText.Text = "2.0x 快进中 · 松手恢复";
        SpeedOsd.Visibility = Visibility.Visible;
    }

    private void EndHoldSpeed()
    {
        if (!_holdSpeedActive) return;
        _holdSpeedActive = false;
        _engine?.SetRate(_preHoldRate);
        SpeedOsd.Visibility = Visibility.Collapsed;
        ShowHud($"已恢复 {_preHoldRate:0.##}x", "\uE7C1");
    }

    // ---- 键盘快捷键（PreviewKeyDown 隧道拦截，彻底避免焦点留在按钮/滑块时吞掉空格/回车/ESC！） ----

    private bool HasOpenModalPopup()
    {
        if (XamlRoot == null) return false;
        foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
        {
            if (p.Child is ToolTip) continue;
            return true;
        }
        return false;
    }

    private static bool IsTextInputFocused(XamlRoot? root) =>
        root != null && FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;

    private static readonly double[] PlaybackRates = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    public bool HandleWindowPreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (_disposed || e.Handled) return false;
        if (HasOpenModalPopup()) return false;

        if (IsTextInputFocused(XamlRoot))
        {
            if (e.Key == VirtualKey.Escape)
            {
                // 输入框聚焦时按 ESC 先退出输入焦点，再按即可退出全屏或关闭窗口
                Focus(FocusState.Programmatic);
                e.Handled = true;
                return true;
            }
            return false;
        }

        var action = PlayerShortcuts.Resolve(PlayerChord.Read(e.Key));
        if (action.Ctrl && action.Key == VirtualKey.S)
        {
            _ = CaptureScreenshotAsync();
            e.Handled = true;
            return true;
        }
        var shift = action.Shift;

        switch (action.Key)
        {
            case VirtualKey.Space:
            case VirtualKey.Enter:
            case VirtualKey.K:
                if (_engine != null)
                {
                    var willPause = _engine.State == PlaybackState.Playing;
                    _engine.TogglePlayPause();
                    ShowHud(willPause ? "已暂停" : "继续播放", willPause ? "\uE769" : "\uE768");
                }
                e.Handled = true;
                return true;

            case VirtualKey.Right:
                if (shift)
                {
                    SeekRelativeByUser(30);
                    ShowHud("快进 +30s", "\uEB9D");
                    e.Handled = true;
                    return true;
                }
                if (!_rightKeyDown)
                {
                    _heldSeekKey = e.Key;
                    _rightKeyDown = true;
                    _rightKeyFastForward = false;
                    if (_rightKeyHoldTimer == null)
                    {
                        _rightKeyHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                        _rightKeyHoldTimer.Tick += (_, _) =>
                        {
                            _rightKeyHoldTimer.Stop();
                            if (_rightKeyDown && _engine?.State == PlaybackState.Playing)
                            {
                                _rightKeyFastForward = true;
                                StartFastForwardHold();
                            }
                        };
                    }
                    _rightKeyHoldTimer.Stop();
                    _rightKeyHoldTimer.Start();
                }
                e.Handled = true;
                return true;

            case VirtualKey.Left:
                var step = shift ? -30 : -5;
                SeekRelativeByUser(step);
                ShowHud($"快退 {step}s", "\uEB9E");
                e.Handled = true;
                return true;

            case VirtualKey.Up:
                var upV = Math.Clamp((_engine?.Volume ?? CoreSvc.Settings.PlayerVolume) + 5, 0, 100);
                SetUserVolume(upV);
                VolumePreference.Remember(upV);
                UpdateVolumeIconVisual();
                e.Handled = true;
                return true;

            case VirtualKey.Down:
                var dnV = Math.Clamp((_engine?.Volume ?? CoreSvc.Settings.PlayerVolume) - 5, 0, 100);
                SetUserVolume(dnV);
                VolumePreference.Remember(dnV);
                UpdateVolumeIconVisual();
                e.Handled = true;
                return true;

            case VirtualKey.F:
                FullscreenToggleRequested?.Invoke(!_isFullscreen);
                e.Handled = true;
                return true;

            case VirtualKey.W:
                ToggleFillWindow();
                e.Handled = true;
                return true;

            case VirtualKey.P:
                if (PipToggleRequested != null && !_embeddedMode)
                {
                    PipToggleRequested.Invoke(!_isPip);
                    e.Handled = true;
                    return true;
                }
                return false;

            case VirtualKey.D:
                OnToggleDanmakuClick(this, new RoutedEventArgs());
                e.Handled = true;
                return true;

            case VirtualKey.I:
                ToggleStatsOverlay();
                e.Handled = true;
                return true;

            case VirtualKey.M:
                if (_engine != null)
                {
                    ToggleUserMute();
                }
                e.Handled = true;
                return true;

            case VirtualKey.L:
                if (_engine != null)
                {
                    var nextLoop = !_engine.IsLooping;
                    ApplyEndMode(nextLoop ? 1 : _autoPlayNext ? 0 : 2);
                    ShowHud(nextLoop ? "已开启单集循环" : "已关闭单集循环", "\uE8EE");
                }
                e.Handled = true;
                return true;

            case (VirtualKey)219: // '[' 减速
            case (VirtualKey)221: // ']' 加速
                if (_engine != null)
                {
                    var cur = _engine.PlaybackRate;
                    var idx = 2;
                    var bestDiff = double.MaxValue;
                    for (var i = 0; i < PlaybackRates.Length; i++)
                    {
                        var d = Math.Abs(PlaybackRates[i] - cur);
                        if (d < bestDiff) { bestDiff = d; idx = i; }
                    }
                    var nextIdx = Math.Clamp(idx + (action.Key == (VirtualKey)221 ? 1 : -1), 0, PlaybackRates.Length - 1);
                    var nextRate = PlaybackRates[nextIdx];
                    _engine.SetRate(nextRate);
                    RateText.Text = $"{nextRate:0.##}x";
                    ShowHud($"倍速 {nextRate:0.##}x", "\uE7C1");
                }
                e.Handled = true;
                return true;

            case (VirtualKey)188: // ',' 逐帧后退
            case (VirtualKey)190: // '.' 逐帧前进
                if (_engine != null)
                {
                    var fwd = action.Key == (VirtualKey)190;
                    _engine.FrameStep(fwd);
                    ShowHud(fwd ? "前进一帧" : "后退一帧", fwd ? "\uE893" : "\uE892");
                }
                e.Handled = true;
                return true;

            case VirtualKey.Number0:
            case VirtualKey.Number1:
            case VirtualKey.Number2:
            case VirtualKey.Number3:
            case VirtualKey.Number4:
            case VirtualKey.Number5:
            case VirtualKey.Number6:
            case VirtualKey.Number7:
            case VirtualKey.Number8:
            case VirtualKey.Number9:
                if (_engine != null && SeekSlider.Maximum > 2)
                {
                    var pct = (int)action.Key - (int)VirtualKey.Number0;
                    var sec = SeekSlider.Maximum * (pct / 10.0);
                    SeekByUser(TimeSpan.FromSeconds(sec));
                    _engine.Danmaku.ResetClock(sec);
                    ShowHud($"跳转至 {pct * 10}%", "\uEB9D");
                }
                e.Handled = true;
                return true;

            case VirtualKey.Escape:
                if (_commentGallery != null) CloseCommentPicture();
                else if (IsCommentDetailOpen) CloseCommentDetail(restoreScroll: true);
                else if (_isFullscreen) FullscreenToggleRequested?.Invoke(false);
                else if (_isPip) PipToggleRequested?.Invoke(false);
                else if (_isFillWindow) ToggleFillWindow();
                else if (_embeddedMode) EmbeddedBackRequested?.Invoke();
                else WindowCloseRequested?.Invoke();
                e.Handled = true;
                return true;
        }
        return false;
    }

    private VirtualKey _heldSeekKey;

    public bool HandleWindowPreviewKeyUp(KeyRoutedEventArgs e)
    {
        if (e.Key != _heldSeekKey || !_rightKeyDown) return false;
        _rightKeyHoldTimer?.Stop();
        var wasFf = _rightKeyFastForward;
        _rightKeyDown = false;
        _rightKeyFastForward = false;
        if (wasFf)
        {
            EndHoldSpeed();
        }
        else
        {
            SeekRelativeByUser(5);
            ShowHud("快进 +5s", "\uEB9D");
        }
        e.Handled = true;
        return true;
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e) => HandleWindowPreviewKeyDown(e);

    private void OnRootPreviewKeyUp(object sender, KeyRoutedEventArgs e) => HandleWindowPreviewKeyUp(e);

    private void ShowHud(string text, string? glyph = null)
    {
        if (MuteBrand.Busy) MuteBrand.Reset();
        MuteBrandHost.Visibility = Visibility.Collapsed;
        GestureHudText.Text = text;
        if (!string.IsNullOrEmpty(glyph))
        {
            GestureHudGlyph.Text = glyph;
            GestureHudGlyph.Visibility = Visibility.Visible;
        }
        else
        {
            GestureHudGlyph.Visibility = Visibility.Collapsed;
        }

        GestureHud.Visibility = Visibility.Visible;
        if (_hudTimer == null)
        {
            _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); MuteBrand.Reset(); GestureHud.Visibility = Visibility.Collapsed; };
        }
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private static string QualityLabel(int qn) => qn switch
    {
        127 => "8K",
        126 => "杜比视界",
        125 => "HDR",
        >= 120 => "4K",
        >= 116 => "1080P60",
        >= 112 => "1080P+",
        100 => "智能修复",
        >= 80 => "1080P",
        >= 64 => "720P",
        >= 32 => "480P",
        _ => "360P"
    };

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");

    /// <summary>配合 DWMWA_CLOAK 后台预渲染：提前填充标题与精确对齐的封面，保持零位移稳固衔接。</summary>
    public void PrepareSeamlessRevealEntrance(string? title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            TopTitleText.Text = title;
            DetailTitleText.Text = title;
            ListenOverlayTitle.Text = title;
        }
        TopPartText.Text = "";
        HideLoadingOverlay();
        try
        {
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(SidePanelContentRoot, true);
            var vis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidePanelContentRoot);
            vis.Opacity = 0.88f;
            vis.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
    }

    /// <summary>播放器窗口解除隐身瞬间的 120ms 纯透明度柔滑衔接（0px 竖向位移，绝不造成右栏跳动重排错觉）。</summary>
    public void PlaySeamlessRevealSideGlide()
    {
        try
        {
            var vis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidePanelContentRoot);
            var comp = vis.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(120);

            var opAnim = comp.CreateScalarKeyFrameAnimation();
            opAnim.Duration = dur;
            opAnim.InsertKeyFrame(0f, 0.88f);
            opAnim.InsertKeyFrame(1f, 1f, ease);
            vis.StartAnimation("Opacity", opAnim);
        }
        catch { }
    }

    /// <summary>
    /// 桌面独立播放器热复用重置：关闭后不销毁 XAML 视觉树与 HWND，后台释放 libmpv 并清空当前稿件状态，
    /// 让下次点开任意视频跳过 180ms 冷启动构造，实现毫秒级零卡顿「一镜到底」。
    /// </summary>
    public void ResetForReuse()
    {
        if (_disposed) return;
        ClearVideoHistory();
        ResetVideoZoom();
        ReportCurrentHistory(force: true);
        _readyForResume = false;
        StopHeaderSignal();
        _history.Reset();
        ResetCommentsForVideo();
        StopWebMorphClock();
        StopSeamlessMorph(restoreUi: false);
        _uiTimer?.Stop();
        _historyTimer?.Stop();
        _hudTimer?.Stop();
        ThemeReactionHost.Clear();
        MuteBrand.Reset();
        _controlAutoHideTimer?.Stop();
        _touchHoldTimer?.Stop();
        _touchTapTimer?.Stop();
        _mouseSingleClickTimer?.Stop();
        _rightKeyHoldTimer?.Stop();
        _legacyHWheelIdle?.Stop();
        _tripleHoldTimer?.Stop();
        _favHoldTimer?.Stop();
        _skipNoticeTimer?.Stop();
        _bufferingDelayTimer?.Stop();

        ++_playbackSessionGen;
        ++_streamGen;
        _seamlessRetryCount = 0;
        ResetTripleRings();
        ResetFavRing();

        DetachAndDisposeEngine(background: true);
        SetWatchLaterQueue(null);

        _detail = null;
        _seasonEpisodes = null;
        _activeBvid = "";
        _activeAid = 0;
        _activeCid = 0;
        _activeEpId = 0;
        _activeRedirectUrl = "";
        ClearStreamFailoverState();
        HideErrorOverlay();
        _detectedVideoWidth = 0;
        _detectedVideoHeight = 0;
        _videoSizeFromMetadata = false;
        _preboundDetailBvid = "";
        _subtitleTracks.Clear();
        _activeSubCues = Array.Empty<SubtitleCue>();
        _activeSubtitleKey = "";
        _sponsorSegments.Clear();
        _skippedSponsors.Clear();
        SponsorMarks.Children.Clear();
        SubtitleBtnText.Text = "字幕";
        _seekingByDrag = false;
        _holdSpeedActive = false;
        _rightKeyDown = false;
        _rightKeyFastForward = false;
        _isPinnedTop = false;
        _isFollowing = false;
        _pendingTabRestoreCommentOffset = null;
        BtnPinTop.Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        PinTopGlyph.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        _flyoutOpen = false;
        _danmakuInputFocused = false;
        _sendingDanmaku = false;
        DanmakuInput.Text = "";
        DmCharCountText.Visibility = Visibility.Collapsed;
        _twoFingerTap.Reset();
        _activeTouches.Clear();
        _threeFingerSession = _pinchSessionLocked = _pinchActive = _pinchTriggered = false;
        _touchSession = null;
        _updatingSlider = true;
        SeekSlider.Minimum = 0;
        SeekSlider.Maximum = 100;
        SeekSlider.Value = 0;
        _mainTime = null;
        TimeText.Text = "00:00 / 00:00";
        RateText.Text = "1.0x";
        _updatingSlider = false;
        CommentsStack.Children.Clear();
        RelatedStack.Children.Clear();
        PagesStack.Children.Clear();
        SeasonStack.Children.Clear();
        PagesSection.Visibility = Visibility.Collapsed;
        SeasonSection.Visibility = Visibility.Collapsed;
        EndOverlay.Visibility = Visibility.Collapsed;
        ListenOverlay.Visibility = Visibility.Collapsed;
        _portraitWebOverride=false;
        _listenMode = false;
        ListenBtnLabel.Text = "听视频";
        BtnListenMode.Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        BtnListenMode.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        _isFillWindow = false;
        _isPip = false;
        PipTools.Visibility=Visibility.Collapsed;
        _smtc?.Clear();
        FillWindowGlyph.Text = "\uE9A6";
        LoadingPosterImg.Source = null;
        LoadingPosterImg.Visibility = Visibility.Collapsed;
        _returnAnchor = null;
        _currentCoverImage = null;
        _currentCoverUrl = null;
        GestureHud.Visibility = Visibility.Collapsed;
        SpeedOsd.Visibility = Visibility.Collapsed;
        SkipNoticeBorder.Visibility = Visibility.Collapsed;
        SetControlBarVisible(true);
        SelectSideTab(0);
        ApplyLayoutMode();
    }

    public void DisposeInBackground()
    {
        if (_disposed) return;
        DisposeCore(backgroundEngine: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        DisposeCore(backgroundEngine: false);
    }

    private void DisposeCore(bool backgroundEngine)
    {
        if (_disposed) return;
        _disposed = true;
        CoreSvc.Session.AccountChanged -= OnVideoHistoryAccountChanged;
        ClearVideoHistory();
        if (_viewportPending) CompositionTarget.Rendering -= ApplyVideoZoom;
        StopHeaderSignal();
        ++_playbackSessionGen;
        ++_streamGen;
        CloseCommentPicture();
        WinUiScale.Unregister(SidePanelScaleHost);
        WinUiScale.Unregister(WebCommentsScaleHost);
        StopWebMorphClock();
        StopSeamlessMorph(restoreUi: false);
        ResetTripleRings();
        ResetFavRing();
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingChanged;
        CoreSvc.Settings.VideoEnhancementChanged -= OnVideoEnhancementSettingChanged;
        CoreSvc.Settings.ColorSettingsChanged -= OnColorSettingsChanged;
        CoreSvc.Settings.AudioSettingsChanged -= OnAudioSettingsChanged;
        WinUiThemeManager.SkinChanged -= RefreshSkinSurfaces;
        WinUiThemeManager.ThemeChanged -= RefreshSkinSurfaces;
        ReportCurrentHistory(force: true);
        _readyForResume = false;
        StopHeaderSignal();
        _history.Reset();
        UserStateBus.Instance.Unsubscribe(this);
        _uiTimer?.Stop();
        _historyTimer?.Stop();
        _hudTimer?.Stop();
        ThemeReactionHost.Clear();
        MuteBrand.Reset();
        _controlAutoHideTimer?.Stop();
        _touchHoldTimer?.Stop();
        _touchTapTimer?.Stop();
        _mouseSingleClickTimer?.Stop();
        _rightKeyHoldTimer?.Stop();
        _legacyHWheelIdle?.Stop();
        _tripleHoldTimer?.Stop();
        _favHoldTimer?.Stop();
        _skipNoticeTimer?.Stop();
        _bufferingDelayTimer?.Stop();
        DetachAndDisposeEngine(background: backgroundEngine);
        _smtc?.Dispose();
        _smtc = null;
    }

    private async Task CaptureScreenshotAsync()
    {
        var eng = _engine;
        if (_disposed || eng == null || !eng.IsInitialized) return;
        try
        {
            var dir = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "BiliTouch");
            Directory.CreateDirectory(dir);
            var fileName = $"BiliTouch_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            var outPath = IOPath.Combine(dir, fileName);

            var ok = await Task.Run(() => eng.CaptureScreenshotToFile(outPath, includeSubtitles: false));
            if (_disposed) return;
            if (!ok || !File.Exists(outPath))
            {
                ShowHud("截图失败，请等待画面加载完成", "\uE783");
                return;
            }
            try
            {
                var sf = await Windows.Storage.StorageFile.GetFileFromPathAsync(outPath);
                var dp = new DataPackage();
                dp.SetStorageItems(new[] { sf });
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(sf));
                Clipboard.SetContent(dp);
                ShowHud($"已保存并复制截图：{fileName}", "\uE722");
            }
            catch
            {
                ShowHud($"截图已保存至 图片/BiliTouch/{fileName}", "\uE722");
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowHud($"截图失败：{ex.Message}", "\uE783");
        }
    }
}
