using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Utils;
using BiliTouch.Services;
using BiliTouch.WinUI.AppWindows;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Pages;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow : Window
{
    private const double DesktopMinWidth = 840;
    private const double TabletPortraitMinWidth = 480;
    private const double WindowMinHeight = 660;
    private const double CaptionHeightDip = 56;

    private readonly HomePage _homePage = new();
    private FollowPage? _followPage;
    private MinePage? _minePage;
    private SettingsPage? _settingsPage;
    private MessagesPage? _messagesPage;
    private SearchPage? _searchPage;

    private readonly Stack<(string Title, UIElement Content)> _embeddedStack = new();
    private PlayerView? _embeddedPlayer;
    private PlayerWindow? _playerWindow;
    private DispatcherTimer? _toastTimer;
    private int _activeNav; // 0=首页, 1=动态, 2=我的, 3=设置, 4=消息(顶层页), 5=搜索(顶层页)
    private int _prevNavBeforeSearch;
    private WinUiWidthClass _widthClass = WinUiWidthClass.Medium;
    private WinUiLayoutPosture _posture = WinUiLayoutPosture.Desktop;
    private bool _partitionsBuilt;
    private WinUiEdgeBackGesture? _embeddedEdgeBack;
    private WinUiEdgeBackGesture? _playerEdgeBack;

    // 窗口级轻量原生输入钩子（WM_MOUSEHWHEEL 直通单一状态机 + 鼠标侧键返回 + 浏览器同款中键自动滚动）
    private WinUiPrecisionTouchpadInput? _precisionTouchpad;
    private WinUiMiddleClickAutoscroll? _middleClickAutoscroll;
    private readonly RectangleGeometry _mainContentClip = new();

    public MainWindow()
    {
        InitializeComponent();

        // 1:1 自定义无边框壳层：隐藏系统标题栏/三键，采用自绘 WindowButtons，复用页面标题行的空白区域
        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        var minWidth = CoreSvc.Settings.TabletMode == TabletMode.Off ? DesktopMinWidth : TabletPortraitMinWidth;
#if WINDOWS
        MainWindowPlacement.Initialize(this, minWidth, WindowMinHeight);
#else
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 1280, 800);
#endif
        WindowButtons.AttachWindow(this);
        WinUiSeamlessTransition.RegisterMainWindow(this);
        InitIslands();
        InitBrandMotion();
        RefreshLibraryPins();
        WinUiThemeManager.RegisterWindow(this);
        WinUiScale.Register(UiScaleHost);
        WinUiScale.ScaleChanged += OnUiScaleChanged;

        if (AppWindow != null)
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
            if (!App.IsAutomatedMode)
            {
                WindowButtons.CloseOverride = TryMinimizeToTrayOnClose;
                WinUiTrayService.Instance.Attach(this, () => !WinUiTrayService.Instance.IsExiting && CoreSvc.Settings.CloseToTray);
                AppWindow.Closing += (_, args) =>
                {
                    if (TryMinimizeToTrayOnClose())
                        args.Cancel = true;
                };
            }
        }

        // 注入 B 站官方矢量 SVG 路径（动态风车 + 消息信封）
        RailDynamicPath.Data = BiliIcons.ParseGeometry(BiliIcons.DynamicPath);
        BotDynamicPath.Data = BiliIcons.ParseGeometry(BiliIcons.DynamicPath);
        SidebarMessagePath.Data = BiliIcons.ParseGeometry(BiliIcons.MessagePath);
        TabletMessagePath.Data = BiliIcons.ParseGeometry(BiliIcons.MessagePath);

        WireAppShellHandlers();

        _homePage.PartitionToggleRequested += TogglePartitionPanel;
        _homePage.WatchLaterRequested += OpenTrayLater;
        WinUiThemeManager.ThemeChanged += UpdateThemeVisuals;
        WinUiThemeManager.SkinChanged += UpdateSkinVisuals;
        CoreSvc.Settings.LayoutChanged += OnLayoutSettingsChanged;
        CoreMessageUnreadService.Instance.Changed += () => DispatcherQueue.TryEnqueue(UpdateUnreadBadge);
        CoreSvc.DownloadProgress.Changed += () => DispatcherQueue.TryEnqueue(UpdateDownloadBanner);

        NavRailHost.SizeChanged += (_, _) => MoveNavIndicators(animate: false);
        BottomNavGrid.SizeChanged += (_, _) => MoveNavIndicators(animate: false);

        // 左边缘右滑返回手势（内嵌二级页 + 平板内嵌播放器）
        _embeddedEdgeBack = WinUiEdgeBackGesture.Install(EmbeddedHost, RootGrid, () => OnEmbeddedBackClick(this, new RoutedEventArgs()));
        _playerEdgeBack = WinUiEdgeBackGesture.Install(EmbeddedPlayerHost, RootGrid, CloseEmbeddedPlayer);

        // 精密触控板原生 PT_TOUCHPAD 通道 + 横向滚轮兜底 + 鼠标侧键返回 + 老式触控板/滚轮统一平滑限速 + 中键自动滚屏
        _precisionTouchpad = new WinUiPrecisionTouchpadInput(
            this,
            ResolvePrecisionTouchpadTarget,
            OnLegacyHorizontalWheel,
            OnMouseXButtonDown,
            (delta, pt) => WinUiWheelScroll.TryHandleWindowWheel(this, delta, pt));
        _middleClickAutoscroll = WinUiMiddleClickAutoscroll.Install(RootGrid);

        _homePage.SearchInputElement.SizeChanged += (_, _) => ScheduleCaptionUpdate();
        foreach (var host in new UIElement[] { EmbeddedHost, EmbeddedPlayerHost, GuideOverlay, PartitionScrim })
            host.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => ScheduleCaptionUpdate());
        RootGrid.Loaded += (_, _) =>
        {
            RootGrid.XamlRoot.Changed += (root, _) =>
            {
                if (_captionDpi != root.RasterizationScale) ScheduleCaptionUpdate();
            };
            ApplyResponsiveLayout(force: true);
            MoveNavIndicators(animate: false);
            UpdateDragRectangles();
            _precisionTouchpad?.RefreshChildHooks();
            SchedulePlayerPrewarm();
            if (!App.IsAutomatedMode)
                _ = RunStartupPromptsAsync();
        };
        Activated += (_, _) => _precisionTouchpad?.RefreshChildHooks();

        UpdateThemeVisuals();
        UpdateSkinVisuals();
        UpdateUnreadBadge();
        SelectNav(0);

        CoreMessageUnreadService.Instance.Start();
        Closed += (_, _) =>
        {
            WinUiThemeManager.ThemeChanged -= UpdateThemeVisuals;
            WinUiThemeManager.SkinChanged -= UpdateSkinVisuals;
            WinUiScale.ScaleChanged -= OnUiScaleChanged;
            WinUiScale.Unregister(UiScaleHost);
            CoreSvc.Settings.LayoutChanged -= OnLayoutSettingsChanged;
            CoreMessageUnreadService.Instance.Stop();
            _precisionTouchpad?.Dispose();
            _precisionTouchpad = null;
            _middleClickAutoscroll?.Dispose();
            _middleClickAutoscroll = null;
            WinUiTrayService.Instance.Dispose();
            _embeddedPlayer?.Dispose();
            foreach (var t in _islands.ToArray()) t.Window?.ForceCloseImmediately();
            _playerWindow?.ForceCloseImmediately();
            _playerWindow = null;
        };
    }

    internal PlayerWindow? TrayPlayer => _playerWindow is { IsReusableHidden: false, IsClosingSeamless: false } p ? p : null;
    internal void OpenTraySearch() { SelectNav(0); _homePage.FocusIslandSearch(); }
    internal void OpenTrayLater()
    {
        SelectNav(2);
        // 缓存的“我的”页可能在隐藏期间经历了缩放或旋转，先让翻页器更新实际宽度。
        _minePage?.UpdateLayout();
        _minePage?.SelectTab(3, animate: false);
    }

    private bool TryMinimizeToTrayOnClose()
    {
        if (App.IsAutomatedMode || WinUiTrayService.Instance.IsExiting || !CoreSvc.Settings.CloseToTray)
            return false;
        WinUiTrayService.Instance.MinimizeToTray();
        return true;
    }

    private void WireAppShellHandlers()
    {
        AppShell.ShowToastHandler = ShowToast;
        AppShell.OpenVideoItemHandler = item => OpenVideo(item.Bvid, item.Title, 0, 0);
        AppShell.PlayWatchLaterHandler = queue => OpenVideoAsync(queue.Items[0].Bvid, queue.Items[0].Title, 0, 0, queue: queue);
        AppShell.OpenBvidHandler = (bvid, title, cid, epId) => OpenVideo(bvid, title, cid, epId);
        AppShell.OpenLocalVideoHandler = OpenLocalVideo;
        AppShell.OpenOfflineEntryHandler = OpenOfflineVideo;
        AppShell.OpenLiveRoomHandler = (roomId, title) =>
        {
            var win = new LiveRoomWindow(roomId, title);
            win.Activate();
        };
        AppShell.OpenUserSpaceHandler = (mid, name) => PushEmbeddedPage(name ?? $"UID {mid}", new UserSpacePage(mid, name));
        AppShell.OpenUserRelationsHandler = (mid, name, followers) =>
            PushEmbeddedPage(followers ? $"{name} 的粉丝" : $"{name} 的关注", new UserRelationsPage(mid, followers));
        AppShell.OpenSearchHandler = OpenSearchPage;
        AppShell.OpenRegionHandler = (tid, name) => PushEmbeddedPage($"{name} 分区", new RegionPage(tid, name));
        AppShell.OpenBangumiHandler = (sid, epId) => PushEmbeddedPage("番剧详情", new BangumiPage(sid, epId));
        AppShell.OpenDynamicDetailHandler = item => PushEmbeddedPage("动态详情", new DynamicDetailPage(item));
        AppShell.OpenArticleHandler = (id, title) => PushEmbeddedPage(title ?? "专栏阅读", new ArticlePage(id, title));
        AppShell.OpenImagePreviewHandler = (urls, idx) =>
        {
            var win = new ImagePreviewWindow(urls, idx);
            win.Activate();
        };
        AppShell.OpenLoginHandler = () =>
        {
            var win = new LoginWindow();
            win.Activate();
        };
        AppShell.OpenMessagesHandler = OpenMessagesPage;
        AppShell.OpenBrowserHandler = (url, title) =>
        {
            var win = new BrowserWindow(url, title);
            win.Activate();
        };
        AppShell.OpenDynamicPublishHandler = () =>
        {
            var win = new DynamicPublishWindow();
            win.Published += () => _ = _followPage?.ReloadAllAsync();
            win.Activate();
        };
    }

    private void OnRootPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        CancelByKey(e);
        if (e.Handled || RootGrid.XamlRoot == null) return;

        // 1. 平板模式内置播放器打开时，全量转发给播放器隧道快捷键（Space/Enter/ESC/方向键/F/W/M/D/I/L）
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && _embeddedPlayer != null)
        {
            if (_embeddedPlayer.HandleWindowPreviewKeyDown(e))
                return;
        }

        // 若当前存在打开的 Flyout / ContentDialog 弹窗（排除 ToolTip），交给弹窗自身处理
        foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot))
        {
            if (p.Child is ToolTip) continue;
            return;
        }

        var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        var isBackKey = e.Key == Windows.System.VirtualKey.GoBack
            || (alt && e.Key == Windows.System.VirtualKey.Left);

        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (_guideIndex >= 0 && _cancel == null)
            {
                EndGuide();
                e.Handled = true;
                return;
            }
            if (PartitionPanel.Visibility == Visibility.Visible)
            {
                HidePartitionPanel();
                e.Handled = true;
                return;
            }
            if (_activeNav == 0 && _homePage.IsSearchOverlayOpen)
            {
                _homePage.CloseSearchOverlay();
                e.Handled = true;
                return;
            }
            if (_activeNav == 5 && _searchPage != null && _searchPage.IsSearchCardOpen)
            {
                _searchPage.CloseSearchCard();
                e.Handled = true;
                return;
            }
            if (_embeddedStack.Count > 0 && _embeddedStack.Peek().Content is DynamicDetailPage dynDetail && dynDetail.TryCloseInlineImage())
            {
                e.Handled = true;
                return;
            }
            // 输入框聚焦且不是上述搜索浮层时，ESC 先放开输入焦点而不是直接退页面
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or RichEditBox)
            {
                return;
            }
            if (_embeddedStack.Count > 0)
            {
                OnEmbeddedBackClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (_activeNav == 5)
            {
                SelectNav(_prevNavBeforeSearch);
                e.Handled = true;
                return;
            }
        }
        else if (isBackKey)
        {
            if (_embeddedStack.Count > 0)
            {
                OnEmbeddedBackClick(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (_activeNav == 5)
            {
                SelectNav(_prevNavBeforeSearch);
                e.Handled = true;
            }
        }
    }

    private void OnRootPreviewKeyUp(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && _embeddedPlayer != null)
        {
            _embeddedPlayer.HandleWindowPreviewKeyUp(e);
        }
    }

    private bool IsTabletPortrait => _posture == WinUiLayoutPosture.TabletPortrait;

    private DispatcherTimer? _prewarmTimer;
    private bool _resumeEmbeddedPlayerOnEmptyStack;

    private void BringMainWindowToFront()
    {
        try
        {
            if (AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } op)
                op.Restore();
            AppWindow?.Show();
            WindowChromeHelper.BringToFrontAtomic(this);
            Activate();
        }
        catch { }
    }

    private void SuspendEmbeddedPlayerForPageNavigation()
    {
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && _embeddedPlayer != null)
        {
            try { _embeddedPlayer.PauseForSeamlessClose(); } catch { }
            EmbeddedPlayerHost.Visibility = Visibility.Collapsed;
            _resumeEmbeddedPlayerOnEmptyStack = true;
        }
    }

    /// <summary>空闲静默预热桌面独立播放器窗口（绝不显示、绝不抢焦点），彻底消除首次打开视频的 XAML 冷启动卡顿。</summary>
    private void SchedulePlayerPrewarm()
    {
        if (App.IsAutomatedMode || _playerWindow != null || _prewarmTimer != null) return;
        _prewarmTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _prewarmTimer.Tick += (_, _) =>
        {
            if (_prewarmTimer == null) return;
            if (_playerWindow == null && !IsTabletPortrait && RootGrid.IsLoaded &&
                (_homePage.LastScrollTick != 0 && Environment.TickCount64 - _homePage.LastScrollTick < 450 ||
                 WinUiSeamlessTransition.IsEntryMorphRunning || WinUiSeamlessTransition.IsReturnMorphRunning))
            {
                _prewarmTimer.Interval = TimeSpan.FromMilliseconds(550);
                return;
            }
            _prewarmTimer.Stop();
            _prewarmTimer = null;
            if (_playerWindow == null && !IsTabletPortrait && RootGrid.IsLoaded)
            {
                try
                {
                    _playerWindow = new PlayerWindow();
                    var created = _playerWindow;
                    created.Closed += (_, _) => { if (_playerWindow == created) _playerWindow = null; };
                    WindowChromeHelper.SetCloaked(_playerWindow, true);
                }
                catch { }
            }
        };
        _prewarmTimer.Start();
    }

    private PlayerWindow EnsureDesktopPlayerWindow(bool activate = true)
    {
        if (_playerWindow != null && _playerWindow.IsClosingSeamless)
        {
            WinUiSeamlessTransition.StopReturnMorph(invokeComplete: true);
        }
        if (_playerWindow == null)
        {
            _playerWindow = new PlayerWindow();
            var created = _playerWindow;
            created.Closed += (_, _) => { if (_playerWindow == created) _playerWindow = null; };
        }
        if (_playerWindow.IsReusableHidden)
        {
            _playerWindow.SyncGeometryToMainWindow(this);
        }
        if (activate) _playerWindow.RestoreAndActivate();
        RenderTop(_playerWindow.IslandPlayer);
        return _playerWindow;
    }

    private int _openVideoGen;

    internal async Task OpenNotificationAsync(MessageNotification item)
    {
        try
        {
            if (item.ReplyId > 0)
            {
                var dynamicId = UrlParser.ExtractOpusId(item.Url) ?? UrlParser.ExtractDynamicId(item.Url);
                if (!string.IsNullOrEmpty(dynamicId))
                {
                    PushEmbeddedPage("动态详情", new DynamicDetailPage(new DynamicItem
                        { Id = dynamicId, DetailUrl = item.Url }, item));
                    return;
                }
                var bvid = UrlParser.ExtractBvid(item.Url);
                if (string.IsNullOrEmpty(bvid) && UrlParser.ExtractAvid(item.Url) is long aid && aid > 0)
                {
                    var resolved = await CoreSvc.Api.ResolveAidToBvidAsync(aid);
                    if (resolved.ok) bvid = resolved.bvid;
                }
                if (!string.IsNullOrEmpty(bvid))
                {
                    OpenVideo(bvid, item.TargetTitle, 0, 0, item);
                    return;
                }
            }
            await BiliLinkRouter.TryOpenAsync(item.Url, item.TargetTitle, fallbackBrowser: true);
        }
        catch (Exception ex) { CoreHost.ReportError(ex); ShowToast("暂时无法打开这条消息"); }
    }

    private void OpenVideo(string bvid, string? title, long cid, long epId, MessageNotification? notice = null) =>
        _ = OpenVideoAsync(bvid, title, cid, epId, notice);

    private async Task OpenVideoAsync(string bvid, string? title, long cid, long epId,
        MessageNotification? notice = null, WatchLaterQueue? queue = null)
    {
        var openGen = ++_openVideoGen;
        var accountVersion = CoreSvc.Session.AccountVersion;
        // Keep all three tasks if the new video cannot even resolve its metadata.
        var checkedDetail = _islands.Count == 3 && !_islands.Exists(t => t.Key == bvid) &&
            IslandPolicy.Victim(_islands) != null ? CoreSvc.Api.GetVideoAsync(bvid) : null;
        if (checkedDetail != null)
        {
            try
            {
                var resolved = await checkedDetail;
                if (openGen != _openVideoGen || (queue != null && accountVersion != CoreSvc.Session.AccountVersion)) return;
                if (!resolved.ok || resolved.data == null)
                {
                    if (queue?.AfterUnavailable(bvid, 1, resolved.err) is { } next)
                        await OpenVideoAsync(next.Bvid, next.Title, 0, 0, queue: queue);
                    else ShowToast(resolved.err ?? "无法打开视频");
                    return;
                }
            }
            catch (Exception ex) { CoreHost.ReportError(ex); ShowToast("加载失败，已保留原任务"); return; }
        }
        var parked = notice == null && queue == null ? null : _islands.Find(t => t.Key == bvid)?.Window;
        if (!IsTabletPortrait && !Reserve(bvid))
        {
            if (parked != null && notice != null) await parked.IslandPlayer.FocusNotificationAsync(notice);
            if (parked != null && parked == _playerWindow && queue != null)
                await parked.PlayBvidAsync(bvid, title, queue: queue);
            return;
        }
        var pending = queue == null ? WinUiSeamlessTransition.PeekPending(bvid) : null;
        PlayerView.InitialStream? initial = null;
        bool handedOff = false;
        void PrepareStream(Task<(bool ok, string? err, VideoDetail? data)> detail)
        {
            initial = new PlayerView.InitialStream();
            _ = initial.PrepareAsync(detail, bvid, cid, epId, () => !handedOff && openGen == _openVideoGen);
        }

        if (IsTabletPortrait)
        {
            if (pending != null && RootGrid.ActualWidth > 64 && RootGrid.ActualHeight > 64 &&
                WinUiSeamlessTransition.TryConsume(bvid, this, RootGrid, out var tabAnchor, out _))
            {
                var detailTask = checkedDetail ?? CoreSvc.Api.GetVideoAsync(bvid);
                PrepareStream(detailTask);
                var shellDip = new Windows.Foundation.Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight);
                var stageDip = WinUiSeamlessTransition.ComputeTargetVideoStageDip(
                    RootGrid.ActualWidth, RootGrid.ActualHeight, isTabletPortrait: true,
                    tabAnchor.VideoWidth, tabAnchor.VideoHeight, tabAnchor.CoverImage);

                var startedTablet = WinUiSeamlessTransition.PlayEntryMorph(
                    this,
                    RootGrid,
                    tabAnchor,
                    shellDip,
                    stageDip,
                    targetStageRadius: 0.0,
                    videoTitle: title,
                    isTabletPortrait: true,
                    onBatchStarted: () =>
                    {
                        var p = EnsureEmbeddedPlayer();
                        p.PrepareSeamlessHandoffCover(tabAnchor.CoverImage, tabAnchor.CoverUrl, tabAnchor.VideoWidth, tabAnchor.VideoHeight);
                        p.PrepareSeamlessRevealEntrance(title);
                    },
                    onSettled: dismissOverlay =>
                    {
                        var p = EnsureEmbeddedPlayer();
                        EmbeddedPlayerHost.Visibility = Visibility.Visible;
                        p.PlaySeamlessRevealSideGlide();
                        handedOff = true;
                        _ = p.PlayBvidAsync(bvid, title, cid, epId, detailTask, skipInternalMorph: true, notice: notice, initial: initial);
                        DismissAfterTwoFrames(dismissOverlay);
                    });
                if (startedTablet) return;
                checkedDetail = detailTask;
            }

            var pDirect = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            handedOff = true;
            await pDirect.PlayBvidAsync(bvid, title, cid, epId, checkedDetail, notice: notice, initial: initial, queue: queue);
            return;
        }

        // 桌面打开独立播放器（支持热复用 + 竖屏零反弹单发入场）：
        // 1) 若开启竖屏视频优化且卡片未带视频宽高，最多非阻塞等待 95ms 让稿件元数据先行返回，
        //    确保竖屏视频第 0 帧即直奔左侧 9:16 竖屏列，彻底杜绝横竖屏来回重排；
        // 2) 主窗 120Hz GPU DirectComposition 连续壳体+封面一镜到底展开；
        // 3) 已预热/热复用的 PlayerWindow 在背后以 DWMWA_CLOAK 隐身对齐几何、提前绑定元数据与最终布局；
        // 4) 动画到达 100% 时单帧解除隐身，次 2 帧确认上屏后卸载主窗覆层，零闪屏、零二次重排！
        if (_playerWindow != null && _playerWindow.IsClosingSeamless)
        {
            WinUiSeamlessTransition.StopReturnMorph(invokeComplete: true);
        }
        var canUseEntryMorph = _playerWindow == null || _playerWindow.IsReusableHidden;
        if (pending != null && canUseEntryMorph && AppWindow != null &&
            RootGrid.ActualWidth > 64 && RootGrid.ActualHeight > 64 &&
            WinUiSeamlessTransition.TryConsume(bvid, this, RootGrid, out var deskAnchor, out _))
        {
            var detailTask = checkedDetail ?? CoreSvc.Api.GetVideoAsync(bvid);
            checkedDetail = detailTask;
            PrepareStream(detailTask);

            // 若开启竖屏优化且卡片未自带视频尺寸，最多等待 95ms（B 站 view 接口常规 40-80ms 即回包），
            // 让竖屏视频首帧直接锁定三列竖屏布局，零中途变轨、零横竖屏跳变！
            if (CoreSvc.Settings.PortraitVideoOptimization && (deskAnchor.VideoWidth <= 0 || deskAnchor.VideoHeight <= 0))
            {
                try { await Task.WhenAny(detailTask, Task.Delay(95)); } catch { }
                if (_openVideoGen != openGen) return;
            }

            VideoDetail? preResolvedDetail = null;
            if (detailTask.IsCompletedSuccessfully && detailTask.Result.ok && detailTask.Result.data != null)
                preResolvedDetail = detailTask.Result.data;

            var initVw = preResolvedDetail is { VideoWidth: > 0, VideoHeight: > 0 } ? preResolvedDetail.VideoWidth : deskAnchor.VideoWidth;
            var initVh = preResolvedDetail is { VideoWidth: > 0, VideoHeight: > 0 } ? preResolvedDetail.VideoHeight : deskAnchor.VideoHeight;

            var dpi = Math.Max(0.25, WindowChromeHelper.GetDpiScale(this));
            var mainMaximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

            Windows.Foundation.Rect targetWinScreenPx;
            if (CoreSvc.Settings.PlayerDefaultMaximized || mainMaximized)
            {
                var wa = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                targetWinScreenPx = new Windows.Foundation.Rect(wa.X, wa.Y, wa.Width, wa.Height);
            }
            else if (WinUiSeamlessTransition.TryGetScreenPixelRect(this, UiScaleHost, out var clientScreenPx))
            {
                targetWinScreenPx = clientScreenPx;
            }
            else
            {
                targetWinScreenPx = new Windows.Foundation.Rect(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            }

            Windows.Foundation.Rect ComputeProjectedStageDip(int vw, int vh)
            {
                var winDipW = targetWinScreenPx.Width / dpi;
                var winDipH = targetWinScreenPx.Height / dpi;
                var stageWinDip = WinUiSeamlessTransition.ComputeTargetVideoStageDip(
                    winDipW, winDipH, isTabletPortrait: false, vw, vh, deskAnchor.CoverImage);
                var stageScreenPx = new Windows.Foundation.Rect(
                    targetWinScreenPx.X + stageWinDip.X * dpi,
                    targetWinScreenPx.Y + stageWinDip.Y * dpi,
                    stageWinDip.Width * dpi,
                    stageWinDip.Height * dpi);
                return WinUiSeamlessTransition.TryProjectToLocalDip(stageScreenPx, this, RootGrid, out var localStage)
                    ? localStage
                    : new Windows.Foundation.Rect(0, 44 / WinUiScale.Factor, Math.Max(320, RootGrid.ActualWidth - 400 / WinUiScale.Factor), Math.Max(200, RootGrid.ActualHeight - 44 / WinUiScale.Factor));
            }

            if (!WinUiSeamlessTransition.TryProjectToLocalDip(targetWinScreenPx, this, RootGrid, out var targetShellDip))
                targetShellDip = new Windows.Foundation.Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight);

            var initialStageDip = ComputeProjectedStageDip(initVw, initVh);

            PlayerWindow? preRenderedWin = null;
            var revealed = false;

            // 若元数据在 95ms 之后、动画落位之前才抵达：同时平滑重定向主窗动画并在后台隐身态直接切换 PlayerWindow 布局与元数据！
            if (preResolvedDetail == null)
            {
                _ = detailTask.ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || !t.Result.ok || t.Result.data == null) return;
                    var d = t.Result.data;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_openVideoGen != openGen) return;
                        if (d.VideoWidth > 0 && d.VideoHeight > 0 && WinUiSeamlessTransition.IsEntryMorphRunning)
                            WinUiSeamlessTransition.RetargetEntryMorph(ComputeProjectedStageDip(d.VideoWidth, d.VideoHeight));
                        if (!revealed && preRenderedWin != null)
                            preRenderedWin.ApplyPreloadedDetailWhileCloaked(d);
                    });
                }, TaskScheduler.Default);
            }

            var started = WinUiSeamlessTransition.PlayEntryMorph(
                this,
                RootGrid,
                deskAnchor,
                targetShellDip,
                initialStageDip,
                targetStageRadius: 0.0,
                videoTitle: preResolvedDetail?.Title ?? title,
                isTabletPortrait: false,
                onBatchStarted: () =>
                {
                    preRenderedWin = EnsureDesktopPlayerWindow(activate: false);
                    preRenderedWin.PrepareSeamlessHandoffCover(deskAnchor.CoverImage, deskAnchor.CoverUrl, initVw, initVh, preResolvedDetail?.Title ?? title);
                    if (preResolvedDetail != null)
                        preRenderedWin.ApplyPreloadedDetailWhileCloaked(preResolvedDetail);
                    else if (detailTask.IsCompletedSuccessfully && detailTask.Result.ok && detailTask.Result.data != null)
                        preRenderedWin.ApplyPreloadedDetailWhileCloaked(detailTask.Result.data);
                    preRenderedWin.BeginCloakedPreRenderBehind(this, () => Carry(preRenderedWin,true));
                },
                onSettled: dismissOverlay =>
                {
                    void AtomicReveal(PlayerWindow win)
                    {
                        if (!revealed && detailTask.IsCompletedSuccessfully && detailTask.Result.ok && detailTask.Result.data != null)
                            win.ApplyPreloadedDetailWhileCloaked(detailTask.Result.data);
                        revealed = true;
                        win.RevealAtomicallyAfterPreRender();
                        handedOff = true;
                        _ = win.PlayBvidAsync(bvid, title, cid, epId, detailTask, skipInternalMorph: true, notice: notice, initial: initial);
                        DismissAfterTwoFrames(dismissOverlay);
                    }

                    if (preRenderedWin != null)
                    {
                        preRenderedWin.RunWhenPreRenderCommitted(() => AtomicReveal(preRenderedWin));
                    }
                    else
                    {
                        var win = EnsureDesktopPlayerWindow(activate: false);
                        win.PrepareSeamlessHandoffCover(deskAnchor.CoverImage, deskAnchor.CoverUrl, initVw, initVh, preResolvedDetail?.Title ?? title);
                        if (preResolvedDetail != null)
                            win.ApplyPreloadedDetailWhileCloaked(preResolvedDetail);
                        win.BeginCloakedPreRenderBehind(this, () => AtomicReveal(win));
                    }
                });

            if (started) return;
        }

        var directWin = EnsureDesktopPlayerWindow(activate: true);
        handedOff = true;
        await directWin.PlayBvidAsync(bvid, title, cid, epId, checkedDetail, notice: notice, initial: initial, queue: queue);
    }

    private static void DismissAfterTwoFrames(Action dismiss)
    {
        var ticks = 0;
        var done = false;
        EventHandler<object>? onRender = null;
        DispatcherTimer? fallback = null;
        void Finish()
        {
            if (done) return;
            done = true;
            if (onRender != null) CompositionTarget.Rendering -= onRender;
            fallback?.Stop();
            dismiss();
        }
        onRender = (_, _) =>
        {
            if (++ticks == 2) Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(Finish);
        };
        CompositionTarget.Rendering += onRender;
        fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        fallback.Tick += (_, _) => Finish();
        fallback.Start();
    }

    private void OpenLocalVideo(string path, string? title)
    {
        if (!IsTabletPortrait && !Reserve("")) return;
        if (IsTabletPortrait)
        {
            _resumeEmbeddedPlayerOnEmptyStack = false;
            var p = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            _ = p.PlayLocalFileAsync(path, title);
        }
        else
        {
            var win = EnsureDesktopPlayerWindow();
            _ = win.PlayLocalFileAsync(path, title);
        }
    }

    private void OpenOfflineVideo(OfflineEntry entry)
    {
        if (!IsTabletPortrait && !Reserve("")) return;
        if (IsTabletPortrait)
        {
            _resumeEmbeddedPlayerOnEmptyStack = false;
            var p = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            _ = p.PlayOfflineEntryAsync(entry);
        }
        else
        {
            var win = EnsureDesktopPlayerWindow();
            _ = win.PlayOfflineEntryAsync(entry);
        }
    }

    private PlayerView EnsureEmbeddedPlayer()
    {
        _resumeEmbeddedPlayerOnEmptyStack = false;
        if (_embeddedPlayer == null)
        {
            _embeddedPlayer = new PlayerView();
            _embeddedPlayer.SetHostWindow(this);
            _embeddedPlayer.SetEmbeddedMode(true);
            _embeddedPlayer.NavigationElement.SizeChanged += (_, _) => ScheduleCaptionUpdate();
            _embeddedPlayer.TopActionsElement.SizeChanged += (_, _) => ScheduleCaptionUpdate();
            _embeddedPlayer.EmbeddedBackRequested += CloseEmbeddedPlayer;
            _embeddedPlayer.FullscreenToggleRequested += fs =>
            {
                AppWindow?.SetPresenter(fs ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
                _embeddedPlayer.SetFullscreenUi(fs);
                ScheduleCaptionUpdate();
            };
            EmbeddedPlayerContent.Content = _embeddedPlayer;
        }
        return _embeddedPlayer;
    }

    private void CloseEmbeddedPlayer()
    {
        _resumeEmbeddedPlayerOnEmptyStack = false;
        var oldPlayer = _embeddedPlayer;
        _embeddedPlayer = null;
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && oldPlayer != null)
        {
            oldPlayer.PauseForSeamlessClose();
            var started = oldPlayer.TriggerReturnMorphToMainWindow(
                onReadyToHideSource: () =>
                {
                    EmbeddedPlayerHost.Visibility = Visibility.Collapsed;
                    EmbeddedPlayerContent.Content = null;
                },
                onComplete: () => oldPlayer.DisposeInBackground());
            if (!started)
            {
                EmbeddedPlayerHost.Visibility = Visibility.Collapsed;
                EmbeddedPlayerContent.Content = null;
                oldPlayer.DisposeInBackground();
            }
            return;
        }
        EmbeddedPlayerHost.Visibility = Visibility.Collapsed;
        EmbeddedPlayerContent.Content = null;
        oldPlayer?.DisposeInBackground();
    }

    public async Task<PlayerSmokeReport> RunPlayerSmokeProbeAsync(string localVideoPath, string? saveImagePath = null)
    {
        var p = EnsureEmbeddedPlayer();
        EmbeddedPlayerHost.Visibility = Visibility.Visible;
        var report = await p.RunSmokeProbeAsync(localVideoPath, saveImagePath);
        CloseEmbeddedPlayer();
        return report;
    }

    /// <summary>阶段 A 自动化视觉对照截帧（按精确逻辑 DIP 尺寸缩放，与原版 WPF 9 张参考图逐一对应）。</summary>
    public async Task RunStageAAuditAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
#if WINDOWS
        if (Environment.GetEnvironmentVariable("BILITOUCH_END_PINCH_AUDIT") is { Length: > 0 } pinchClip)
        {
            if (Environment.GetEnvironmentVariable("BILITOUCH_ZOOM_AUDIT") == "portrait")
            {
                CoreSvc.Settings.SetTabletMode(TabletMode.Always);
                WindowChromeHelper.SetMinDipSize(this, TabletPortraitMinWidth, WindowMinHeight);
                WindowChromeHelper.ResizeClientDip(this, 480, 860);
                await Task.Delay(400);
                ApplyResponsiveLayout(force: true);
            }
            var player = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            await Task.Delay(400);
            await player.AuditEndPinchAsync(pinchClip, outDir, () => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_HOME_LATER_AUDIT") == "1")
        {
            // 在隔离资料目录内验证两个入口、实际布局和窄窗口下的控件命中。
            void Check(bool ok, string label)
            {
                File.AppendAllText(Path.Combine(outDir, "home-later.txt"), $"{label}: {ok}\n");
                if (!ok) throw new InvalidOperationException(label);
            }
            bool IsLaterPage() => _activeNav == 2 && _minePage?.FindName("TabLater") is RadioButton { IsChecked: true }
                && _minePage.FindName("PlayAllLaterButton") is Button { IsLoaded: true } play
                && Bounds(play).Left >= 0 && Bounds(play).Right <= RootGrid.ActualWidth + 1;
            var later = (Button)_homePage.FindName("HomeWatchLaterButton");
            Check(later.Content is PathIcon { Data: not null }, "watch later play-arrow icon");
            var partition = _homePage.PartitionButtonElement;
            var refresh = (Button)_homePage.FindName("HomeRefreshButton");
            Windows.Foundation.Rect Bounds(FrameworkElement element) =>
                element.TransformToVisual(RootGrid).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            foreach (var (width, height) in new[] { (1280, 800), (840, 680), (480, 860) })
            {
                if (width == 480)
                {
                    CoreSvc.Settings.SetTabletMode(TabletMode.Always);
                    WindowChromeHelper.SetMinDipSize(this, TabletPortraitMinWidth, WindowMinHeight);
                }
                SelectNav(0);
                await ResizeDipAndCapture(width, height, $"home-{width}.png");
                var box = Bounds(later);
                Check(Math.Abs(RootGrid.ActualWidth - width) < 3, $"width {width} ({RootGrid.ActualWidth})");
                Check(box.Width >= 44 && box.Height >= 44 && box.Right + 7 <= Bounds(partition).Left
                    && Bounds(partition).Right + 7 <= Bounds(refresh).Left, "button sizes and spacing");
                Check(Bounds(_homePage.SearchInputElement).Right <= box.Left
                    && Bounds((FrameworkElement)_homePage.FindName("HomeTabs")).Right <= box.Left, "search and tabs clear");
                foreach (var y in new[] { box.Top + 3, box.Bottom - 3 })
                    Check(VisualTreeHelper.FindElementsInHostCoordinates(new Windows.Foundation.Point(box.Left + 22, y),
                        RootGrid, false).Contains(later), $"hit test y={y}");
                var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(later);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                    Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                await Task.Delay(900);
                await WinUiVisualAudit.CaptureElementPngAsync(UiScaleHost, Path.Combine(outDir, $"later-{width}.png"));
                Check(IsLaterPage(), "home shortcut");
                var mine = _minePage!;
                mine.SelectTab(0);
                await Task.Delay(450);
                SelectNav(0);
                await Task.Delay(120);
                OnNavClick(IsTabletPortrait ? BotMine : NavMine, new RoutedEventArgs());
                await Task.Delay(300);
                ((RadioButton)mine.FindName("TabLater")).IsChecked = true;
                await Task.Delay(850);
                await WinUiVisualAudit.CaptureElementPngAsync(UiScaleHost, Path.Combine(outDir, $"original-{width}.png"));
                Check(IsLaterPage() && ReferenceEquals(mine, _minePage), "original entry, same page");
                mine.SelectTab(0);
                await Task.Delay(450);
            }
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_BACK_AUDIT") is { Length: > 0 } backClip)
        {
            await AuditPlayerHistoryAsync(outDir, backClip);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_PLACEMENT_AUDIT") is { } placementTest)
        {
            await AuditPlacementAsync(outDir, placementTest);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_KEYS_AUDIT") == "1")
        {
            for (int i = 0; i < 100 && Content.XamlRoot == null; i++) await Task.Delay(50);
            var dialog = Pages.PlayerShortcutDialog.Create();
            dialog.XamlRoot = Content.XamlRoot;
            var pending = dialog.ShowAsync();
            await Task.Delay(400);
            dialog.Hide();
            await pending;
            var map = PlayerShortcuts.Defaults();
            var seek = new PlayerChord(Windows.System.VirtualKey.Right);
            var custom = new PlayerChord(Windows.System.VirtualKey.J, Ctrl: true);
            map[seek] = custom;
            PlayerShortcuts.Save(map);
            if (PlayerShortcuts.Load()[seek] != custom || PlayerShortcuts.Resolve(custom) != seek ||
                PlayerShortcuts.Resolve(seek) != default) throw new InvalidOperationException("Shortcut override");
            PlayerShortcuts.Save(PlayerShortcuts.Defaults());
            foreach (var key in map.Keys)
                if (PlayerShortcuts.Resolve(key) != key) throw new InvalidOperationException("Shortcut reset");
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_TRAY_AUDIT") == "1")
        {
            var tray = WinUiTrayService.Instance;
            tray.Attach(this);
            try
            {
                var report = Path.Combine(outDir, "tray.txt");
                void Check(bool ok, string label)
                {
                    File.AppendAllText(report, $"{label} {ok}\n");
                    if (!ok) throw new InvalidOperationException(label);
                }
                Check(tray.Registered, $"Shell icon {tray.IconPixels}px");
                foreach (var dark in new[] { false, true })
                {
                    WinUiThemeManager.SetThemeMode(dark ? AppTheme.Dark : AppTheme.Light);
                    if (dark) tray.MinimizeToTray();
                    await Task.Delay(250);
                    Check(AppWindow.IsVisible != dark, "Owner visibility");
                    if (dark) tray.OpenMenu(710, 700, true);
                    else tray.AuditContextMenu(710, 700);
                    await Task.Delay(480);
                    Check(tray.Menu?.AppWindow.IsVisible == true, "Tray menu visible");
                    var root = (FrameworkElement)tray.Menu!.Content;
                    await WinUiVisualAudit.CaptureElementPngAsync(root, Path.Combine(outDir, dark ? "dark.png" : "light.png"));
                    tray.Menu.Dismiss();
                    Check(!tray.Menu.AppWindow.IsVisible, "Dismiss");
                    Check(AppWindow.IsVisible != dark, "Dismiss preserves owner visibility");
                    tray.RestoreFromTray();
                    Check(AppWindow.IsVisible, "Restore");
                }
            }
            finally { tray.Dispose(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_DM_BENCH") is { Length: > 0 } video && File.Exists(video))
        {
            WindowChromeHelper.ResizeClientDip(this, 1120, 720);
            var player = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            await Task.Delay(550);
            await player.MeasureDanmakuAsync(video, outDir);
            CloseEmbeddedPlayer();
            return;
        }
#endif
        if (Environment.GetEnvironmentVariable("BILITOUCH_ISLAND_PROBE") is { Length: > 0 } clip)
        {
            await ProbeIslands(outDir,clip);
            return;
        }
        async Task ResizeDipAndCapture(double dipW, double dipH, string fileName, int delayMs = 400)
        {
            WindowChromeHelper.ResizeClientDip(this, dipW, dipH);
            await Task.Delay(delayMs);
            ApplyResponsiveLayout(force: true);
            UiScaleHost.UpdateLayout();
            RootGrid.UpdateLayout();
            MoveNavIndicators(animate: false);
            await Task.Delay(150);
            var (pw, ph) = await WinUiVisualAudit.CaptureElementPngAsync(UiScaleHost, Path.Combine(outDir, fileName));
            File.AppendAllText(Path.Combine(outDir, "manifest.txt"),
                $"{fileName}: {pw}x{ph} (DIP={RootGrid.ActualWidth:F0}x{RootGrid.ActualHeight:F0}, uiScale={WinUiScale.Percent}%, dpi={WindowChromeHelper.GetDpiScale(this):F2})\r\n");
        }

        if (Environment.GetEnvironmentVariable("BILITOUCH_BRAND_PROBE") == "1")
        {
            await ProbeBrandAsync(outDir);
            return;
        }

        if (Environment.GetEnvironmentVariable("BILITOUCH_CARD_PROBE") == "1")
        {
            await ProbeVideoCardsAsync(outDir);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_051_PROBE") == "1")
        {
            WelcomeCard.Visibility = Visibility.Visible;
            SetLibraryPin(1, true);
            SetLibraryPin(2, true);
            await ResizeDipAndCapture(1120, 710, "welcome.png", 800);
            WelcomeCard.Visibility = Visibility.Collapsed;
            if (Environment.GetEnvironmentVariable("BILITOUCH_051_POINTER") == "1")
            {
                async Task Observe(string name, FrameworkElement control)
                {
                    var bounds = control.TransformToVisual(UiScaleHost).TransformBounds(new Windows.Foundation.Rect(0,0,control.ActualWidth,control.ActualHeight));
                    var lane = IslandLane.TransformToVisual(UiScaleHost).TransformBounds(new Windows.Foundation.Rect(0,0,IslandLane.ActualWidth,IslandLane.ActualHeight));
                    File.WriteAllText(Path.Combine(outDir, name+".start"), FormattableString.Invariant(
                        $"{(bounds.X+bounds.Width/2)/UiScaleHost.ActualWidth} {(bounds.Y+bounds.Height/2)/UiScaleHost.ActualHeight} {(lane.X+lane.Width/2)/UiScaleHost.ActualWidth} {(lane.Y+lane.Height/2)/UiScaleHost.ActualHeight}"));
                    for (int j=0; j<100 && _islands.Count==0; ++j) await Task.Delay(40);
                    await ResizeDipAndCapture(1120,710,name+".png",350);
                    File.AppendAllText(Path.Combine(outDir,"manifest.txt"), $"{name} = {_islands.FirstOrDefault()?.Key}, drag={_drag?.Key}\n");
                    _cancel?.Invoke();
                    _islands.Clear();
                    RenderIslands();
                }
                await Observe("follow", NavFollow);
                await Observe("search", _homePage.SearchInputElement);
                await ShowGuideAsync();
                await ShowGuideStepAsync(Tour.Length-1);
                await Task.Delay(400);
                await Observe("tutorial", _homePage.SearchInputElement);
                EndGuide();
                return;
            }
            void CheckGuideAlignment()
            {
                var position = _guideTarget!.TransformToVisual(GuideOverlay).TransformPoint(default);
                double x = Canvas.GetLeft(GuideRing), y = Canvas.GetTop(GuideRing);
                double cardY = Canvas.GetTop(GuideCard);
                File.AppendAllText(Path.Combine(outDir, "manifest.txt"),
                    $"step {_guideIndex + 1} target {position.X:F1},{position.Y:F1} mask {x:F1},{y:F1} card {cardY:F1} scroll {_guideScroll?.VerticalOffset:F1}\n");
                if (GuideRing.Visibility != Visibility.Visible ||
                    Math.Abs(position.X - x - 10) > 2 || Math.Abs(position.Y - y - 10) > 2 ||
                    (cardY < y + GuideRing.Height && cardY + GuideCard.ActualHeight > y) ||
                    (_guideScroll != null && position.Y + 1 < _settingsPage!.GuideViewport.TransformToVisual(
                        GuideOverlay).TransformPoint(default).Y))
                    throw new InvalidOperationException($"Spotlight misplaced at step {_guideIndex + 1}");
            }
            await ShowGuideAsync();
            for (int i = 0; i < Tour.Length; ++i)
            {
                if (i > 0) await ShowGuideStepAsync(i);
                await ResizeDipAndCapture(1120, 710, $"guide-{i+1}.png", 420);
                CheckGuideAlignment();
            }
            await AuditIslandDropAsync(outDir, SearchTask(""), 1);
            await ResizeDipAndCapture(1120, 710, "guide-success.png", 300);
            EndGuide();
            await AuditIslandDropAsync(outDir, new IslandTask("nav:动态", "动态") { Page=IslandPage.Dynamic, Navigate=()=>SelectNav(1) }, 0);
            await AuditIslandDropAsync(outDir, SearchTask("星轨"), 2);
            await ResizeDipAndCapture(1120, 710, "drop.png", 350);
            _islands.Clear();
            RenderIslands();
            OpenMessagesPage();
            _messagesPage!.LoadAuditPreview();
            var unread = CoreMessageUnreadService.Instance;
            unread.Apply(new(0,2,1,5));
            await ResizeDipAndCapture(1120,710,"unread.png");
            unread.AcknowledgeFeed(2);
            if (unread.LikeCount != 0 || unread.Total != 3) throw new InvalidOperationException("Unread channel mismatch");
            _messagesPage.ActivateInbox();
            await ResizeDipAndCapture(1120,710,"read.png");
            unread.Apply(new(0,0,0,0));
            SelectNav(3);
            _settingsPage!.SelectTab(1);
            await ResizeDipAndCapture(1120, 710, "settings.png");
            WinUiThemeManager.SetThemeMode(AppTheme.Dark);
            await ShowGuideAsync();
            await ShowGuideStepAsync(3);
            await ResizeDipAndCapture(890, 570, "guide-dark.png", 500);
            CheckGuideAlignment();
            await ShowGuideStepAsync(2);
            await ResizeDipAndCapture(890, 570, "guide-back.png", 420);
            CheckGuideAlignment();
            EndGuide();
            WinUiThemeManager.SetThemeMode(AppTheme.Light);
            var player = new PlayerView();
            MainContentGrid.Children.Add(player);
            try
            {
                await Task.Delay(300);
                player.SetLayoutForAudit(false);
                var tab = (RadioButton)player.FindName("SideTabComments");
                var intro = (StackPanel)player.FindName("IntroContentStack");
                var meta = (StackPanel)player.FindName("SideMetadata");
                if (!intro.Children.Contains(meta)) throw new InvalidOperationException("Split metadata not scrollable");
                foreach (var n in new long?[] { 127, 0, null, 38 })
                {
                    player.ApplyPreloadedDetailWhileCloaked(new VideoDetail { Title = "BiliTouch · 互动演示", Owner = "中三", ReplyTotal = n });
                    if (tab.Content?.ToString() != (n.HasValue ? $"评论 {n}" : "评论"))
                        throw new InvalidOperationException("Stale comment label " + tab.Content);
                }
                await ResizeDipAndCapture(1120, 710, "intro.png");
                Windows.Foundation.Point At(string elementName)
                {
                    var box = (FrameworkElement)player.FindName(elementName);
                    var pos = box.TransformToVisual((UIElement)Content).TransformPoint(
                        new Windows.Foundation.Point(box.ActualWidth / 2, box.ActualHeight * 0.72));
                    var dpi = WindowChromeHelper.GetDpiScale(this);
                    return new Windows.Foundation.Point(AppWindow.Position.X + pos.X * dpi, AppWindow.Position.Y + pos.Y * dpi);
                }
                CoreSvc.Settings.PlayerTouchpadWebStyle = true;
                player.HandleLegacyHorizontalWheel(this, 120, At("VideoStage"));
                await Task.Delay(400);
                if (tab.IsChecked == true) throw new InvalidOperationException("Disabled video swipe changed sidebar");
                player.HandleLegacyHorizontalWheel(this, 120, At("SidePanelHost"));
                await Task.Delay(500);
                if (tab.IsChecked != true) throw new InvalidOperationException("Side wheel missed comments");
                CoreSvc.Settings.PlayerTouchpadWebStyle = false;
                await ResizeDipAndCapture(1120, 710, "comments.png");
                await player.AuditCommentFocusAsync();
                await ResizeDipAndCapture(1120,710,"thread.png");
                player.SetLayoutForAudit(true);
                if (intro.Children.Contains(meta)) throw new InvalidOperationException("Metadata lost on layout switch");
                player.SetLayoutForAudit(false);
                if (Environment.GetEnvironmentVariable("BILITOUCH_051_CLIP") is { Length: > 0 } local && File.Exists(local))
                {
                    var result = await player.RunSmokeProbeAsync(local);
                    File.WriteAllText(Path.Combine(outDir, "playback.json"), System.Text.Json.JsonSerializer.Serialize(result));
                    if (!result.Passed) throw new InvalidOperationException(result.Error ?? "Playback probe failed");
                }
#if WINDOWS
                if (Environment.GetEnvironmentVariable("BILITOUCH_DASH_PROBE") is { Length: > 0 } media)
                {
                    await player.AuditResumeAsync(media, name => ResizeDipAndCapture(1120, 710, name));
                    File.AppendAllText(Path.Combine(outDir, "manifest.txt"), "PASS DASH 65s → 30s → 0s, resume hint and edge bounds\n");
                }
#endif
                player.ResetForReuse();
                if (tab.Content?.ToString() != "评论") throw new InvalidOperationException("Stale reuse label");
            }
            finally { MainContentGrid.Children.Remove(player); player.Dispose(); }
            File.AppendAllText(Path.Combine(outDir, "manifest.txt"), "PASS guide, pins, split/web, wheel regions, count 127/0/unknown/38, reset");
            return;
        }

        // 01 Light Desktop 1280x800（稍等首屏推荐封面解码落盘）
        WinUiThemeManager.SetSkin("", true, true);
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        CoreSvc.Settings.SetTabletMode(TabletMode.Off);
        await ResizeDipAndCapture(1280, 800, "01-light-desktop.png", 1800);

        // 01b 首页横滑中途截帧（验证 推荐↔热门 双页并排平滑滑动，且卡片严格裁剪从左侧导航栏下方通过、绝不盖过侧边栏）
        await _homePage.EnsureTabLoadedForAuditAsync(1);
        await Task.Delay(500);
        _homePage.PreviewTabSwipeForAudit(0.42);
        await ResizeDipAndCapture(1280, 800, "01b-home-midswipe.png", 350);
        _homePage.ResetTabSwipeForAudit();

        // 只从首页右上分区按钮展开。
        OpenPartitionPanel(_homePage.PartitionButtonElement);
        await ResizeDipAndCapture(1280, 800, "05-light-partitions.png", 350);
        HidePartitionPanel();
        OpenPartitionPanel(_homePage.PartitionButtonElement);
        await ResizeDipAndCapture(1280, 800, "05b-home-partition-right.png", 350);
        HidePartitionPanel();

        // 06 Dark Partitions
        OpenPartitionPanel(_homePage.PartitionButtonElement);
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        await ResizeDipAndCapture(1280, 800, "06-dark-partitions.png", 350);

        // 02 Dark Desktop
        HidePartitionPanel();
        await ResizeDipAndCapture(1280, 800, "02-dark-desktop.png", 350);

        // 03 Light Compact 1040x720
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        await ResizeDipAndCapture(1040, 720, "03-light-compact.png", 450);

        // 07 Light EmbeddedHost 1280x800
        PushEmbeddedPage("示例 UP 主主页", new TextBlock { Text = "内嵌页面内容区域", Margin = new Thickness(24, 12, 24, 12), FontSize = 14 });
        await ResizeDipAndCapture(1280, 800, "07-light-embedded.png", 350);
        ClearEmbeddedPages();

        // 04 Light TabletPortrait 540x860（先解除桌面 840px 最小宽度约束，再缩至真实竖屏平板尺寸）
        CoreSvc.Settings.SetTabletMode(TabletMode.Always);
        WindowChromeHelper.SetMinDipSize(this, TabletPortraitMinWidth, WindowMinHeight);
        await ResizeDipAndCapture(540, 860, "04-light-tablet.png", 500);

        // 08 StarParty Light 1280x800
        CoreSvc.Settings.SetTabletMode(TabletMode.Off);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinStarParty, true, true);
        await ResizeDipAndCapture(1280, 800, "08-light-starparty.png", 550);

        // 09 PhantomBladeZero Dark 1280x800
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinPhantomBlade, true, true);
        await ResizeDipAndCapture(1280, 800, "09-dark-phantom.png", 600);

        // 09b HonkaiStarRail Light 1280x800（第三套装扮「崩坏：星穹铁道」星轨蓝金底纹实测）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinHonkaiStarRail, true, true);
        await ResizeDipAndCapture(1280, 800, "09b-light-hsr.png", 550);

        // 10 Light Search Expanded 1280x800（带两列热搜 + 搜索历史胶囊）
        WinUiThemeManager.SetSkin("", true, true);
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        CoreSvc.SearchHistory.Add("黑神话悟空");
        CoreSvc.SearchHistory.Add("影之刃零");
        CoreSvc.SearchHistory.Add("哔哩哔哩动画");
        await _homePage.OpenSearchOverlayAsync();
        await ResizeDipAndCapture(1280, 800, "10-light-search-open.png", 900);
        _homePage.CloseSearchOverlay();

        // 11 Light Bangumi 3:4 Poster Wall 1280x800
        _homePage.SelectTab(4);
        await ResizeDipAndCapture(1280, 800, "11-light-bangumi.png", 1600);
        _homePage.SelectTab(0);

        var firstVideo = _homePage.FirstRecommendVideo;

        // 12 Light FollowPage 1280x800（含真实 UP 列表与动态卡片）
        SelectNav(1);
        _followPage!.LoadAuditPreview(firstVideo);
        await ResizeDipAndCapture(1280, 800, "12-follow-light.png", 700);

        // 13 Dark FollowPage 1280x800
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        await ResizeDipAndCapture(1280, 800, "13-follow-dark.png", 450);

        // 13b Light DynamicDetailPage 1280x800（双栏布局 + 富文本表情/收藏集大表情 + 左下原生评论图展开区）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        var sampleDyn = new DynamicItem
        {
            Id = "audit-dyn-1",
            AuthorName = firstVideo?.Author ?? "BiliTouch 测试UP",
            AuthorFace = firstVideo?.AuthorFace ?? "",
            PubTimeText = "刚刚",
            PubAction = "发布了动态",
            Text = "今天测试影之刃零皮肤与动态详情双栏体验，评论区支持小黄脸和收藏集大表情啦！",
            Video = firstVideo,
            LikeCount = 1280,
            CommentCount = 46,
            ForwardCount = 19
        };
        var dynPage = new DynamicDetailPage(sampleDyn);
        var sampleC1 = new CommentItem
        {
            Rpid = 90001,
            UserName = "收藏集表情体验官",
            Level = 6,
            IsUp = true,
            IsPinned = true,
            RcTime = "3分钟前",
            Location = "IP属地：上海",
            LikeCount = 328,
            Content = "@测试君 这个双栏动态详情太舒服了 [doge] 收藏集大表情也高清显示 [热词系列_妙啊]"
        };
        if (!string.IsNullOrWhiteSpace(firstVideo?.Cover))
        {
            sampleC1.Emotes["[doge]"] = new CommentEmote { Url = firstVideo.Cover, Size = 1 };
            sampleC1.Emotes["[热词系列_妙啊]"] = new CommentEmote { Url = firstVideo.Cover, Size = 2 };
        }
        var sampleC2 = new CommentItem
        {
            Rpid = 90002,
            UserName = "原生展开党",
            Level = 5,
            RcTime = "刚刚",
            Location = "IP属地：北京",
            LikeCount = 64,
            Content = "点开评论图片直接在左下角展开，不再弹出突兀的独立窗口！"
        };
        PushEmbeddedPage("动态详情", dynPage);
        dynPage.LoadAuditPreview(new[] { sampleC1, sampleC2 }, firstVideo?.Cover);
        await ResizeDipAndCapture(1280, 800, "13b-dynamic-detail-light.png", 700);
        ClearEmbeddedPages();

        // 14 Light MinePage（未登录态）+ 14b 已登录个人资料与我的投稿墙 + 14c 完整两级分组离线缓存页
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        SelectNav(2);
        await ResizeDipAndCapture(1280, 800, "14-mine-light.png", 450);
        _minePage!.LoadAuditProfilePreview(_homePage.RecommendSnapshot);
        await ResizeDipAndCapture(1280, 800, "14b-mine-profile-light.png", 650);
        _minePage.RestoreOverviewSessionState();
        _minePage.LoadAuditCachePreview(_homePage.RecommendSnapshot);
        await ResizeDipAndCapture(1280, 800, "14c-mine-cache-light.png", 550);
        _minePage.ClearAuditCachePreview();
        _minePage.SelectTab(0);

        // 15 Light SettingsPage 通用（含 HSV 调色盘 + 装扮预览卡）
        SelectNav(3);
        _settingsPage!.SelectTab(0);
        await ResizeDipAndCapture(1280, 800, "15-settings-general-light.png", 550);

        // 15d 验证「荆南波波黑」自定义字体在全站真实生效渲染（截完后还原系统默认字体）
        var prevFont = CoreSvc.Settings.FontId;
        CoreSvc.Settings.SetFont("JingNan");
        await ResizeDipAndCapture(1280, 800, "15d-font-jingnan.png", 450);
        CoreSvc.Settings.SetFont(string.IsNullOrWhiteSpace(prevFont) ? "System" : prevFont);

        // 15e 验证软件缩放 125% 布局级真实放大重排（截完后还原 100%）
        WinUiScale.SetPercent(125);
        await ResizeDipAndCapture(1280, 800, "15e-uiscale-125.png", 450);
        WinUiScale.SetPercent(100);

        // 15c Light SettingsPage 通用下半部（视频详情布局 并排/网页 + 平板模式 + 托盘 + 屏蔽内容）
        _settingsPage.ScrollGeneralForAudit(740);
        await ResizeDipAndCapture(1280, 800, "15c-settings-general-layout.png", 350);
        _settingsPage.ScrollGeneralForAudit(0);

        // 15b Light SettingsPage 播放（含显卡/画质增强/缓冲/CDN/弹幕/SponsorBlock）
        _settingsPage.SelectTab(1);
        await ResizeDipAndCapture(1280, 800, "15b-settings-playback-light.png", 400);

        // 16 Dark SettingsPage 关于双栏 + 16c 版本回退与数据备份区（含真实 GitHub Releases 历史版本 + pre-0.4.0 备份快照）
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        _settingsPage.SelectTab(3);
        await _settingsPage.EnsureAboutRollbackReadyForAuditAsync();
        await ResizeDipAndCapture(1280, 800, "16-settings-about-dark.png", 450);
        _settingsPage.ScrollAboutForAudit(520);
        await ResizeDipAndCapture(1280, 800, "16c-settings-rollback-dark.png", 400);
        _settingsPage.ScrollAboutForAudit(0);

        // 16b Light SettingsPage 数据管理
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        _settingsPage.SelectTab(2);
        await ResizeDipAndCapture(1280, 800, "16b-settings-data-light.png", 400);
        _settingsPage.SelectTab(0);

        // 17 Light SearchPage（顶层 112px 统一顶栏 + 居中 SearchCard + 左下 5 胶囊条，无二级页双标题）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        OpenSearchPage("黑神话悟空");
        await ResizeDipAndCapture(1280, 800, "17-search-light.png", 1800);
        SelectNav(0);

        // 18 & 18b & 18c & 18d & 18e & 19 PlayerView：验证 并排(20条真实评论) / 网页布局 / 网页连续缩放中间态 / 停靠态 / 一镜到底 / Dark评论
        Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap? homeBackdrop = null;
        try
        {
            await Task.Delay(250);
            homeBackdrop = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await homeBackdrop.RenderAsync(UiScaleHost, 960, 0);
        }
        catch { homeBackdrop = null; }

        var pv = EnsureEmbeddedPlayer();
        EmbeddedPlayerHost.Visibility = Visibility.Visible;
        pv.SetLayoutForAudit(useWebLayout: false);
        if (firstVideo != null && !string.IsNullOrWhiteSpace(firstVideo.Bvid))
        {
            _ = pv.PlayBvidAsync(firstVideo.Bvid, firstVideo.Title);
            await ResizeDipAndCapture(1280, 800, "18-player-split-light.png", 2800);
        }
        else
        {
            var probe = HomePage.FindLocalProbeVideo();
            if (probe != null) _ = pv.PlayLocalFileAsync(probe, "BiliTouch v0.4 硬件直出测试片");
            await ResizeDipAndCapture(1280, 800, "18-player-split-light.png", 1600);
        }

        // 18e 一镜到底中段飞跃帧（验证主页面快照底层 + 封面卡片平滑放大至视频舞台）
        pv.PreviewSeamlessMorphForAudit(new Windows.Foundation.Rect(310, 210, 260, 146), firstVideo?.Cover, 0.42, homeBackdrop);
        await ResizeDipAndCapture(1280, 800, "18e-seamless-morph.png", 350);
        pv.ClearSeamlessMorphForAudit();

        // 18f 验证桌面播放器 125% 软件缩放仅缩放右侧 400px 信息栏与大图标操作卡片，绝不挤占视频区
        pv.PreviewDesktopSideScaleForAudit(1.25);
        await ResizeDipAndCapture(1280, 800, "18f-player-scale125.png", 300);
        pv.PreviewDesktopSideScaleForAudit(1.0);

        // 18b 网页布局：左 16:9 大视频 + 下方真实 20 条评论 + 右 400px 简介/推荐常驻展开
        pv.SetLayoutForAudit(useWebLayout: true);
        await ResizeDipAndCapture(1280, 800, "18b-player-web-light.png", 1100);

        // 18c 网页布局连续缩放中段（p=0.48，验证视频实时连续缩小向右侧槽位滑动）
        pv.SetWebMorphProgressForAudit(0.48);
        await ResizeDipAndCapture(1280, 800, "18c-player-web-midscale.png", 350);

        // 18d 网页布局滚评停靠态（p=1.0，无缝落入右侧 WebDockAnchor）
        pv.ScrollWebCommentsForAudit(520);
        await ResizeDipAndCapture(1280, 800, "18d-player-web-docked.png", 450);

        // 19 深色并排布局 + 完整 20 条真实评论区右栏（含悬浮 FAB + 画质增强「增强·开」指示按钮）
        CoreSvc.Settings.UpdateVideoEnhancement(experimental: true, active: true, mode: "自动厂商增强", hdr: false);
        pv.SetLayoutForAudit(useWebLayout: false);
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        pv.SelectSideTab(1);
        pv.SetControlBarVisibleForAudit(true);
        await ResizeDipAndCapture(1280, 800, "19-player-dark.png", 1600);
        CoreSvc.Settings.UpdateVideoEnhancement(experimental: false, active: false);

        // 19b 影之刃零主题播放器播控栏大图标 + 主题底图（TopBar weave/foil + SidePanel paper/brush）验证
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinPhantomBlade, true, true);
        pv.SetControlBarVisibleForAudit(true);
        await ResizeDipAndCapture(1280, 800, "19b-player-phantom-icons.png", 500);

        // 19e 吉星派对主题播放器顶栏底图适配验证
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinStarParty, true, true);
        pv.SetControlBarVisibleForAudit(true);
        await ResizeDipAndCapture(1280, 800, "19e-player-starparty-skin.png", 450);
        WinUiThemeManager.SetSkin("", true, true);

        // 19d 竖屏 9:16 视频三列布局 + 小窗紧凑播控栏零裁切验证
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        pv.PreviewPortraitLayoutForAudit(1080, 1920);
        pv.SetControlBarVisibleForAudit(true);
        await ResizeDipAndCapture(1280, 800, "19d-player-portrait-layout.png", 450);
        pv.SetLayoutForAudit(useWebLayout: false);

        // 19c 并排布局左列 34% 视频 + 66% 评论原图原生分屏展开验证
        if (!string.IsNullOrWhiteSpace(firstVideo?.Cover))
        {
            pv.PreviewCommentPictureSplitForAudit(firstVideo.Cover);
            await ResizeDipAndCapture(1280, 800, "19c-player-comment-split-pic.png", 600);
            pv.ClearCommentPictureForAudit();
        }
        CloseEmbeddedPlayer();

        // 19f 评论表情面板「颜文字」分类真实渲染验证（实证 B 站 52 个颜文字清晰显示而非空白按钮）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        var auditEmotePicker = new EmotePickerControl { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var emoteCard = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(12),
            Background = Application.Current.Resources["BiliFlyoutBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliFlyoutBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = auditEmotePicker
        };
        PushEmbeddedPage("评论表情 · 颜文字验证", emoteCard);
        await auditEmotePicker.EnsureLoadedAsync(forceRefresh: true);
        auditEmotePicker.SelectCategoryForAudit("kaomoji");
        await ResizeDipAndCapture(1280, 800, "19f-emote-kaomoji-light.png", 500);
        ClearEmbeddedPages();

        // 20 & 21 顶层 MessagesPage（112px 标准标题栏 + 平铺透明 ContactListRow + 富媒体卡片，无非法参数）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        OpenMessagesPage();
        _messagesPage!.LoadAuditPreview();
        await ResizeDipAndCapture(1280, 800, "20-messages-light.png", 500);
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        await ResizeDipAndCapture(1280, 800, "21-messages-dark.png", 400);

        // 22 直播间 1:1 视觉与底部播控栏 + 公告/SC/弹幕侧栏验收截帧
        WinUiThemeManager.SetThemeMode(AppTheme.Dark);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinPhantomBlade, true, true);
        var auditLiveWin = new LiveRoomWindow(202607, "影之刃零实机演示直播间", auditMode: true);
        auditLiveWin.Activate();
        WindowChromeHelper.ResizeClientDip(auditLiveWin, 1280, 780);
        await Task.Delay(350);
        auditLiveWin.LoadAuditPreview(firstVideo?.Cover);
        await Task.Delay(550);
        var (lpw, lph) = await WinUiVisualAudit.CaptureElementPngAsync(auditLiveWin.AuditRoot, Path.Combine(outDir, "22-liveroom-dark.png"));
        File.AppendAllText(Path.Combine(outDir, "manifest.txt"), $"22-liveroom-dark.png: {lpw}x{lph} (LiveRoom 1280x780 PhantomBlade Dark)\r\n");
        auditLiveWin.Close();
        WinUiThemeManager.SetSkin("", true, true);

        // 23 星创组 · 吉星派对同人站 全原生嵌入页（实连 https://xteamparty.com 拉取真实作品/统计数据验证）
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        WinUiThemeManager.SetSkin(WinUiThemeManager.SkinStarParty, true, true);
        var starPage = OpenStarPartyPage();
        var starOk = await starPage.WaitForInitialLoadAsync(9000);
        await ResizeDipAndCapture(1280, 800, "23-starparty-light.png", 700);
        File.AppendAllText(Path.Combine(outDir, "manifest.txt"),
            $"23-starparty-data: loaded={starOk}, works={starPage.LoadedWorksCount}, picks={starPage.LoadedPicksCount}, ostTracks={starPage.LoadedOstTrackCount}\r\n");
        ClearEmbeddedPages();
        WinUiThemeManager.SetSkin("", true, true);

        // 24 发表动态窗口（含 9 图配图上传按钮 + 完整表情选择器）视觉验证
        WinUiThemeManager.SetThemeMode(AppTheme.Light);
        var pubWin = new DynamicPublishWindow("BiliTouch v0.4.0 全原生 WinUI 3 正式版测试动态 ✨");
        pubWin.Activate();
        WindowChromeHelper.ResizeClientDip(pubWin, 640, 480);
        await Task.Delay(350);
        var (dpw, dph) = await WinUiVisualAudit.CaptureElementPngAsync(pubWin.AuditRoot, Path.Combine(outDir, "24-dynamic-publish.png"));
        File.AppendAllText(Path.Combine(outDir, "manifest.txt"), $"24-dynamic-publish.png: {dpw}x{dph} (DynamicPublish 640x480 Light)\r\n");
        pubWin.Close();
    }

    // ---- 导航与内嵌二级页 ----

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && int.TryParse(el.Tag?.ToString(), out var idx))
        {
            if (idx == _activeNav && EmbeddedHost.Visibility != Visibility.Visible)
            {
                if (idx == 0) _homePage.ScrollToTopOrRefresh();
                else if (idx == 1) _followPage?.OnNavReselected();
                else if (idx == 2) _minePage?.OnNavReselected();
            }
            else
            {
                SelectNav(idx);
            }
        }
    }

    private UIElement? _visibleTopLevelPage;

    /// <summary>
    /// 零卡顿顶层页面切换：将各顶层页面常驻挂载在 PageHost Grid 内，切换时仅翻 Visibility，
    /// 彻底消除 ContentPresenter 拆建视觉树 + Unloaded/Loaded 风暴 + 全树字体遍历卡顿！
    /// </summary>
    private void ShowTopLevelPage(UIElement targetPage)
    {
        // 切换顶层页时清空全局横滑拖动标记，防止横滑中途点侧栏切换把 ShouldSuppressTap 卡死
        WinUiHorizontalSwipe.ResetGlobalDragState();
        if (!PageHost.Children.Contains(targetPage))
            PageHost.Children.Add(targetPage);

        if (!ReferenceEquals(_visibleTopLevelPage, targetPage))
        {
            foreach (var child in PageHost.Children)
            {
                var vis = ReferenceEquals(child, targetPage) ? Visibility.Visible : Visibility.Collapsed;
                if (child.Visibility != vis) child.Visibility = vis;
            }
            _visibleTopLevelPage = targetPage;
            if (_headerAction != null) _headerAction.SizeChanged -= OnHeaderActionSizeChanged;
            _headerAction = (targetPage as FrameworkElement)?.FindName(targetPage is SearchPage ? "BtnBack" : "HeaderAction") as FrameworkElement;
            if (_headerAction != null) _headerAction.SizeChanged += OnHeaderActionSizeChanged;
            ScheduleCaptionUpdate();
            if (!HomeBrand.Looping) HomeBrand.Reset();
            SyncBrandMotion();
            if (_settingsPage != targetPage) _settingsPage?.StopBrandPreview();
        }
        else if (targetPage.Visibility != Visibility.Visible)
        {
            targetPage.Visibility = Visibility.Visible;
        }

        // O(1) 字体版本校验：未更换自定义字体时直接短路返回，零遍历开销
        WinUiThemeManager.ApplyFontToSubtree(targetPage);
    }

    public void OpenMessagesPage()
    {
        SuspendEmbeddedPlayerForPageNavigation();
        _resumeEmbeddedPlayerOnEmptyStack = false;
        var prevNav = _activeNav;
        _activeNav = 4;
        HidePartitionPanel();
        ClearEmbeddedPages();
        ShowTopLevelPage(_messagesPage ??= new MessagesPage());
        _messagesPage.ActivateInbox();
        SyncNavCheckedStates();
        MoveNavIndicators(animate: false);
        if (prevNav is 0 or 5) UpdateDragRectangles();
        BringMainWindowToFront();
    }

    public void OpenSearchPage(string query)
    {
        SuspendEmbeddedPlayerForPageNavigation();
        _resumeEmbeddedPlayerOnEmptyStack = false;
        if (_activeNav is >= 0 and <= 3) _prevNavBeforeSearch = _activeNav;
        _activeNav = 5;
        HidePartitionPanel();
        ClearEmbeddedPages();
        if (_searchPage == null)
        {
            _searchPage = new SearchPage(query);
            _searchPage.SearchInputElement.SizeChanged += (_, _) => ScheduleCaptionUpdate();
            _searchPage.BackRequested += () => SelectNav(_prevNavBeforeSearch);
        }
        else
        {
            _searchPage.RunSearch(query, resetKindToVideo: true);
        }
        ShowTopLevelPage(_searchPage);
        SyncNavCheckedStates();
        MoveNavIndicators(animate: false);
        UpdateDragRectangles();
        BringMainWindowToFront();
    }

    // ---- 统一横向滚轮 / 精密触控板横滑 + 鼠标侧键路由（单一状态机，零双体系冲突） ----

    private WinUiPrecisionTouchpadInput.Target? ResolvePrecisionTouchpadTarget(Windows.Foundation.Point screenPoint) => null;

    private bool OnLegacyHorizontalWheel(int delta, Windows.Foundation.Point screenPoint)
    {
        if (delta == 0) return false;

        // 0. 弹出层（表情包分组条等）内的原生横向滚动容器最高优先
        if (WinUiHorizontalSwipe.TryScrollOpenPopupHorizontal(this, delta, screenPoint))
            return true;

        if (PartitionPanel.Visibility == Visibility.Visible) return false;
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && _embeddedPlayer != null)
            return _embeddedPlayer.HandleLegacyHorizontalWheel(this, delta, screenPoint);

        // 1. 内嵌二级页：先命中原生横向 ScrollViewer，再命中横滑分页器（如 UP 主空间 视频/动态），绝不劫持为上下竖滚
        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            if (WinUiHorizontalSwipe.TryScrollHorizontalViewer(this, EmbeddedContent, delta, screenPoint))
                return true;
            if (_embeddedStack.Count > 0 && _embeddedStack.Peek().Content is UserSpacePage usp &&
                usp.SwipeHostController is { } uspSwipe)
            {
                return uspSwipe.HandleExternalHorizontalWheel(delta);
            }
            return true;
        }

        // 2. 当前页原生横向滚动条（如平板动态顶部头像条、横向卡片条等）优先左右滚动
        if (WinUiHorizontalSwipe.TryScrollHorizontalViewer(this, PageHost, delta, screenPoint))
            return true;

        // 3. 首页 / 动态 / 我的 / 设置 / 消息 / 搜索 全部顶层多标签页：一律优先左右横滑切页，不再抢先转成上下竖滑！
        var activeSwipe = _activeNav switch
        {
            0 => _homePage.SwipeHostController,
            1 => _followPage?.SwipeHostController,
            2 => _minePage?.SwipeHostController,
            3 => _settingsPage?.SwipeHostController,
            4 => _messagesPage?.SwipeHostController,
            5 => _searchPage?.SwipeHostController,
            _ => null
        };
        if (activeSwipe != null)
            return activeSwipe.HandleExternalHorizontalWheel(delta);

        return true;
    }

    private bool OnMouseXButtonDown(int button)
    {
        if (PartitionPanel.Visibility == Visibility.Visible)
        {
            HidePartitionPanel();
            return true;
        }
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible)
        {
            CloseEmbeddedPlayer();
            return true;
        }
        if (EmbeddedHost.Visibility == Visibility.Visible)
        {
            OnEmbeddedBackClick(this, new RoutedEventArgs());
            return true;
        }
        if (_activeNav == 5)
        {
            SelectNav(_prevNavBeforeSearch);
            return true;
        }
        if (_activeNav == 4 && _messagesPage?.TryGoBackNarrowThread() == true)
            return true;

        var swipe = _activeNav switch
        {
            4 => _messagesPage?.SwipeHostController,
            _ => null
        };
        if (swipe != null)
        {
            swipe.Step(button == 1 ? -1 : 1);
            return true;
        }
        return false;
    }

    public void SelectNav(int idx)
    {
        var prevNav = _activeNav;
        _activeNav = Math.Clamp(idx, 0, 3);
        HidePartitionPanel();
        ClearEmbeddedPages();

        UIElement targetPage = _activeNav switch
        {
            0 => _homePage,
            1 => _followPage ??= new FollowPage(),
            2 => _minePage ??= new MinePage(),
            _ => _settingsPage ??= new SettingsPage()
        };
        ShowTopLevelPage(targetPage);

        SyncNavCheckedStates();
        MoveNavIndicators(animate: true);
        if (prevNav is 0 or 5 || _activeNav == 0)
            UpdateDragRectangles();
    }

    private void SyncNavCheckedStates()
    {
        RadioButton[] railBtns = [NavHome, NavFollow, NavMine, NavSettings];
        RadioButton[] botBtns = [BotHome, BotFollow, BotMine, BotSettings];
        for (var i = 0; i < 4; i++)
        {
            var on = i == _activeNav;
            if (railBtns[i].IsChecked != on) railBtns[i].IsChecked = on;
            if (botBtns[i].IsChecked != on) botBtns[i].IsChecked = on;
        }

        // 动态风车 Path 描边色随选中态同步（Path 不继承 ContentPresenter.Foreground）
        var dynStroke = _activeNav == 1
            ? Application.Current.Resources["BiliAccentTextBrush"] as Brush
            : Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        if (dynStroke != null)
        {
            RailDynamicPath.Stroke = dynStroke;
            BotDynamicPath.Stroke = dynStroke;
        }
    }

    private void MoveNavIndicators(bool animate)
    {
        if (_activeNav < 0 || _activeNav > 3)
        {
            NavRailIndicator.Opacity = 0;
            BottomNavIndicator.Opacity = 0;
            return;
        }
        NavRailIndicator.Opacity = 1;
        BottomNavIndicator.Opacity = 1;

        RadioButton[] railBtns = [NavHome, NavFollow, NavMine, NavSettings];
        RadioButton[] botBtns = [BotHome, BotFollow, BotMine, BotSettings];

        // 1. 左侧导航栏 3.5x22 竖向指示胶囊（全站统一弹簧曲线，避免每次切换同步 UpdateLayout 触发整窗重排）
        if (NavRail.Visibility == Visibility.Visible && NavRailHost.ActualHeight > 0)
        {
            var target = railBtns[_activeNav];
            if (target.ActualHeight <= 0) target.UpdateLayout();
            WinUiTabIndicator.MoveVerticalToItem(NavRailIndicator, target, NavRailHost, animate);
        }

        // 2. 平板竖屏底栏 24x3 横向指示胶囊（全站统一弹簧曲线）
        if (BottomNavBar.Visibility == Visibility.Visible && BottomNavHost.ActualWidth > 0)
        {
            var target = botBtns[_activeNav];
            if (target.ActualWidth <= 0) target.UpdateLayout();
            WinUiTabIndicator.MoveToTab(BottomNavIndicator, target, BottomNavHost, animate);
        }
    }

    private void PushEmbeddedPage(string title, UIElement content)
    {
        WinUiHorizontalSwipe.ResetGlobalDragState();
        HidePartitionPanel();
        SuspendEmbeddedPlayerForPageNavigation();
        _embeddedStack.Push((title, content));
        EmbeddedTitleText.Text = title;
        EmbeddedContent.Content = content;
        WinUiThemeManager.ApplyFontToSubtree(content);
        PageHost.Visibility = Visibility.Collapsed;
        EmbeddedHost.Visibility = Visibility.Visible;
        EmbeddedHeaderSurface.UpdateVisibilityAndInvalidate();
        BringMainWindowToFront();
    }

    private void ClearEmbeddedPages()
    {
        while (_embeddedStack.Count > 0)
        {
            var popped = _embeddedStack.Pop();
            if (popped.Content is IEmbeddedPageLifecycle lifecycle)
                try { lifecycle.OnEmbeddedPopped(); } catch { }
        }
        EmbeddedHost.Visibility = Visibility.Collapsed;
        EmbeddedContent.Content = null;
        PageHost.Visibility = Visibility.Visible;
    }

    private void OnEmbeddedBackClick(object sender, RoutedEventArgs e)
    {
        if (_embeddedStack.Count > 0 && _embeddedStack.Peek().Content is StarPartyPage starParty && starParty.TryStepBack())
            return;

        if (_embeddedStack.Count > 0)
        {
            var popped = _embeddedStack.Pop();
            if (popped.Content is IEmbeddedPageLifecycle lifecycle)
                try { lifecycle.OnEmbeddedPopped(); } catch { }
        }
        if (_embeddedStack.Count > 0)
        {
            var top = _embeddedStack.Peek();
            EmbeddedTitleText.Text = top.Title;
            EmbeddedContent.Content = top.Content;
        }
        else
        {
            ClearEmbeddedPages();
            if (_resumeEmbeddedPlayerOnEmptyStack && _embeddedPlayer != null)
            {
                _resumeEmbeddedPlayerOnEmptyStack = false;
                EmbeddedPlayerHost.Visibility = Visibility.Visible;
            }
        }
    }

    // ---- 30 分区面板（懒加载，全部使用官方 24x24 多色 SVG 矢量图标） ----

    private void EnsurePartitionsBuilt()
    {
        if (_partitionsBuilt) return;
        _partitionsBuilt = true;

        StackPanel[] cols = [PartitionCol0, PartitionCol1, PartitionCol2];
        var catalogCols = PartitionCatalogWinUI.Columns;
        var hoverBrush = Application.Current.Resources["BiliControlFillHoverBrush"] as Brush;
        var clearBrush = new SolidColorBrush(Colors.Transparent);

        for (var c = 0; c < Math.Min(3, catalogCols.Count); c++)
        {
            cols[c].Children.Clear();
            foreach (var item in catalogCols[c])
            {
                var part = item;
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(PartitionCatalogWinUI.CreateIconCanvas(part));
                row.Children.Add(new TextBlock
                {
                    Text = part.Name,
                    FontSize = 13,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
                });

                var bd = new Border
                {
                    Height = 34,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(0, 0, 0, 4),
                    Background = clearBrush,
                    Child = row
                };
                bd.PointerEntered += (_, _) => bd.Background = hoverBrush;
                bd.PointerExited += (_, _) => bd.Background = clearBrush;
                bd.Tapped += (_, e) =>
                {
                    e.Handled = true;
                    HidePartitionPanel();
                    AppShell.OpenRegion(part.Tid, part.Name);
                };
                cols[c].Children.Add(bd);
            }
        }
    }

    private void OpenPartitionPanel(FrameworkElement anchor)
    {
        if (anchor != _homePage.PartitionButtonElement || !anchor.IsLoaded || anchor.ActualWidth <= 0) return;
        EnsurePartitionsBuilt();
        var hostW = RootGrid.ActualWidth > 100 ? RootGrid.ActualWidth : 1280;
        var hostH = RootGrid.ActualHeight > 100 ? RootGrid.ActualHeight : 800;
        var panelW = Math.Min(470, Math.Max(280, hostW - 32));
        PartitionPanel.Width = panelW;
        PartitionPanel.MaxHeight = Math.Max(200, hostH - 120);
        try
        {
            var pt = anchor.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(anchor.ActualWidth, anchor.ActualHeight));
            var left = Math.Clamp(pt.X - panelW, 8, Math.Max(8, hostW - panelW - 8));
            var top = Math.Clamp(pt.Y + 8, 8, Math.Max(8, hostH - 260));
            PartitionPanel.Margin = new Thickness(left, top, 0, 0);
        }
        catch
        {
            PartitionPanel.Margin = new Thickness(Math.Max(8, hostW - panelW - 24), 96, 0, 0);
        }
        PartitionScrim.Visibility = Visibility.Visible;
        PartitionPanel.Visibility = Visibility.Visible;
    }

    private void TogglePartitionPanel(FrameworkElement anchor)
    {
        if (PartitionPanel.Visibility == Visibility.Visible) HidePartitionPanel();
        else OpenPartitionPanel(anchor);
    }

    private void HidePartitionPanel()
    {
        PartitionScrim.Visibility = Visibility.Collapsed;
        PartitionPanel.Visibility = Visibility.Collapsed;
    }

    private void OnPartitionScrimTapped(object sender, TappedRoutedEventArgs e) => HidePartitionPanel();

    public StarPartyPage OpenStarPartyPage()
    {
        if (_embeddedStack.Count > 0 && _embeddedStack.Peek().Content is StarPartyPage existing)
            return existing;
        var page = new StarPartyPage();
        PushEmbeddedPage("星创组 · 吉星派对同人站", page);
        return page;
    }

    private void OnStarPartyWebsiteClick(object sender, RoutedEventArgs e) => OpenStarPartyPage();

    /// <summary>
    /// 先完成免责声明，再显示入门卡并启动更新检查，避免多个 ContentDialog 互相冲突。
    /// </summary>
    private async Task RunStartupPromptsAsync()
    {
        await Task.Delay(350);
        if (RootGrid.XamlRoot == null) return;

        // 1. 首次启动或免责声明版本升级：必须用户显式同意方可继续使用（1:1 复刻 WPF DisclaimerWindow）
        if (!CoreSvc.Settings.DisclaimerAccepted)
        {
            var accepted = await ShowFirstRunDisclaimerAsync();
            if (!accepted)
            {
                WinUiTrayService.Instance.RequestExit();
                return;
            }
        }

        if (App.IsFreshProfile) WelcomeCard.Visibility = Visibility.Visible;
        else if (MigrationBackupService.LastStartupResult.CreatedBackup != null)
            ShowToast("已备份升级前的资料，可在设置 → 关于中查看");
        if (OperatingSystem.IsWindows() && CoreSvc.Settings.AutoCheckUpdate && Application.Current is App app)
            _ = app.SilentCheckUpdateAsync();
    }

    private async Task<bool> ShowFirstRunDisclaimerAsync()
    {
        if (RootGrid.XamlRoot == null) return true;
        var panel = new StackPanel { Spacing = 8, MaxWidth = 480 };
        foreach (var line in BiliTouch.Helpers.DisclaimerText.Lines)
        {
            panel.Children.Add(new TextBlock
            {
                Text = line.Text,
                FontSize = line.Level == 0 ? 17 : line.Level == 1 ? 14 : 12.5,
                FontWeight = line.Level <= 1 ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                Margin = new Thickness(line.Level == 3 ? 8 : 0, line.Level == 1 ? 8 : 0, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.Resources[line.Level <= 1 ? "BiliTextPrimaryBrush" : "BiliTextSecondaryBrush"] as Brush
            });
        }

        var dlg = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "使用须知与免责声明",
            Content = new ScrollViewer { MaxHeight = 400, Content = panel },
            PrimaryButtonText = "同意并继续",
            CloseButtonText = "不同意，退出",
            DefaultButton = ContentDialogButton.Primary
        };
        var res = await WinUiDialogService.ShowAsync(dlg, RootGrid.XamlRoot);
        if (res == ContentDialogResult.Primary)
        {
            CoreSvc.Settings.AcceptDisclaimer();
            return true;
        }
        return false;
    }

    /// <summary>
    /// 1:1 复刻原版 WPF UpdatePromptWindow：启动自动检查与设置页手动检查共用的可交互更新弹窗，
    /// 支持更新说明滚动阅读、立即下载并静默更新（带实时进度条）、跳过此版本与以后再说。
    /// </summary>
    public async Task ShowUpdatePromptAsync(CoreUpdateInfo info, bool allowSkip)
    {
        if (RootGrid.XamlRoot == null) return;
        var isRecommended = info.Title.Contains("推荐更新", StringComparison.OrdinalIgnoreCase)
            || info.Notes.Contains("推荐更新", StringComparison.OrdinalIgnoreCase);

        var body = new StackPanel { Spacing = 10, MaxWidth = 480 };
        var subRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        subRow.Children.Add(new TextBlock
        {
            Text = $"当前版本 v{App.VersionText} → {info.TagName}",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
        });
        if (isRecommended)
        {
            subRow.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(6),
                Background = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush,
                Child = new TextBlock
                {
                    Text = "推荐更新",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush
                }
            });
        }
        body.Children.Add(subRow);
        body.Children.Add(new ScrollViewer
        {
            MaxHeight = 260,
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(info.Notes) ? info.Title : info.Notes,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 20
            }
        });
        var hasSha = !string.IsNullOrWhiteSpace(info.SetupSha256);
        CheckBox? mirrorCheck = null;
        if (info.HasSetup && hasSha)
        {
            mirrorCheck = new CheckBox
            {
                Content = "优先使用国内镜像加速下载（强制校验官方 SHA-256）",
                IsChecked = CoreSvc.Settings.PreferUpdateMirror,
                FontSize = 12.5
            };
            mirrorCheck.Checked += (_, _) => CoreSvc.Settings.SetPreferUpdateMirror(true);
            mirrorCheck.Unchecked += (_, _) => CoreSvc.Settings.SetPreferUpdateMirror(false);
            body.Children.Add(mirrorCheck);
        }

        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 5, Visibility = Visibility.Collapsed };
        var statusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush,
            Visibility = Visibility.Collapsed
        };
        body.Children.Add(progressBar);
        body.Children.Add(statusText);

        var dlg = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = $"发现新版本 {info.TagName}",
            Content = body,
            PrimaryButtonText = info.HasSetup ? "下载并自动更新" : "前往 GitHub 下载",
            SecondaryButtonText = allowSkip ? "跳过此版本" : "",
            CloseButtonText = "以后再说",
            DefaultButton = ContentDialogButton.Primary
        };

        using var cts = new System.Threading.CancellationTokenSource();
        var downloading = false;
        dlg.PrimaryButtonClick += (dialogSender, args) =>
        {
            if (!info.HasSetup)
            {
                LinkLauncher.OpenInSystemBrowser(info.ReleaseUrl);
                return;
            }
            // 不在 PrimaryButtonClick 里长持 deferral（否则弹窗关闭按钮彻底卡死无法取消下载）：
            // 取消关闭事件后在后台异步下载，用户随时可点击「取消下载」中止
            args.Cancel = true;
            if (downloading) return;
            downloading = true;
            var useMirrorNow = mirrorCheck?.IsChecked == true;
            if (mirrorCheck != null) mirrorCheck.IsEnabled = false;
            dlg.IsPrimaryButtonEnabled = false;
            dlg.IsSecondaryButtonEnabled = false;
            dlg.CloseButtonText = "取消下载";
            progressBar.Visibility = Visibility.Visible;
            statusText.Visibility = Visibility.Visible;
            var currentSource = useMirrorNow ? "国内镜像" : "GitHub 直连";
            statusText.Text = $"正在通过{currentSource}下载安装包并校验 SHA-256…";

            _ = Task.Run(async () =>
            {
                try
                {
                    var path = await CoreUpdateService.DownloadInstallerAsync(
                        info,
                        new Progress<double>(p => DispatcherQueue.TryEnqueue(() =>
                        {
                            progressBar.Value = p * 100.0;
                            statusText.Text = $"正在通过 {currentSource} 下载安装包：{p * 100:0}%";
                        })),
                        cts.Token,
                        preferMirror: useMirrorNow,
                        onEndpointChanged: label =>
                        {
                            currentSource = label;
                            DispatcherQueue.TryEnqueue(() => statusText.Text = $"正在连接 {label} 下载安装包…");
                        });
                    if (cts.IsCancellationRequested) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        statusText.Text = "SHA-256 校验通过，正在启动静默安装…";
                        CoreUpdateService.LaunchSilentUpgradeAndExit(path, () => WinUiTrayService.Instance.RequestExit());
                    });
                }
                catch (OperationCanceledException)
                {
                    // 用户取消下载，静默退出
                }
                catch (Exception ex)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        downloading = false;
                        if (mirrorCheck != null) mirrorCheck.IsEnabled = true;
                        statusText.Text = $"下载失败：{ex.Message}（可切换镜像选项后重试或前往 GitHub 下载）";
                        dlg.IsPrimaryButtonEnabled = true;
                        dlg.IsSecondaryButtonEnabled = allowSkip;
                        dlg.CloseButtonText = "以后再说";
                    });
                }
            });
        };

        var res = await WinUiDialogService.ShowAsync(dlg, RootGrid.XamlRoot);
        cts.Cancel();
        if (res == ContentDialogResult.Secondary && allowSkip)
        {
            CoreSvc.Settings.SetSkippedVersion(info.TagName.TrimStart('v', 'V'));
            ShowToast($"已跳过版本 {info.TagName}，自动检查将不再提醒");
        }
    }

    // ---- 1:1 迟滞响应式布局（Compact 68px / Medium-Wide 96px / TabletPortrait 底栏 60px） ----

    private void OnMainContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            if (Math.Abs(_mainContentClip.Rect.Width - e.NewSize.Width) >= 0.5 ||
                Math.Abs(_mainContentClip.Rect.Height - e.NewSize.Height) >= 0.5)
            {
                _mainContentClip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            }
            if (!ReferenceEquals(MainContentGrid.Clip, _mainContentClip))
                MainContentGrid.Clip = _mainContentClip;
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(force: false);
        MoveNavIndicators(animate: false);
        UpdateDragRectangles();
    }

    public void ApplyResponsiveLayout(bool force = false)
    {
        var w = RootGrid.ActualWidth;
        var h = RootGrid.ActualHeight;
        if (w < 100 || h < 100) return;

        var mode = CoreSvc.Settings.TabletMode;
        var nextPosture = WinUiResponsive.ClassifyPosture(w, h, _posture, mode);
        var nextWidthClass = WinUiResponsive.ClassifyWidth(w, _widthClass);

        var postureChanged = force || nextPosture != _posture;
        var widthChanged = force || nextWidthClass != _widthClass;
        _posture = nextPosture;
        _widthClass = nextWidthClass;
        WinUiResponsive.UpdateState(_posture, _widthClass);

        var minW = (mode != TabletMode.Off || IsTabletPortrait) ? TabletPortraitMinWidth : DesktopMinWidth;
        WindowChromeHelper.SetMinDipSize(this, minW, WindowMinHeight);
        if (postureChanged)
        {
            var tablet = IsTabletPortrait;

            NavRail.Visibility = tablet ? Visibility.Collapsed : Visibility.Visible;
            BottomNavBar.Visibility = tablet ? Visibility.Visible : Visibility.Collapsed;
            TabletTopActions.Visibility = tablet ? Visibility.Visible : Visibility.Collapsed;
            UpdateDragRectangles();
        }

        if ((widthChanged || postureChanged) && !IsTabletPortrait)
        {
            var compact = _widthClass == WinUiWidthClass.Compact;
            NavRail.Width = compact ? 68 : 96;
            var labelHeight = compact ? 0.0 : 15.0;
            var labelOpacity = compact ? 0.0 : 1.0;
            var labelMargin = compact ? new Thickness(0) : new Thickness(0, 4, 0, 0);

            foreach (var lbl in new[] { NavLabelHome, NavLabelFollow, NavLabelMine, NavLabelSettings })
            {
                lbl.Height = labelHeight;
                lbl.Opacity = labelOpacity;
                lbl.Margin = labelMargin;
            }
        }
    }

    private FrameworkElement? _headerAction;
    private double _captionDpi;
    private bool _captionPending;

    private void OnHeaderActionSizeChanged(object sender, SizeChangedEventArgs args) => ScheduleCaptionUpdate();

    // 切页时新控件尚未排版。合并同一次布局的变更，避免保留上一页的命中区域。
    private void ScheduleCaptionUpdate()
    {
        if (_captionPending) return;
        _captionPending = DispatcherQueue.TryEnqueue(() =>
        {
            _captionPending = false;
            if (!RootGrid.IsLoaded) return;
            RootGrid.UpdateLayout();
            UpdateDragRectangles();
        });
    }

    private void UpdateDragRectangles()
    {
        _captionDpi = WindowChromeHelper.GetDpiScale(this);
        if (GuideOverlay.Visibility == Visibility.Visible || PartitionScrim.Visibility == Visibility.Visible)
        {
            WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, 0);
            return;
        }
        if (EmbeddedPlayerHost.Visibility == Visibility.Visible && _embeddedPlayer is { } player)
        {
            WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, PlayerView.CaptionHeightDip,
                player.NavigationElement, player.TopActionsElement);
            return;
        }
        var topLevel = EmbeddedHost.Visibility != Visibility.Visible;
        var home = topLevel && _activeNav == 0;
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, CaptionHeightDip,
            WindowButtons, TabletTopActions, NavRail.Visibility == Visibility.Visible ? BrandLogo : null,
            topLevel ? _headerAction : null,
            home ? _homePage.SearchInputElement : topLevel && _activeNav == 5 ? _searchPage?.SearchInputElement : null,
            home ? _homePage.ActionsElement : null);
    }

    public void RefreshFeedMetrics() => _homePage.RefreshMetrics();

    // ---- Toast / 下载浮条 / 主题与装扮刷新 ----

    public void ShowToast(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ToastText.Text = message;
            ToastBanner.Visibility = Visibility.Visible;
            if (_toastTimer == null)
            {
                _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
                _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBanner.Visibility = Visibility.Collapsed; };
            }
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    private void UpdateUnreadBadge()
    {
        var u = CoreMessageUnreadService.Instance;
        var vis = u.HasUnread ? Visibility.Visible : Visibility.Collapsed;
        RailUnreadBadge.Visibility = vis;
        RailUnreadText.Text = u.BadgeText;
        TabletUnreadBadge.Visibility = vis;
        TabletUnreadText.Text = u.BadgeText;
    }

    private void UpdateDownloadBanner()
    {
        var summary = CoreSvc.DownloadProgress.Summary;
        DownloadBanner.Visibility = !string.IsNullOrEmpty(summary) ? Visibility.Visible : Visibility.Collapsed;
        DownloadBannerText.Text = summary;
    }

    private void OnUiScaleChanged(double factor) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            RootGrid.UpdateLayout();
            ApplyResponsiveLayout(force: true);
            MoveNavIndicators(animate: false);
            UpdateDragRectangles();
        });

    private void OnLayoutSettingsChanged() =>
        DispatcherQueue.TryEnqueue(() => ApplyResponsiveLayout(force: true));

    private void UpdateThemeVisuals()
    {
        ++_themeRevision;
        RenderIslands();
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        var glyph = WinUiThemeManager.IsDark ? "\uE706" : "\uE708";
        var tip = WinUiThemeManager.IsDark ? "切换到浅色主题" : "切换到深色主题";
        SidebarThemeGlyph.Text = glyph;
        ToolTipService.SetToolTip(SidebarTheme, tip);
        TabletThemeGlyph.Text = glyph;
        ToolTipService.SetToolTip(TabletThemeButton, tip);

        SyncNavCheckedStates();
        RailSkinSurface.UpdateVisibilityAndInvalidate();
        SharedHeaderSurface.UpdateVisibilityAndInvalidate();
        ContentInkSurface.UpdateVisibilityAndInvalidate();
        EmbeddedHeaderSurface.UpdateVisibilityAndInvalidate();
        BottomNavSkinSurface.UpdateVisibilityAndInvalidate();
    }

    private void UpdateSkinVisuals()
    {
        ++_themeRevision;
        RenderIslands();
        StarPartyWebsite.Visibility = WinUiThemeManager.IsStarParty ? Visibility.Visible : Visibility.Collapsed;
        RailSkinSurface.UpdateVisibilityAndInvalidate();
        SharedHeaderSurface.UpdateVisibilityAndInvalidate();
        ContentInkSurface.UpdateVisibilityAndInvalidate();
        EmbeddedHeaderSurface.UpdateVisibilityAndInvalidate();
        BottomNavSkinSurface.UpdateVisibilityAndInvalidate();
    }

    private void OnMessagesClick(object sender, RoutedEventArgs e) => AppShell.OpenMessages();
    private void OnToggleThemeClick(object sender, RoutedEventArgs e) => WinUiThemeManager.ToggleLightDark();
}
