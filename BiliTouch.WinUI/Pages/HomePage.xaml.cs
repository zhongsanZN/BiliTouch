using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.Utils;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 1:1 复刻原版 WPF Views/Pages/HomePage.xaml/.cs：
/// 68+44=112px 顶栏、分时段问候语、居中可展开双框搜索卡（搜索建议/两列热搜/WrapPanel 历史）、
/// 5 下划线标签 + 20x3 滑动下划线、右上方双皮肤图标按钮、影之刃零书法 Logo、4 视频墙 + 3:4 追番海报墙。
/// </summary>
public sealed partial class HomePage : Page
{
    private const double SearchBoxW = 440;
    private const double SearchCardW = 520;
    private const double BackToTopThreshold = 400;
    private const int HistoryCollapsedLimit = 8;
    private const double BangumiTextAreaHeight = 52;
    private const double CardVerticalMargin = 20;

    internal event Action<BrandCue>? BrandReaction;
    internal event Action? NetworkLoadFailed;

    private int _failureVersion;
    private void ReportNetworkFailure(int tab, string? error)
    {
        if (_activeTab != tab) return;
        _failureVersion++;
        if (BrandSignals.IsNetworkFailure(error)) NetworkLoadFailed?.Invoke();
    }
    private GreetingPeriod? _greeting;
    internal event Action<bool>? SearchInputActivity;
    internal event Action<long>? ScrollActivity;
    internal long LastScrollTick { get; private set; }

    private int _activeTab;
    private bool _syncingTabs;
    private readonly bool[] _tabLoaded = new bool[5];
    private int _popularPage = 1;
    private bool _popularHasMore = true;
    private int _livePage = 1;
    private int _bangumiPage = 1;
    private bool _bangumiLoadingMore;
    private bool _bangumiHasMore = true;

    private bool _searchOpen;
    private bool _searchFocused;
    private bool _explicitSearchFocus;
    private bool _hotLoaded;
    private bool _hotLoading;
    private bool _historyExpanded;
    private List<HotSearchItem> _hotItems = new();
    private CancellationTokenSource? _suggestCts;

    private int _bangumiCols;
    private double _bangumiCoverHeight = 280;
    private readonly HashSet<BangumiCardControl> _realizedBangumiCards = new();

    private readonly ObservableCollection<BangumiItem> _myBangumi = new();
    private readonly ObservableCollection<BangumiItem> _bangumiRecommend = new();
    private WinUiHorizontalSwipe? _tabSwipe;
    private WinUiModuleGestures? _moduleGestures;

    public event Action<FrameworkElement>? PartitionToggleRequested;
    public event Action? WatchLaterRequested;
    public FrameworkElement ActionsElement => HomeActions;
    public WinUiHorizontalSwipe? SwipeHostController => _tabSwipe;
    public FrameworkElement SearchInputElement => SearchInputHost;
    public FrameworkElement PartitionButtonElement => HomePartitionButton;
    public VideoItem? FirstRecommendVideo => RecommendWall.VisibleItems.FirstOrDefault();
    public System.Collections.Generic.IReadOnlyList<VideoItem> RecommendSnapshot => RecommendWall.VisibleItems.ToList();

    public HomePage()
    {
        InitializeComponent();
        IslandMotion.Attach(SearchInputHost, () => App.MainWindow?.SearchTask(SearchKeywordBox.Text));

        MyBangumiRepeater.ItemsSource = _myBangumi;
        BangumiRecommendRepeater.ItemsSource = _bangumiRecommend;
        MyBangumiRepeater.ElementPrepared += OnBangumiElementPrepared;
        MyBangumiRepeater.ElementClearing += OnBangumiElementClearing;
        BangumiRecommendRepeater.ElementPrepared += OnBangumiElementPrepared;
        BangumiRecommendRepeater.ElementClearing += OnBangumiElementClearing;

        RecommendWall.LoadMoreRequested += () => _ = LoadRecommendAsync(reset: false);
        RecommendWall.RetryRequested += () => _ = LoadRecommendAsync(reset: true);
        RecommendWall.ScrollOffsetChanged += offset => { if (_activeTab == 0) UpdateBackToTop(offset); };

        PopularWall.LoadMoreRequested += () => _ = LoadPopularAsync(reset: false);
        PopularWall.RetryRequested += () => _ = LoadPopularAsync(reset: true);
        PopularWall.ScrollOffsetChanged += offset => { if (_activeTab == 1) UpdateBackToTop(offset); };

        RankingWall.RetryRequested += () => _ = LoadRankingAsync();
        RankingWall.ScrollOffsetChanged += offset => { if (_activeTab == 2) UpdateBackToTop(offset); };

        CoreSvc.Session.AccountChanged += (_, _) => CoreHost.PostToUi(() =>
        {
            ++_onAirGeneration;
            OnAirItems.Children.Clear();
            OnAirRow.Visibility = Visibility.Collapsed;
            if (_activeTab == 3) _ = LoadOnAirAsync();
            else _tabLoaded[3] = false;
            ++_myBangumiGeneration;
            _myBangumi.Clear();
            MyBangumiCountText.Text = MyBangumiHint.Text = "";
            MyBangumiRepeater.Visibility = Visibility.Collapsed;
            if (_activeTab == 4) _ = LoadMyBangumiAsync();
            else _tabLoaded[4] = false;
        });
        LiveWall.LoadMoreRequested += () => _ = LoadLiveAsync(reset: false);
        LiveWall.RetryRequested += () => _ = LoadLiveAsync(reset: true);
        LiveWall.ScrollOffsetChanged += offset => { if (_activeTab == 3) UpdateBackToTop(offset); };

        BtnTop.Translation = new Vector3(0, 0, 12);

        // 全站触控手势核心：5 标签页跟手横滑 + 精密触控板双指切页 + 顶部下拉刷新
        _tabSwipe = WinUiHorizontalSwipe.Install(
            TabHost,
            new UIElement[] { RecommendWall, PopularWall, RankingWall, LivePage, BangumiScroll },
            () => _activeTab,
            SelectTab,
            TabsRow,
            OnTabSwipeProgress);

        _moduleGestures = WinUiModuleGestures.Install(
            this,
            TabHost,
            ActiveScrollViewer,
            RefreshAndScrollTopAsync);

        RefreshGreeting();
        RecommendTab.IsChecked = true;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnHomeSizeChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        WinUiThemeManager.SkinChanged -= UpdateSkinVisuals;
        WinUiThemeManager.SkinChanged += UpdateSkinVisuals;
        WinUiThemeManager.ThemeChanged -= UpdateSkinVisuals;
        WinUiThemeManager.ThemeChanged += UpdateSkinVisuals;
        WinUiResponsive.PostureChanged -= OnPostureChanged;
        WinUiResponsive.PostureChanged += OnPostureChanged;
        CoreSvc.SearchHistory.Changed -= OnSearchHistoryChanged;
        CoreSvc.SearchHistory.Changed += OnSearchHistoryChanged;
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingsChanged;
        CoreSvc.Settings.LayoutChanged += OnLayoutSettingsChanged;

        RefreshGreeting();
        UpdateSkinVisuals();
        RelayoutSearchCard();
        RebuildSearchHistoryChips();
        MoveTabIndicator(animate: false);

#if WINDOWS
        // 本地性能探针自带固定内容，避免真实推荐请求和网络图片解码混入采样。
        if (App.LocalPerformanceAudit) return;
#endif
        if (!_tabLoaded[0])
        {
            _tabLoaded[0] = true;
            await LoadRecommendAsync(reset: true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        WinUiThemeManager.SkinChanged -= UpdateSkinVisuals;
        WinUiThemeManager.ThemeChanged -= UpdateSkinVisuals;
        WinUiResponsive.PostureChanged -= OnPostureChanged;
        CoreSvc.SearchHistory.Changed -= OnSearchHistoryChanged;
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingsChanged;
    }

    private void OnHomeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RelayoutSearchCard();
        MoveTabIndicator(animate: false);
    }

    private void OnPostureChanged() =>
        DispatcherQueue.TryEnqueue(() =>
        {
            RelayoutSearchCard();
            RefreshMetrics();
        });

    private void OnLayoutSettingsChanged() =>
        DispatcherQueue.TryEnqueue(RefreshMetrics);

    private void OnSearchHistoryChanged() =>
        DispatcherQueue.TryEnqueue(RebuildSearchHistoryChips);

    public void RefreshMetrics()
    {
        RecommendWall.RefreshLayoutMetrics();
        PopularWall.RefreshLayoutMetrics();
        RankingWall.RefreshLayoutMetrics();
        LiveWall.RefreshLayoutMetrics();
        UpdateBangumiGridColumns(BangumiScroll.ActualWidth);
        RelayoutSearchCard();
        MoveTabIndicator(animate: false);
    }

    private void UpdateSkinVisuals()
    {
        PhantomHomeLogo.UpdateVisibilityAndInvalidate();

        // 1:1 复刻 WPF HomePartitionButton 触发器：
        // 开启皮肤时按钮背景变透明；星引擎派对下图标放大到 42x42，默认/影之刃零为 20x20
        var skinOn = WinUiThemeManager.IsSkinEnabled;
        HomePartitionButton.Background = skinOn
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;

        var puzzleSize = WinUiThemeManager.UsesLargePuzzleArt ? 42.0 : 20.0;
        PartitionIcon.Width = puzzleSize;
        PartitionIcon.Height = puzzleSize;
        PartitionIcon.Refresh();
        RefreshSkinGlyph.Refresh();
    }

    internal void RefreshGreeting()
    {
        var period = GreetingPeriod.At(DateTime.Now);
        if (_greeting == period) return;
        _greeting = period;
        GreetingText.Text = period.Text;
        // 在同一时段保留原来的文字表情，窗口反复激活时不闪换。
        string[] faces = period.Clip switch
        {
            BrandClip.Arrive => ["(｡･ω･｡)", "(＾▽＾)", "(・ω・)"],
            BrandClip.Lunch => ["(￣▽￣)", "(＾ω＾)", "(・ω・)"],
            BrandClip.Drink => ["(´・ω・`)", "(・ω・)ノ", "(￣ω￣)"],
            BrandClip.Rose => ["(￣▽￣)ノ", "(・ω・)ﾉ", "(＾▽＾)"],
            _ => ["(。-ω-)zzz", "(-ω-)zZ", "(´-ω-`)"]
        };
        GreetingFaceText.Text = faces[Random.Shared.Next(faces.Length)];
    }

    // ---- 标签切换与 20x3 滑动下划线 ----

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SelectTab(idx);
    }

    public void SelectTab(int index)
    {
        _activeTab = Math.Clamp(index, 0, 4);
        CloseSearchOverlay();

        RadioButton[] tabs = [RecommendTab, PopularTab, RankingTab, LiveTab, BangumiTab];
        _syncingTabs = true;
        try
        {
            if (tabs[_activeTab].IsChecked != true)
                tabs[_activeTab].IsChecked = true;
        }
        finally
        {
            _syncingTabs = false;
        }

        // 从其他一级页直接跳到追番时，先让已有的指示条布局更新恢复分页器视口。
        MoveTabIndicator(animate: true);
        // 挂载 WinUiHorizontalSwipe 后由分页器统一管理相邻页可见性，禁止先 Collapse 再 Visible 导致布局抖动与焦点外泄至搜索框
        if (_tabSwipe != null)
        {
            _tabSwipe.SyncSelectedIndex(_activeTab);
        }
        else
        {
            RecommendWall.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            PopularWall.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            RankingWall.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
            LivePage.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;
            BangumiScroll.Visibility = _activeTab == 4 ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateBackToTop(ActiveScrollOffset());

        if (_activeTab == 4)
            UpdateBangumiGridColumns(BangumiScroll.ActualWidth);

        if (!_tabLoaded[_activeTab])
        {
            _tabLoaded[_activeTab] = true;
            _ = RefreshActiveTabAsync();
        }
    }

    public async Task EnsureTabLoadedForAuditAsync(int tabIndex)
    {
        if (tabIndex is < 0 or > 4 || _tabLoaded[tabIndex]) return;
        _tabLoaded[tabIndex] = true;
        var prev = _activeTab;
        _activeTab = tabIndex;
        try { await RefreshActiveTabAsync(); }
        finally { _activeTab = prev; }
    }

    public void PreviewTabSwipeForAudit(double pagePosition) => _tabSwipe?.PreviewOffsetForAudit(pagePosition);
    public void ResetTabSwipeForAudit() => _tabSwipe?.SyncSelectedIndex(_activeTab, animate: false);

    private void MoveTabIndicator(bool animate)
    {
        RadioButton[] tabs = [RecommendTab, PopularTab, RankingTab, LiveTab, BangumiTab];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabsRow, animate);
    }

    private void OnTabSwipeProgress(int fromIdx, int toIdx, double fraction)
    {
        if (fraction > 0.08 && toIdx is >= 0 and <= 4 && !_tabLoaded[toIdx])
        {
            _tabLoaded[toIdx] = true;
            _ = toIdx switch
            {
                0 => LoadRecommendAsync(reset: true),
                1 => LoadPopularAsync(reset: true),
                2 => LoadRankingAsync(),
                3 => LoadLiveAsync(reset: true),
                _ => LoadBangumiAsync(reset: true)
            };
        }
        RadioButton[] tabs = [RecommendTab, PopularTab, RankingTab, LiveTab, BangumiTab];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabsRow, fraction);
    }

    private ScrollViewer? ActiveScrollViewer() => _activeTab switch
    {
        0 => RecommendWall.InnerScrollViewer,
        1 => PopularWall.InnerScrollViewer,
        2 => RankingWall.InnerScrollViewer,
        3 => LiveWall.InnerScrollViewer,
        _ => BangumiScroll
    };

    public void ScrollToTopOrRefresh()
    {
        if (ActiveScrollOffset() > 8) OnBackToTopClick(this, new RoutedEventArgs());
        else _ = RefreshAndScrollTopAsync();
    }

    private double ActiveScrollOffset() => _activeTab switch
    {
        0 => RecommendWall.VerticalOffset,
        1 => PopularWall.VerticalOffset,
        2 => RankingWall.VerticalOffset,
        3 => LiveWall.VerticalOffset,
        _ => BangumiScroll.VerticalOffset
    };

    private void UpdateBackToTop(double offset)
    {
        LastScrollTick = Environment.TickCount64;
        ScrollActivity?.Invoke(LastScrollTick);
        var show = offset > BackToTopThreshold;
        if (BtnTop.IsHitTestVisible == show) return;
        BtnTop.Opacity = show ? 1.0 : 0.0;
        BtnTop.IsHitTestVisible = show;
    }

    private void OnBackToTopClick(object sender, RoutedEventArgs e)
    {
        switch (_activeTab)
        {
            case 0: RecommendWall.ScrollToTop(); break;
            case 1: PopularWall.ScrollToTop(); break;
            case 2: RankingWall.ScrollToTop(); break;
            case 3: LiveWall.ScrollToTop(); break;
            default: BangumiScroll.ChangeView(null, 0, null); break;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshAndScrollTopAsync();
    private void OnPartitionClick(object sender, RoutedEventArgs e) => PartitionToggleRequested?.Invoke(HomePartitionButton);
    private void OnWatchLaterClick(object sender, RoutedEventArgs e) => WatchLaterRequested?.Invoke();

    private async Task RefreshAndScrollTopAsync()
    {
        var tab = _activeTab;
        var version = _failureVersion;
        await RefreshActiveTabAsync();
        if (tab != _activeTab) return;
        if (version == _failureVersion) BrandReaction?.Invoke(BrandCue.Refresh);
        OnBackToTopClick(this, new RoutedEventArgs());
    }

    public Task RefreshActiveTabAsync() => _activeTab switch
    {
        0 => LoadRecommendAsync(reset: true),
        1 => LoadPopularAsync(reset: true),
        2 => LoadRankingAsync(),
        3 => LoadLiveAsync(reset: true),
        _ => LoadBangumiAsync(reset: true)
    };

    // ---- 5 个标签页数据拉取 ----

    private int _recommendGen, _popularGen, _rankingGen;

    private async Task LoadRecommendAsync(bool reset)
    {
        if (!reset && RecommendWall.IsBusy) return;
        var myGen = reset ? ++_recommendGen : _recommendGen;
        if (reset) RecommendWall.ShowLoading("加载中…");
        else RecommendWall.SetLoadingMore(true);

        var (ok, err, items) = await CoreSvc.Api.GetRecommendAsync(reset: reset);
        if (myGen != _recommendGen) return;
        RecommendWall.SetLoadingMore(false);

        if (!ok || items == null || items.Count == 0)
        {
            if (reset)
            {
                if (!ok) ReportNetworkFailure(0, err);
                RecommendWall.ShowErrorBanner(err ?? "加载失败，请重试", "重试", false, () => _ = LoadRecommendAsync(reset: true));
            }
            return;
        }

        if (reset) RecommendWall.SetItems(items);
        else RecommendWall.AppendItems(items);
    }

    private async Task LoadPopularAsync(bool reset)
    {
        if (!reset && PopularWall.IsBusy) return;
        var myGen = reset ? ++_popularGen : _popularGen;
        if (!reset && !_popularHasMore) return;

        if (reset)
        {
            _popularPage = 1;
            _popularHasMore = true;
            PopularWall.ShowLoading("加载中…");
        }
        else
        {
            PopularWall.SetLoadingMore(true);
        }

        var (ok, err, items) = await CoreSvc.Api.GetPopularAsync(_popularPage);
        if (myGen != _popularGen) return;
        PopularWall.SetLoadingMore(false);

        if (!ok || items == null || items.Count == 0)
        {
            if (reset)
            {
                if (!ok) ReportNetworkFailure(1, err);
                PopularWall.ShowErrorBanner(err ?? "热门视频加载失败", "重试", false, () => _ = LoadPopularAsync(reset: true));
            }
            else
            {
                _popularHasMore = false;
                PopularWall.SetLoadingMore(false, "已经到底啦");
            }
            return;
        }

        _popularPage++;
        if (items.Count < 20)
        {
            _popularHasMore = false;
            PopularWall.SetLoadingMore(false, "已经到底啦");
        }

        if (reset) PopularWall.SetItems(items);
        else PopularWall.AppendItems(items);
    }

    private async Task LoadRankingAsync()
    {
        var generation = ++_rankingGen;
        RankingWall.ShowLoading("加载中…");
        var (ok, err, items) = await CoreSvc.Api.GetRegionRankAsync(0);
        if (generation != _rankingGen) return;
        if (!ok || items == null || items.Count == 0)
        {
            if (!ok) ReportNetworkFailure(2, err);
            RankingWall.ShowErrorBanner(
                err ?? "排行榜接口暂时受限，可打开网页版查看",
                "打开网页版排行榜",
                accentAction: true,
                onAction: () => AppShell.OpenBrowser("https://www.bilibili.com/v/popular/rank/all", "排行榜 - 网页版"));
            return;
        }
        RankingWall.SetItems(items);
    }

    private bool _liveHasMore = true;
    private int _liveGen;

    private int _onAirGeneration;
    private async Task LoadOnAirAsync()
    {
        var generation = ++_onAirGeneration;
        var account = CoreSvc.Session.CaptureAccount();
        if (!CoreSvc.Session.HasLogin) return;
        try
        {
            var (ok, _, lives) = await CoreSvc.Api.GetFollowingLiveAsync();
            if (generation != _onAirGeneration || !account.IsCurrent) return;
            var count = FollowingLiveStrip.Populate(OnAirItems, ok ? lives : null, compact: true);
            OnAirRow.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private async Task LoadLiveAsync(bool reset)
    {
        if (!reset && LiveWall.IsBusy) return;
        if (!reset && !_liveHasMore) return;
        var myGen = reset ? ++_liveGen : _liveGen;
        if (reset)
        {
            _livePage = 1;
            _liveHasMore = true;
            _ = LoadOnAirAsync();
            LiveWall.ShowLoading("加载中…");
        }
        else
        {
            LiveWall.SetLoadingMore(true);
        }

        var (ok, err, items) = await CoreSvc.Api.GetLiveListAsync(_livePage);
        if (myGen != _liveGen) return;
        LiveWall.SetLoadingMore(false);

        if (!ok || items == null || items.Count == 0)
        {
            if (reset)
            {
                if (!ok) ReportNetworkFailure(3, err);
                LiveWall.ShowErrorBanner(err ?? "直播列表加载失败", "重试", false, () => _ = LoadLiveAsync(reset: true));
            }
            else
                _liveHasMore = false;
            return;
        }

        _livePage++;
        if (reset) LiveWall.SetItems(items);
        else LiveWall.AppendItems(items);
    }

    // ---- 追番两段 3:4 海报墙 ----

    private void OnBangumiElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is BangumiCardControl card)
        {
            _realizedBangumiCards.Add(card);
            card.CoverHeight = _bangumiCoverHeight;
        }
    }

    private void OnBangumiElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is BangumiCardControl card)
            _realizedBangumiCards.Remove(card);
    }

    private void OnBangumiSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateBangumiGridColumns(e.NewSize.Width);

    private void UpdateBangumiGridColumns(double viewportWidth)
    {
        if (viewportWidth < 120) return;

        var pad = BangumiInnerStack.Padding;
        var avail = Math.Max(180.0, viewportWidth - pad.Left - pad.Right);
        var (cols, slotW, _, coverH) = WinUiCardWall.Compute(avail, _bangumiCols, WinUiResponsive.CurrentPosture, 0.75);
        _bangumiCols = cols;
        _bangumiCoverHeight = coverH;

        var slotH = coverH + BangumiTextAreaHeight + CardVerticalMargin;
        foreach (var layout in new[] { MyBangumiLayout, BangumiRecommendLayout })
        {
            layout.MinColumnSpacing = 0;
            layout.MinRowSpacing = 0;
            layout.MaximumRowsOrColumns = cols;
            layout.MinItemWidth = slotW;
            layout.MinItemHeight = slotH;
        }

        foreach (var card in _realizedBangumiCards)
            card.CoverHeight = coverH;
    }

    private void OnBangumiScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_activeTab == 4) UpdateBackToTop(BangumiScroll.VerticalOffset);

        if (!_bangumiLoadingMore && _bangumiHasMore &&
            BangumiScroll.ScrollableHeight > 80 &&
            BangumiScroll.VerticalOffset >= BangumiScroll.ScrollableHeight - 240)
        {
            _ = LoadBangumiAsync(reset: false);
        }
    }

    private int _myBangumiGeneration;

    private async Task LoadMyBangumiAsync()
    {
        var generation = ++_myBangumiGeneration;
        var account = CoreSvc.Session.CaptureAccount();
        if (CoreSvc.Session.HasLogin && long.TryParse(CoreSvc.Session.Current.DedeUserID, out var mid) && mid > 0)
        {
            if (_myBangumi.Count == 0)
            {
                MyBangumiHint.Text = "正在加载我的追番…";
                MyBangumiHint.Visibility = Visibility.Visible;
            }
            var mine = await CoreSvc.Api.GetMyBangumiAsync(mid, 1, 20);
            if (generation != _myBangumiGeneration || !account.IsCurrent) return;
            if (mine.ok && mine.items != null)
            {
                _myBangumi.Clear();
                foreach (var it in mine.items) _myBangumi.Add(it);
            }
            MyBangumiHint.Text = !mine.ok ? "我的追番加载失败，下拉重试" :
                _myBangumi.Count == 0 ? "还没有追番哦，去下面挑几部吧" : "";
        }
        else
        {
            _myBangumi.Clear();
            MyBangumiHint.Text = "登录后可查看你的追番列表";
        }
        MyBangumiCountText.Text = _myBangumi.Count > 0 ? $"{_myBangumi.Count}" : "";
        MyBangumiHint.Visibility = !string.IsNullOrEmpty(MyBangumiHint.Text) ? Visibility.Visible : Visibility.Collapsed;
        MyBangumiRepeater.Visibility = _myBangumi.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateBangumiGridColumns(BangumiScroll.ActualWidth);
    }

    private async Task LoadBangumiAsync(bool reset)
    {
        if (_bangumiLoadingMore) return;
        _bangumiLoadingMore = true;

        BangumiLoadingPanel.Visibility = Visibility.Visible;
        BangumiLoadingRing.IsActive = true;
        if (reset)
        {
            BangumiErrorBanner.Visibility = Visibility.Collapsed;
            _bangumiPage = 1;
            _bangumiHasMore = true;
            _bangumiRecommend.Clear();
            _ = LoadMyBangumiAsync();
        }

        try
        {
            var rec = await CoreSvc.Api.GetBangumiRecommendAsync(_bangumiPage, 36);
            if (!rec.ok || rec.items == null || rec.items.Count == 0)
            {
                if (reset && _bangumiRecommend.Count == 0)
                {
                    if (!rec.ok) ReportNetworkFailure(4, rec.err);
                    BangumiErrorText.Text = rec.err ?? "番剧推荐加载失败";
                    BangumiErrorBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    _bangumiHasMore = false;
                }
                return;
            }

            // 1:1 复刻 WPF：日番与国创统一合并进「番剧推荐」连续流
            var seen = new HashSet<long>(_bangumiRecommend.Select(x => x.SeasonId));
            var added = 0;
            foreach (var it in rec.items)
            {
                if (it.SeasonId > 0 && !seen.Add(it.SeasonId)) continue;
                _bangumiRecommend.Add(it);
                added++;
            }

            _bangumiHasMore = added > 0 && rec.hasNext;
            if (added > 0) _bangumiPage++;

            BangumiRecommendCountText.Text = _bangumiRecommend.Count > 0 ? $"{_bangumiRecommend.Count}" : "";
            BangumiRecommendRepeater.Visibility = _bangumiRecommend.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateBangumiGridColumns(BangumiScroll.ActualWidth);
        }
        finally
        {
            _bangumiLoadingMore = false;
            BangumiLoadingRing.IsActive = false;
            BangumiLoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    // ---- 1:1 顶部居中可展开搜索卡（440 -> 520 + 独立内容框 + 搜索建议 + 两列热搜 + 历史胶囊） ----

    private double EffectiveSearchBoxW()
    {
        var w = ActualWidth;
        if (double.IsNaN(w) || w <= 0) return SearchBoxW;
        if (WinUiResponsive.CurrentPosture == WinUiLayoutPosture.TabletPortrait)
            return Math.Clamp(w - 108 - 224, 150, 380);
        // 居中时两侧各预留 24 + 3 × 44 + 2 × 8 + 8 DIP，避免遮住稍后再看。
        return Math.Clamp(w - 360, 170, SearchBoxW);
    }

    private double EffectiveSearchCardW()
    {
        var w = ActualWidth;
        if (double.IsNaN(w) || w <= 0 || w >= 600) return SearchCardW;
        return Math.Clamp(w - 32, 260, SearchCardW);
    }

    private void RelayoutSearchCard()
    {
        var tablet = WinUiResponsive.CurrentPosture == WinUiLayoutPosture.TabletPortrait;
        var narrow = ActualWidth > 0 && ActualWidth < 920;
        TabsRow.Margin = new Thickness(ActualWidth < 504 ? 8 : 24, 0, 24, 0);
        HomeGreetingPanel.Visibility = tablet || narrow ? Visibility.Collapsed : Visibility.Visible;

        if (!_searchOpen)
        {
            var boxW = EffectiveSearchBoxW();
            if (Math.Abs(SearchCard.Width - boxW) > 0.5) SearchCard.Width = boxW;
            if (tablet)
            {
                SearchCard.HorizontalAlignment = HorizontalAlignment.Left;
                SearchCard.Margin = new Thickness(108, 12, 0, 0);
            }
            else
            {
                SearchCard.HorizontalAlignment = HorizontalAlignment.Center;
                SearchCard.Margin = new Thickness(0, 16, 0, 0);
            }
        }
        else
        {
            var cardW = EffectiveSearchCardW();
            if (Math.Abs(SearchCard.Width - cardW) > 0.5) SearchCard.Width = cardW;
            SearchCard.HorizontalAlignment = HorizontalAlignment.Center;
            SearchCard.Margin = new Thickness(0, 16, 0, 0);
        }
    }

    public bool IsSearchOverlayOpen => _searchOpen;

    internal void FocusIslandSearch()
    {
        _ = OpenSearchOverlayAsync();
        FocusSearchBoxExplicitly();
    }

    public async Task OpenSearchOverlayAsync()
    {
        if (_searchOpen) return;
        _searchOpen = true;
        SearchInputActivity?.Invoke(false);

        SearchScrim.Visibility = Visibility.Visible;
        SearchCard.HorizontalAlignment = HorizontalAlignment.Center;
        SearchCard.Margin = new Thickness(0, 16, 0, 0);
        SearchCard.Width = EffectiveSearchCardW();

        SearchInputRing.Opacity = 1;
        RefreshSearchPlaceholder();
        RebuildSearchHistoryChips();
        SyncSearchDropdownMode();

        if (string.IsNullOrWhiteSpace(SearchKeywordBox.Text))
            await EnsureHotSearchLoadedAsync();
        else
            _ = TriggerSuggestionsForCurrentTextAsync();
    }

    private void SyncSearchDropdownMode()
    {
        if (!_searchOpen) return;
        var typing = !string.IsNullOrWhiteSpace(SearchKeywordBox.Text);
        if (typing)
        {
            // 输入关键词时隐藏热搜榜与历史词条，只保留与当前输入相关的联想建议，避免多余文字分散注意力
            HotSearchSection.Visibility = Visibility.Collapsed;
            HistorySection.Visibility = Visibility.Collapsed;
            HistoryDivider.Visibility = Visibility.Collapsed;
            SuggestionsDivider.Visibility = Visibility.Collapsed;

            var hasSuggestions = SuggestionsList.Children.Count > 0;
            SuggestionsSection.Visibility = hasSuggestions ? Visibility.Visible : Visibility.Collapsed;
            SearchContentBox.Visibility = hasSuggestions ? Visibility.Visible : Visibility.Collapsed;
            SearchContentBox.Opacity = hasSuggestions ? 1 : 0;
        }
        else
        {
            SuggestionsSection.Visibility = Visibility.Collapsed;
            SuggestionsDivider.Visibility = Visibility.Collapsed;
            HotSearchSection.Visibility = Visibility.Visible;
            var hasHistory = CoreSvc.SearchHistory.Items.Count > 0;
            HistorySection.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            HistoryDivider.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            SearchContentBox.Visibility = Visibility.Visible;
            SearchContentBox.Opacity = 1;
        }
    }

    public void CloseSearchOverlay()
    {
        if (!_searchOpen) return;
        _searchOpen = false;
        SearchInputActivity?.Invoke(false);
        _searchFocused = false;

        SearchScrim.Visibility = Visibility.Collapsed;
        SearchContentBox.Opacity = 0;
        SearchContentBox.Visibility = Visibility.Collapsed;
        SearchInputRing.Opacity = 0;
        RelayoutSearchCard();
        RefreshSearchPlaceholder();

        // 关闭搜索卡时主动迁出输入框焦点，防止光标/平板软键盘残留以及后续切页误重开
        RadioButton[] tabs = [RecommendTab, PopularTab, RankingTab, LiveTab, BangumiTab];
        WinUiHorizontalSwipe.EvacuateFocusFrom(SearchCard, tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)]);
    }

    private void RefreshSearchPlaceholder()
    {
        var visible = string.IsNullOrEmpty(SearchKeywordBox.Text) && !_searchFocused && !_searchOpen;
        SearchPlaceholder.Opacity = visible ? 1.0 : 0.0;
    }

    private void FocusSearchBoxExplicitly()
    {
        _explicitSearchFocus = true;
        try { SearchKeywordBox.Focus(FocusState.Programmatic); }
        finally { _explicitSearchFocus = false; }
    }

    private void OnSearchInputPointerEntered(object sender, PointerRoutedEventArgs e) => SearchCardBgHover.Opacity = 1;
    private void OnSearchInputPointerExited(object sender, PointerRoutedEventArgs e) => SearchCardBgHover.Opacity = 0;

    private void OnSearchInputTapped(object sender, TappedRoutedEventArgs e)
    {
        if (WinUiHorizontalSwipe.ShouldSuppressTap) return;
        if (!_searchOpen)
        {
            _ = OpenSearchOverlayAsync();
            FocusSearchBoxExplicitly();
        }
    }

    private void OnSearchKeywordGettingFocus(object sender, GettingFocusEventArgs e)
    {
        if (_searchOpen || _explicitSearchFocus) return;

        // 拦截横滑翻页、邻页隐藏或其他控件 Collapse 触发的 FocusManager 自动焦点顺延，杜绝滑动误弹搜索栏与软键盘
        var isDirectPointer = e.InputDevice is FocusInputDeviceKind.Mouse or FocusInputDeviceKind.Touch or FocusInputDeviceKind.Pen
            && e.Direction == FocusNavigationDirection.None;
        var isIntentionalKeyboard = e.InputDevice == FocusInputDeviceKind.Keyboard
            && !WinUiHorizontalSwipe.IsTabVisibilityTransitioning
            && !WinUiHorizontalSwipe.AnyTouchHorizontalActive;

        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive
            || WinUiHorizontalSwipe.ShouldSuppressTap
            || WinUiHorizontalSwipe.IsTabVisibilityTransitioning
            || (!isDirectPointer && !isIntentionalKeyboard))
        {
            e.TryCancel();
        }
    }

    private void OnSearchKeywordGotFocus(object sender, RoutedEventArgs e)
    {
        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive
            || WinUiHorizontalSwipe.ShouldSuppressTap
            || WinUiHorizontalSwipe.IsTabVisibilityTransitioning)
            return;
        if (SearchKeywordBox.FocusState != FocusState.Pointer && SearchKeywordBox.FocusState != FocusState.Keyboard && !_searchOpen && !_explicitSearchFocus)
            return;
        _searchFocused = true;
        SearchInputRing.Opacity = 1;
        RefreshSearchPlaceholder();
        if (!_searchOpen)
            _ = OpenSearchOverlayAsync();
    }

    private void OnSearchKeywordLostFocus(object sender, RoutedEventArgs e)
    {
        _searchFocused = false;
        SearchInputActivity?.Invoke(false);
        if (!_searchOpen) SearchInputRing.Opacity = 0;
        RefreshSearchPlaceholder();
    }

    private void OnSearchScrimPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        CloseSearchOverlay();
    }

    private void OnSearchCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _searchOpen)
        {
            e.Handled = true;
            CloseSearchOverlay();
        }
    }

    private void OnSearchKeywordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            SubmitSearchText(SearchKeywordBox.Text);
        }
        else if (e.Key == VirtualKey.Escape && _searchOpen)
        {
            e.Handled = true;
            CloseSearchOverlay();
        }
    }

    private void OnSearchGoClick(object sender, RoutedEventArgs e)
    {
        if (!_searchOpen)
        {
            _ = OpenSearchOverlayAsync();
            FocusSearchBoxExplicitly();
            return;
        }
        SubmitSearchText(SearchKeywordBox.Text);
    }

    private async void OnSearchKeywordTextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshSearchPlaceholder();
        var text = SearchKeywordBox.Text.Trim();
        SearchInputActivity?.Invoke(_searchOpen && _searchFocused && text.Length != 0);
        _suggestCts?.Cancel();

        if (string.IsNullOrEmpty(text))
        {
            SuggestionsList.Children.Clear();
            SuggestionsSection.Visibility = Visibility.Collapsed;
            SyncSearchDropdownMode();
            if (_searchOpen) _ = EnsureHotSearchLoadedAsync();
            return;
        }

        // 打字瞬间立即收起热搜榜与历史，保持专注
        SyncSearchDropdownMode();
        await TriggerSuggestionsForCurrentTextAsync();
    }

    private async Task TriggerSuggestionsForCurrentTextAsync()
    {
        var text = SearchKeywordBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;

        _suggestCts?.Cancel();
        _suggestCts = new CancellationTokenSource();
        var ct = _suggestCts.Token;
        try
        {
            await Task.Delay(160, ct);
            var list = await CoreSvc.Api.GetSearchSuggestionsAsync(text, ct);
            if (ct.IsCancellationRequested || !string.Equals(SearchKeywordBox.Text.Trim(), text, StringComparison.Ordinal))
                return;
            RebuildSuggestions(list);
        }
        catch { }
    }

    private void RebuildSuggestions(IReadOnlyList<string>? list)
    {
        SuggestionsList.Children.Clear();
        if (list == null || list.Count == 0)
        {
            SuggestionsSection.Visibility = Visibility.Collapsed;
            SyncSearchDropdownMode();
            return;
        }

        foreach (var s in list.Take(8))
        {
            var term = s;
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = "\uE721",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
            });
            sp.Children.Add(new TextBlock
            {
                Text = term,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
            });

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 2),
                Content = sp
            };
            btn.Click += (_, _) =>
            {
                SearchKeywordBox.Text = term;
                SubmitSearchText(term);
            };
            SuggestionsList.Children.Add(btn);
        }

        SuggestionsSection.Visibility = Visibility.Visible;
        SyncSearchDropdownMode();
    }

    private async Task EnsureHotSearchLoadedAsync()
    {
        if (_hotLoaded || _hotLoading) return;
        _hotLoading = true;
        HotLoadingPanel.Visibility = Visibility.Visible;
        HotLoadingRing.IsActive = true;
        HotErrorText.Visibility = Visibility.Collapsed;

        try
        {
            var (ok, err, items) = await CoreSvc.Api.GetHotSearchAsync(10);
            if (!ok || items == null || items.Count == 0)
            {
                HotErrorText.Text = err ?? "暂时无法获取热搜";
                HotErrorText.Visibility = Visibility.Visible;
                HotGrid.Visibility = Visibility.Collapsed;
                return;
            }

            _hotLoaded = true;
            _hotItems = items;
            RebuildHotSearchColumns();
        }
        finally
        {
            _hotLoading = false;
            HotLoadingRing.IsActive = false;
            HotLoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildHotSearchColumns()
    {
        HotLeftPanel.Children.Clear();
        HotRightPanel.Children.Clear();

        for (var i = 0; i < _hotItems.Count && i < 10; i++)
        {
            var item = _hotItems[i];
            var rank = item.Rank > 0 ? item.Rank : i + 1;
            var row = BuildHotSearchRow(item, rank);
            if (i < 5) HotLeftPanel.Children.Add(row);
            else HotRightPanel.Children.Add(row);
        }

        HotGrid.Visibility = _hotItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border BuildHotSearchRow(HotSearchItem item, int rank)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var rankText = new TextBlock
        {
            Text = rank.ToString(),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources[rank <= 3 ? "BiliAccentTextBrush" : "BiliTextSecondaryBrush"] as Brush
        };
        Grid.SetColumn(rankText, 0);
        grid.Children.Add(rankText);

        var nameText = new TextBlock
        {
            Text = item.ShowName,
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        };
        Grid.SetColumn(nameText, 1);
        grid.Children.Add(nameText);

        if (item.HasBadge)
        {
            var badgeBrushKey = item.Badge switch
            {
                "热" => "BiliHotBadgeHotBrush",
                "独家" => "BiliHotBadgeExclusiveBrush",
                _ => "BiliHotBadgeNewBrush"
            };
            var badge = new Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Application.Current.Resources[badgeBrushKey] as Brush,
                Child = new TextBlock
                {
                    Text = item.Badge,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
                }
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var row = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0, 4, 0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = grid
        };
        ToolTipService.SetToolTip(row, item.ShowName);
        row.PointerEntered += (_, _) => row.Background = Application.Current.Resources["BiliControlFillHoverBrush"] as Brush;
        row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var kw = item.Keyword;
        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            SubmitSearchText(kw);
        };
        return row;
    }

    private void RebuildSearchHistoryChips()
    {
        HistoryWrap.Children.Clear();
        var all = CoreSvc.SearchHistory.Items;
        var hasHistory = all.Count > 0;
        HistoryDivider.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        HistorySection.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        if (!hasHistory) return;

        var shown = _historyExpanded ? all : all.Take(HistoryCollapsedLimit);
        var chipStyle = Application.Current.Resources["BiliTagChipStyle"] as Style;

        foreach (var term in shown)
        {
            var kw = term;
            var btn = new Button
            {
                Content = kw,
                Style = chipStyle,
                MaxWidth = 200
            };
            ToolTipService.SetToolTip(btn, kw);
            btn.Click += (_, _) => SubmitSearchText(kw);
            HistoryWrap.Children.Add(btn);
        }

        var canExpand = all.Count > HistoryCollapsedLimit;
        BtnToggleHistory.Visibility = canExpand ? Visibility.Visible : Visibility.Collapsed;
        HistoryExpandLabel.Text = _historyExpanded ? "收起" : "展开更多";
        HistoryExpandGlyph.Text = _historyExpanded ? "\uE70E" : "\uE70D";
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        CoreSvc.SearchHistory.Clear();
        _historyExpanded = false;
        RebuildSearchHistoryChips();
    }

    private void OnToggleHistoryExpandClick(object sender, RoutedEventArgs e)
    {
        _historyExpanded = !_historyExpanded;
        RebuildSearchHistoryChips();
    }

    private void SubmitSearchText(string? raw) => _ = SubmitSearchTextAsync(raw);

    private async Task SubmitSearchTextAsync(string? raw)
    {
        var text = (raw ?? "").Trim();
        CloseSearchOverlay();
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            if (await BiliLinkRouter.TryOpenAsync(text))
            {
                CoreSvc.SearchHistory.Add(text);
                return;
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }

        CoreSvc.SearchHistory.Add(text);
        SearchKeywordBox.Text = text;
        AppShell.OpenSearch(text);
    }

    public static string? FindLocalProbeVideo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; dir != null && i < 10; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "artifacts", "vmem-probe", "motion-1080.mp4");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
