using System;
using System.IO;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.AppWindows;

public sealed partial class PlayerWindow : Window
{
    private WinUiPrecisionTouchpadInput? _precisionTouchpad;
    private WinUiMiddleClickAutoscroll? _middleClickAutoscroll;
    private bool _isFullscreen;
    private bool _isPip;
    private bool _isPinnedTop;
    private bool _isClosingSeamless;
    private bool _allowRealClose;
    private bool _isReusableHidden = true;

    internal bool IsActiveForSignals { get; private set; }
    public bool IsClosingSeamless => _isClosingSeamless;
    public bool IsReusableHidden => _isReusableHidden;

    internal void HidePlayer()
    {
        WindowChromeHelper.SetCloaked(this, true);
        AppWindow.Hide();
        AppWindow.IsShownInSwitchers = false;
    }

    // 回退起步时只撤下画面和任务栏入口。系统隐藏 HWND 可能同步等待一帧，
    // 放到合成动画落地后执行。重新激活过的窗口不能被上次收起回调隐藏。
    internal Action? BeginParkTransition()
    {
        MainWindow.MarkMotion("hide");
        if (!WindowChromeHelper.SetCloaked(this, true))
        {
            HidePlayer();
            return null;
        }
        AppWindow.IsShownInSwitchers = false;
        int session = _windowSessionGen;
        return () =>
        {
            if (session != _windowSessionGen || _allowRealClose || !Player.IsIslandParked) return;
            MainWindow.MarkMotion("park");
            AppWindow.Hide();
        };
    }

    public void ForceCloseImmediately()
    {
        _allowRealClose = true;
        _isClosingSeamless = false;
        try { AppWindow.IsShownInSwitchers = false; } catch { }
        try { Close(); } catch { }
    }

    public PlayerWindow()
    {
        InitializeComponent();
        // A prewarmed or audio-only player has no user-facing window yet.
        AppWindow.IsShownInSwitchers = false;

        // 1:1 自定义无边框窗口 + 物理像素 DPI 自适应 + 禁用系统中心缩放动画以配合「一镜到底」
        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        WindowChromeHelper.SetTransitionsDisabled(this, true);
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 1280, 760);
        WindowChromeHelper.SetMinDipSize(this, 840, 600);
        Player.AttachWindowChrome(this);
        Player.WindowButtons.CloseOverride = RequestSeamlessClose;
        WinUiThemeManager.RegisterWindow(this);
        WinUiScale.ScaleChanged += OnUiScaleChanged;

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            AppWindow.Closing += (_, args) =>
            {
                if (_allowRealClose || _isPip) return;
                if (RequestSeamlessClose())
                {
                    args.Cancel = true;
                }
            };
            AppWindow.Changed += (_, args) =>
            {
                if (args.DidPresenterChange && _isPip && AppWindow.Presenter?.Kind != AppWindowPresenterKind.CompactOverlay)
                {
                    _isPip = false;
                    if (AppWindow.Presenter is OverlappedPresenter opRestored)
                        opRestored.IsAlwaysOnTop = _isPinnedTop;
                    Player.SetPipUi(false);
                    UpdateDragRects();
                }
                if (args.DidPositionChange || args.DidSizeChange)
                    Player.RefreshDisplayMetrics();
            };
        }

        // 挂载精密触控板原生 PT_TOUCHPAD 通道 + 横向滚轮兜底 + 鼠标侧键退出全屏/关闭 + 老式触控板/滚轮平滑限速 + 中键自动滚屏
        _precisionTouchpad = new WinUiPrecisionTouchpadInput(
            this,
            pt => Player.ResolvePrecisionTouchpadTarget(this, pt),
            (delta, pt) => Player.HandleLegacyHorizontalWheel(this, delta, pt),
            OnXButtonDown,
            (delta, pt) => WinUiWheelScroll.TryHandleWindowWheel(this, delta, pt));
        _precisionTouchpad.PointerUp+=Player.QueueHomeRelease;
        _middleClickAutoscroll = WinUiMiddleClickAutoscroll.Install(RootHost);

        RootHost.PreviewKeyDown += (_, e) =>
        {
            (WinUiSeamlessTransition.MainWindow as MainWindow)?.CancelByKey(e);
            if (!e.Handled) Player.HandleWindowPreviewKeyDown(e);
        };
        RootHost.PreviewKeyUp += (_, e) => Player.HandleWindowPreviewKeyUp(e);
        RootHost.Loaded += (_, _) =>
        {
            RootHost.XamlRoot.Changed += (root, _) =>
            {
                if (_captionDpi != root.RasterizationScale) UpdateDragRects();
            };
            UpdateDragRects();
            _precisionTouchpad?.RefreshChildHooks();
            Player.Focus(FocusState.Programmatic);
        };
        RootHost.SizeChanged += (_, _) => UpdateDragRects();
        Player.NavigationElement.SizeChanged += (_, _) => UpdateDragRects();
        Player.TopActionsElement.SizeChanged += (_, _) => UpdateDragRects();
        Player.PipActions.SizeChanged += (_,_)=>UpdateDragRects();
        Player.IslandBar.SizeChanged += (_,_)=>UpdateDragRects();
        Activated += (_, args) =>
        {
            _precisionTouchpad?.RefreshChildHooks();
            IsActiveForSignals = args.WindowActivationState != WindowActivationState.Deactivated;
            App.MainWindow?.SyncBrandDomains();
            if (IsActiveForSignals)
                Player.Focus(FocusState.Programmatic);
            else Player.CancelHomePull();
        };

        Player.WindowCloseRequested += () => RequestSeamlessClose();
        Player.FullscreenToggleRequested += OnFullscreenToggle;
        Player.PipToggleRequested += OnPipToggle;
        Player.PinTopToggleRequested += OnPinTopToggle;
        WinUiThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            ++_windowSessionGen;
            CancelPendingPreRender();
            WinUiThemeManager.ThemeChanged -= OnThemeChanged;
            WinUiScale.ScaleChanged -= OnUiScaleChanged;
            _middleClickAutoscroll?.Dispose();
            _middleClickAutoscroll = null;
            _precisionTouchpad?.Dispose();
            _precisionTouchpad = null;
            Player.DisposeInBackground();
        };
    }

    /// <summary>
    /// 统一拦截全部关闭路径（右上角 × 按钮 / Alt+F4 / 鼠标侧键）：
    /// 1) 立即静音暂停，避免动画期间漏声；
    /// 2) 在主窗口提交 p=0 精确重合帧并等 DWM 真实落盘 2 帧后，立即通过 DWMWA_CLOAK + Hide 零闪烁隐身播放器；
    /// 3) 主窗口 GPU 合成线程以 120Hz 执行逆向一镜到底收拢回源卡片 + 落位回弹；
    /// 4) 动画结束后调用 Player.ResetForReuse() 热保留窗口（不销毁 HWND / XAML 视觉树），下次打开毫秒级零卡顿！
    /// </summary>
    internal Controls.PlayerView IslandPlayer => Player;
    internal void SetIslandPip(bool value) { if (value != _isPip) OnPipToggle(value); }
    public bool RequestSeamlessClose()
    {
        if (_allowRealClose || _isClosingSeamless) return true;
        if (WinUiSeamlessTransition.MainWindow is MainWindow m && m.KeepLocked(Player)) return true;
        if (_isFullscreen)
        {
            OnFullscreenToggle(false);
        }
        if (_isPip)
        {
            OnPipToggle(false);
        }
        if (AppWindow == null || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            HideAndReuseImmediately();
            return true;
        }

        _isClosingSeamless = true;
        var closeGen = ++_windowSessionGen;
        CancelPendingPreRender();
        Player.PauseForSeamlessClose();

        var started = Player.TriggerReturnMorphToMainWindow(
            onReadyToHideSource: () =>
            {
                if (closeGen != _windowSessionGen) return;
                try
                {
                    (WinUiSeamlessTransition.MainWindow as MainWindow)?.ReturnIslandTiles(this);
                    HidePlayer();
                    _isReusableHidden = true;
                }
                catch { }
            },
            onComplete: () => FinishReusableHide(closeGen));
        if (started)
            return true;

        HideAndReuseImmediately();
        return true;
    }

    private void HideAndReuseImmediately()
    {
        ++_windowSessionGen;
        CancelPendingPreRender();
        _isClosingSeamless = false;
        _isReusableHidden = true;
        try
        {
            HidePlayer();
        }
        catch { }
        Player.ResetForReuse();
    }

    private void FinishReusableHide(int expectedGen)
    {
        void Execute()
        {
            // 若用户在收拢途中已迅速点开新视频（_windowSessionGen 已递进），绝不把新开的播放器窗口隐藏或清空
            if (expectedGen != _windowSessionGen) return;
            _isClosingSeamless = false;
            if (!_isReusableHidden)
            {
                try { HidePlayer(); } catch { }
                _isReusableHidden = true;
            }
            Player.ResetForReuse();
        }

        // 在 UI 线程上直接同步执行，彻底消除 StopReturnMorph(invokeComplete: true) 后被延后一帧反杀新视频的竞态
        if (DispatcherQueue.HasThreadAccess) Execute();
        else DispatcherQueue.TryEnqueue(Execute);
    }

    /// <summary>将热保留窗口几何位置与最大化态精确对齐主窗口，准备一镜到底零跳变入场。</summary>
    public void SyncGeometryToMainWindow(Window mainWindow)
    {
        if (AppWindow == null || mainWindow.AppWindow == null) return;
        var mainMax = mainWindow.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        if (CoreSvc.Settings.PlayerDefaultMaximized || mainMax)
        {
            if (AppWindow.Presenter is OverlappedPresenter op && op.State != OverlappedPresenterState.Maximized)
                op.Maximize();
        }
        else
        {
            if (AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized)
                op.Restore();
            var pos = mainWindow.AppWindow.Position;
            var sz = mainWindow.AppWindow.Size;
            var current = AppWindow.Position;
            var size = AppWindow.Size;
            if (sz.Width >= 840 && sz.Height >= 600 &&
                (pos.X != current.X || pos.Y != current.Y || sz.Width != size.Width || sz.Height != size.Height))
                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(pos.X, pos.Y, sz.Width, sz.Height));
        }
    }

    private int _windowSessionGen;
    private bool _preRenderCommitted;
    private Action? _onPreRenderCommitted;
    private EventHandler<object>? _preRenderWaitHandler;
    private DispatcherTimer? _preRenderFallbackTimer;

    private void CancelPendingPreRender()
    {
        if (_preRenderWaitHandler != null)
        {
            CompositionTarget.Rendering -= _preRenderWaitHandler;
            _preRenderWaitHandler = null;
        }
        if (_preRenderFallbackTimer != null)
        {
            _preRenderFallbackTimer.Stop();
            _preRenderFallbackTimer = null;
        }
        _onPreRenderCommitted = null;
        _preRenderCommitted = false;
    }

    /// <summary>
    /// 零闪屏 DWMWA_CLOAK 后台预渲染：
    /// 先隐身并 ShowNoActivate，再在隐身状态下完成最大化/位置对齐与布局测量，最后提交 2 帧原生 GPU 画面；
    /// 彻底消灭解除隐身后再 Maximize()/MoveAndResize() 引发的二次整窗重排与跳动！
    /// </summary>
    public void BeginCloakedPreRenderBehind(Window mainWindow, Action? onCommitted = null)
    {
        var gen = ++_windowSessionGen;
        CancelPendingPreRender();
        _isClosingSeamless = false;
        _preRenderCommitted = false;
        _onPreRenderCommitted = onCommitted;

        var cloaked = WindowChromeHelper.SetCloaked(this, true);
        MainWindow.MarkMotion("show");
        // 仅在 DWM 确认隐身时合并显示与预置层级，普通启动和不支持隐身的桌面仍走原路径。
        bool staged = cloaked && Player.IsIslandParked && WindowChromeHelper.TryShowCloakedAtTop(this);
        if (!staged) WindowChromeHelper.ShowNoActivate(this);
        MainWindow.MarkMotion("sync");
        SyncGeometryToMainWindow(mainWindow);
        if (!staged) WindowChromeHelper.PlaceBehindWindow(this, mainWindow);
        _isReusableHidden = false;
        RootHost.UpdateLayout();
        MainWindow.MarkMotion("layout");
        Player.RefreshLayoutAfterPreRenderGeometry();

        MainWindow.MarkMotion("prepared");
        var ticks = 0;
        var done = false;

        void CompleteCommit()
        {
            if (done || gen != _windowSessionGen) return;
            done = true;
            if (_preRenderWaitHandler != null)
            {
                CompositionTarget.Rendering -= _preRenderWaitHandler;
                _preRenderWaitHandler = null;
            }
            if (_preRenderFallbackTimer != null)
            {
                _preRenderFallbackTimer.Stop();
                _preRenderFallbackTimer = null;
            }
            _preRenderCommitted = true;
            var cb = _onPreRenderCommitted;
            _onPreRenderCommitted = null;
            cb?.Invoke();
        }

        _preRenderWaitHandler = (_, _) =>
        {
            ticks++;
            if (ticks == 2) DispatcherQueue.TryEnqueue(CompleteCommit);
        };
        CompositionTarget.Rendering += _preRenderWaitHandler;

        _preRenderFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _preRenderFallbackTimer.Tick += (_, _) => CompleteCommit();
        _preRenderFallbackTimer.Start();
    }

    public void RunWhenPreRenderCommitted(Action action)
    {
        if (_preRenderCommitted) action();
        else _onPreRenderCommitted += action;
    }

    /// <summary>在仍处于 DWMWA_CLOAK 隐身期间提前应用刚抵达的稿件元数据与精确宽高（如竖屏三列布局），避免揭幕后再二次重排。</summary>
    public void ApplyPreloadedDetailWhileCloaked(VideoDetail detail)
    {
        if (detail == null) return;
        Title = string.IsNullOrWhiteSpace(detail.Title) ? Title : $"{detail.Title} - BiliTouch";
        Player.ApplyPreloadedDetailWhileCloaked(detail);
        RootHost.UpdateLayout();
    }

    /// <summary>单帧原子解除 DWMWA_CLOAK 隐身并置顶（零表面重建、零白黑闪屏、零二次 Maximize 重排）。</summary>
    public void RevealAtomicallyAfterPreRender(bool animateSide = true)
    {
        _isReusableHidden = false;
        MainWindow.MarkMotion("switchers");
        AppWindow.IsShownInSwitchers = true;
        MainWindow.MarkMotion("raise");
        WindowChromeHelper.PlaceAtTopNoActivate(this);
        MainWindow.MarkMotion("uncloak");
        WindowChromeHelper.SetCloaked(this, false);
        if (animateSide) Player.PlaySeamlessRevealSideGlide();
        MainWindow.MarkMotion("front");
        WindowChromeHelper.BringToFrontAtomic(this);
        MainWindow.MarkMotion("activate");
        Activate();
        Player.Focus(FocusState.Programmatic);
    }

    private void OnUiScaleChanged(double factor) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            RootHost.UpdateLayout();
            UpdateDragRects();
            Player.RefreshScaleMetrics();
        });

    private bool OnXButtonDown(int button)
    {
        if (_isFullscreen)
        {
            OnFullscreenToggle(false);
            return true;
        }
        if (_isPip)
        {
            OnPipToggle(false);
            return true;
        }
        RequestSeamlessClose();
        return true;
    }

    public void RestoreAndActivate()
    {
        ++_windowSessionGen;
        CancelPendingPreRender();
        _isClosingSeamless = false;
        _isReusableHidden = false;
        WindowChromeHelper.SetCloaked(this, false);
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            if (op.State == OverlappedPresenterState.Minimized)
                op.Restore();
            if (CoreSvc.Settings.PlayerDefaultMaximized && op.State != OverlappedPresenterState.Maximized)
                op.Maximize();
        }
        MainWindow.MarkMotion("switchers");
        AppWindow.IsShownInSwitchers = true;
        AppWindow.Show();
        MainWindow.MarkMotion("activate");
        Activate();
        Player.Focus(FocusState.Programmatic);
    }

    public void PrepareSeamlessHandoffCover(ImageSource? coverImage, string? coverUrl, int videoWidth, int videoHeight, string? title = null)
    {
        Player.PrepareSeamlessHandoffCover(coverImage, coverUrl, videoWidth, videoHeight);
        Player.PrepareSeamlessRevealEntrance(title);
    }

    private void OnThemeChanged() => WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);

    private double _captionDpi;

    internal void UpdateDragRects()
    {
        _captionDpi = WindowChromeHelper.GetDpiScale(this);
        if (_isFullscreen || _isPip)
        {
            WindowChromeHelper.UpdateCaptionDragRectangles(this, RootHost, _isFullscreen ? 0 : 44, Player.PipActions);
            return;
        }
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootHost, Controls.PlayerView.CaptionHeightDip,
            Player.NavigationElement, Player.TopActionsElement, Player.HomeAction,
            Player.LeftSlot.Children.Count > 0 ? Player.LeftSlot : null,
            Player.RightSlot.Children.Count > 0 ? Player.RightSlot : null);
    }

    public Task PlayBvidAsync(
        string bvid,
        string? title = null,
        long cid = 0,
        long epId = 0,
        Task<(bool ok, string? err, VideoDetail? data)>? preloadedDetail = null,
        bool skipInternalMorph = false, BiliTouch.Models.MessageNotification? notice = null, Controls.PlayerView.InitialStream? initial = null, WatchLaterQueue? queue = null)
    {
        Title = string.IsNullOrWhiteSpace(title) ? $"BiliTouch · {bvid}" : $"{title} - BiliTouch";
        return Player.PlayBvidAsync(bvid, title, cid, epId, preloadedDetail, skipInternalMorph, notice, initial, queue);
    }

    public Task PlayLocalFileAsync(string path, string? title = null)
    {
        Title = $"{title ?? Path.GetFileName(path)} - BiliTouch";
        return Player.PlayLocalFileAsync(path, title);
    }

    public Task PlayOfflineEntryAsync(OfflineEntry entry)
    {
        Title = $"{entry.Title} - BiliTouch";
        return Player.PlayOfflineEntryAsync(entry);
    }

    private void OnFullscreenToggle(bool fullscreen)
    {
        if (AppWindow == null) return;
        if (fullscreen && _isPip)
        {
            _isPip = false;
            Player.SetPipUi(false);
        }
        _isFullscreen = fullscreen;
        AppWindow.SetPresenter(fullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        if (!fullscreen && AppWindow.Presenter is OverlappedPresenter op)
            op.IsAlwaysOnTop = _isPinnedTop;
        Player.SetFullscreenUi(fullscreen);
        UpdateDragRects();
    }

    private void OnPipToggle(bool pip)
    {
        if (AppWindow == null) return;
        if (pip && _isFullscreen)
        {
            _isFullscreen = false;
            Player.SetFullscreenUi(false);
        }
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
        Player.SetPipUi(pip);
        UpdateDragRects();
    }

    private void OnPinTopToggle(bool pinned)
    {
        _isPinnedTop = pinned;
        if (AppWindow?.Presenter is OverlappedPresenter op)
            op.IsAlwaysOnTop = pinned;
    }
}
