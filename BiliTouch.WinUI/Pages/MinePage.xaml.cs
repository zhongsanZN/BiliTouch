using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace BiliTouch.WinUI.Pages;

public sealed partial class MinePage : Page
{

    private int _activeTab;
    private readonly bool[] _tabLoaded = new bool[5];
    private int _historyPage = 1;
    private readonly List<VideoItem> _allHistory = new();
    private List<FavFolder> _favFolders = new();
    private long _selectedFolderId;
    private int _favPage = 1;

    // 个人主页状态（1:1 复刻 WPF PersonalHomeViewModel）
    private long _myMid;
    private string _myName = "";
    private int _myVideosPage;
    private bool _myVideosHasMore = true;
    private bool _overviewLoading;
    private int _overviewCols;
    private double _overviewCoverH = 132.0;
    private readonly ObservableCollection<VideoItem> _myVideos = new();
    private readonly HashSet<VideoCardControl> _realizedMyCards = new();
    private bool _syncingTabs;

    // 离线缓存两级分组 + 批量管理状态（1:1 复刻 WPF CacheViewModel）
    private sealed record CacheGroup(string Key, string Title, string Author, string Cover, List<OfflineEntry> Episodes)
    {
        public OfflineEntry Primary => Episodes[0];
        public bool IsMulti => Episodes.Count > 1;
        public long TotalBytes => Episodes.Sum(e => Math.Max(e.Done, e.Total));
        public string BadgeText => IsMulti ? $"合集 · {Episodes.Count} 集" : Primary.DurationText;
        public string PreviewText => IsMulti
            ? $"共 {Episodes.Count} 集 · {ByteSize.Format(TotalBytes)} · {Primary.DisplayPartTitle}"
            : (!string.IsNullOrEmpty(Primary.PartTitle) && !string.Equals(Primary.PartTitle, Primary.Title, StringComparison.Ordinal)
                ? $"{Primary.PartTitle} · {Primary.StatusText}"
                : Primary.StatusText);
        public string DetailSummary => $"{(string.IsNullOrWhiteSpace(Author) ? "离线视频" : Author)} · 共 {Episodes.Count} 集 · {ByteSize.Format(TotalBytes)}";
        public string ActionText => IsMulti ? "查看分集" : Primary.ActionText;
    }

    private bool _cacheCompletedTab = true;
    private bool _cacheEditMode;
    private string? _selectedCacheGroupKey;
    private int _cacheGridCols = 2;
    private List<OfflineEntry>? _auditCacheOverride;
    private DispatcherTimer? _cacheProgressTimer;

    private WinUiHorizontalSwipe? _swipe;
    private WinUiModuleGestures? _gestures;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;

    public MinePage()
    {
        InitializeComponent();
        void Dock(FrameworkElement tab, int index, string title)
        {
            IslandTask? CreateTask()
            {
                var folder = index == 2 ? _selectedFolderId : 0;
                var offset = index == _activeTab ? GetActiveScrollViewer()?.VerticalOffset : null;
                var name = folder > 0 ? _favFolders.Find(f=>f.Id==folder)?.Title ?? title : title;
                return new IslandTask($"mine:{index}:{folder}",name)
                {
                    Page = index switch { 1=>IslandPage.History,2=>IslandPage.Favorite,3=>IslandPage.Later,_=>IslandPage.Cache },
                    Special = index == 2 && folder <= 0 ? 0 : index, Folder = folder, Navigate = () =>
                    {
                        if (WinUiSeamlessTransition.MainWindow is MainWindow m) m.SelectNav(2);
                        SelectTab(index);
                        if (offset is double y) DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_activeTab == index) GetActiveScrollViewer()?.ChangeView(null,y,null,true);
                        });
                        if (folder > 0 && folder != _selectedFolderId)
                        {
                            _selectedFolderId = folder;
                            RebuildFavFolderChips();
                            _ = LoadFavVideosAsync(reset:true);
                        }
                    }
                };
            }
            IslandMotion.Attach(tab, CreateTask);
            tab.RightTapped += (_, e) =>
            {
                if (e.Handled || App.MainWindow is not MainWindow owner) return;
                e.Handled = true;
                var menu = new MenuFlyout();
                if (index is 2 or 3)
                {
                    int bit = index == 2 ? 1 : 2;
                    var pin = new MenuFlyoutItem { Text = (CoreSvc.Settings.LibraryPins & bit) == 0 ? "固定到侧栏" : "从侧栏移除" };
                    pin.Click += (_, _) => owner.SetLibraryPin(bit, (CoreSvc.Settings.LibraryPins & bit) == 0);
                    menu.Items.Add(pin);
                }
                var add = new MenuFlyoutItem { Text = "加入超级岛" };
                add.Click += (_, _) =>
                {
                    var task = CreateTask();
                    if (task == null) { owner.ShowToast("请先打开一个收藏夹"); return; }
                    if (!owner.NeedsIslandReplacement(task)) return;
                    var picker = new Flyout();
                    picker.Content = VideoCardContextMenuHelper.SlotPicker(owner, task, picker.Hide);
                    picker.ShowAt(tab);
                };
                menu.Items.Add(add);
                menu.ShowAt(tab);
            };
        }
        Dock(TabHistory,1,"历史");
        Dock(TabFav,2,"收藏");
        Dock(TabLater,3,"稍后");
        Dock(TabCache,4,"缓存");
        _syncingTabs = true;
        TabOverview.IsChecked = true;
        _syncingTabs = false;

        MyVideosRepeater.ItemsSource = _myVideos;
        WinUiQuickCopyHelper.Attach(
            ProfileSignHost,
            () => ProfileSignText.Text is { Length: > 0 } t && t != "还没有填写个性签名" && t != "个人资料暂时无法加载" ? t : null,
            label: "个人简介");

        HistoryWall.ExtraActionLabel = "删除此条历史";
        HistoryWall.ExtraActionClicked += OnDeleteHistoryItem;
        HistoryWall.LoadMoreRequested += () => _ = LoadHistoryAsync(reset: false);
        HistoryWall.RetryRequested += () => _ = LoadHistoryAsync(reset: true);

        FavWall.ExtraActionLabel = "移出此收藏夹";
        FavWall.ExtraActionClicked += OnRemoveFavItem;

        // 订阅全站用户状态总线：在播放器/直播间/卡片操作后自动标脏或即时刷新对应页签
        UserStateBus.Instance.SubscribeHistory(this, static (p, _) => p.InvalidateTab(1));
        UserStateBus.Instance.SubscribeFavorite(this, static (p, _) => p.InvalidateTab(2));
        UserStateBus.Instance.SubscribeWatchLater(this, static (p, _) => p.InvalidateTab(3));
        UserStateBus.Instance.SubscribeFollow(this, static (p, _) => p.InvalidateTab(0));
        FavWall.LoadMoreRequested += () => _ = LoadFavVideosAsync(reset: false);
        FavWall.RetryRequested += () => _ = LoadFavVideosAsync(reset: true);

        LaterWall.ExtraActionLabel = "移出稍后再看";
        LaterWall.ExtraActionClicked += OnRemoveLaterItem;
        LaterWall.RetryRequested += () => _ = LoadLaterAsync();

        CoreOfflineDownloadService.Instance.Changed += () => CoreHost.PostToUi(() =>
        {
            if (_activeTab == 4) RefreshCacheUi();
            else _tabLoaded[4] = false;
        });
        CoreSvc.Session.AccountChanged += (_, _) => CoreHost.PostToUi(() =>
        {
            ++_accountGeneration;
            ++_historyGen;
            ++_favGen;
            ++_folderGeneration;
            ResetLaterQueue();
            _overviewLoading = false;
            ShowLoggedOutOverview();
            _selectedFolderId = 0;
            _favFolders.Clear();
            _allHistory.Clear();
            FavFolderChips.Children.Clear();
            HistoryWall.Clear();
            FavWall.Clear();
            LaterWall.Clear();
            LaterCountText.Text = "";
            Array.Clear(_tabLoaded);
            _tabLoaded[_activeTab] = true;
            _ = RefreshActiveTabAsync();
        });

        _cacheProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _cacheProgressTimer.Tick += (_, _) =>
        {
            if (_activeTab == 4 && !_cacheCompletedTab && ActiveCacheSource().Any(e => e.State == OfflineState.Downloading))
                UpdateCacheProgressInPlace();
        };
        Unloaded += (_, _) => _cacheProgressTimer?.Stop();

        Loaded += (_, _) =>
        {
            if (_swipe == null)
            {
                _swipe = WinUiHorizontalSwipe.Install(
                    PanesHost,
                    [OverviewPane, HistoryPane, FavPane, LaterPane, CachePane],
                    () => _activeTab,
                    SelectTab,
                    TabBarHost,
                    OnSwipeProgress);

                // 直接进入非首页签时也走跨页定位，避免首次布局时停在相邻页签。
                if (_activeTab != 0)
                {
                    PanesHost.UpdateLayout();
                    _swipe.SyncSelectedIndex(_activeTab, animate: false);
                }

                _gestures = WinUiModuleGestures.Install(
                    PanesHost,
                    PanesHost,
                    GetActiveScrollViewer,
                    RefreshActiveTabAsync);
            }

            UpdateTabIndicator();
            UpdateMyVideosGridColumns(OverviewScroll.ActualWidth);
            // 从托盘直达稍后再看等入口时，SelectTab 已发起目标请求。
            if (!_tabLoaded[_activeTab])
            {
                _tabLoaded[_activeTab] = true;
                _ = RefreshActiveTabAsync();
            }
        };
    }

    private ScrollViewer? GetActiveScrollViewer() => _activeTab switch
    {
        0 => OverviewScroll.Visibility == Visibility.Visible ? OverviewScroll : null,
        1 => HistoryWall.InnerScrollViewer,
        2 => FavWall.InnerScrollViewer,
        3 => LaterWall.InnerScrollViewer,
        _ => CacheScroller
    };

    public void OnNavReselected()
    {
        var sc = GetActiveScrollViewer();
        if (sc != null && sc.VerticalOffset > 60)
            sc.ChangeView(null, 0, null, disableAnimation: false);
        else
            _ = RefreshActiveTabAsync();
    }

    private void OnLibraryLink(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out var tab)) SelectTab(tab);
    }

    public void SelectTab(int idx) => SelectTab(idx, animate: true);

    internal void SelectTab(int idx, bool animate)
    {
        _activeTab = Math.Clamp(idx, 0, 4);
        _syncingTabs = true;
        RadioButton[] tabs = [TabOverview, TabHistory, TabFav, TabLater, TabCache];
        for (var i = 0; i < tabs.Length; i++) tabs[i].IsChecked = i == _activeTab;
        _syncingTabs = false;

        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_activeTab, animate);
        }
        else
        {
            OverviewPane.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryPane.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            FavPane.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
            LaterPane.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;
            CachePane.Visibility = _activeTab == 4 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateTabIndicator();

        if (!_tabLoaded[_activeTab])
        {
            _tabLoaded[_activeTab] = true;
            _ = RefreshActiveTabAsync();
        }
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx)) SelectTab(idx);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabIndicator(animate: false);

    private void OnSwipeProgress(int fromIdx, int toIdx, double progress)
    {
        RadioButton[] tabs = [TabOverview, TabHistory, TabFav, TabLater, TabCache];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabBarHost, progress);
    }

    private void UpdateTabIndicator(bool animate = true)
    {
        RadioButton[] tabs = [TabOverview, TabHistory, TabFav, TabLater, TabCache];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshActiveTabAsync();

    public Task RefreshActiveTabAsync() => _activeTab switch
    {
        0 => LoadOverviewAsync(),
        1 => LoadHistoryAsync(reset: true),
        2 => LoadFavFoldersAsync(),
        3 => LoadLaterAsync(),
        _ => LoadCacheAsync()
    };

    // ---- 个人主页（1:1 复刻 WPF MineOverviewPage + PersonalHomeViewModel） ----

    private async Task LoadOverviewAsync()
    {
        if (_overviewLoading) return;
        if (!CoreSvc.Session.HasLogin)
        {
            ShowLoggedOutOverview();
            return;
        }

        int account = _accountGeneration;
        var snapshot = CoreSvc.Session.CaptureAccount();
        int generation = ++_profileGeneration;
        _overviewLoading = true;
        OverviewLoggedOut.Visibility = Visibility.Collapsed;
        OverviewScroll.Visibility = Visibility.Visible;
        OverviewErrorText.Visibility = Visibility.Collapsed;
        OverviewEmptyText.Visibility = Visibility.Collapsed;
        OverviewLoadingRing.IsActive = true;
        OverviewLoadingRing.Visibility = Visibility.Visible;

        try
        {
            var (ok, err, user) = await CoreSvc.Api.GetUserStateAsync();
            if (account != _accountGeneration || !snapshot.IsCurrent) return;
            if (!ok)
            {
                OverviewErrorText.Text = err ?? "个人主页加载失败，下拉重试";
                OverviewErrorText.Visibility = Visibility.Visible;
                return;
            }
            if (user is not { IsLogin: true })
            {
                ShowLoggedOutOverview();
                return;
            }

            _myMid = user.Mid;
            _myName = user.Name;
            ProfileName.Text = user.Name;
            ProfileUidText.Text = $"UID：{user.Mid}";
            if (user.Level > 0)
            {
                ProfileLevelText.Text = $"LV{user.Level}";
                ProfileLevelBadge.Visibility = Visibility.Visible;
            }
            else
            {
                ProfileLevelBadge.Visibility = Visibility.Collapsed;
            }
            WinUiImageCache.SetDecodeWidth(ProfileAvatar, 180);
            WinUiImageCache.SetUrl(ProfileAvatar, user.Face);

            // 投稿无需等待签名、关注数、粉丝数等辅助资料。
            var videoTask = CoreSvc.Api.GetSpaceVideosAsync(user.Mid, 1, 30);
            _ = LoadProfileStatsAsync(user.Mid, generation);
            var (videoOk, videoErr, videos) = await videoTask;
            if (account != _accountGeneration || !snapshot.IsCurrent) return;

            _myVideos.Clear();
            if (videoOk && videos != null)
            {
                foreach (var v in videos) _myVideos.Add(v);
                _myVideosPage = 1;
                _myVideosHasMore = videos.Count >= 30;
                OverviewEmptyText.Visibility = _myVideos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                OverviewErrorText.Text = videoErr ?? "投稿加载失败，下拉重试";
                OverviewErrorText.Visibility = Visibility.Visible;
            }
            UpdateMyVideosGridColumns(OverviewScroll.ActualWidth);
        }
        catch (Exception ex)
        {
            if (account != _accountGeneration) return;
            OverviewErrorText.Text = ex.Message;
            OverviewErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (account == _accountGeneration)
            {
                _overviewLoading = false;
                OverviewLoadingRing.IsActive = false;
                OverviewLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private int _profileGeneration;

    private async Task LoadProfileStatsAsync(long mid, int generation)
    {
        var snapshot = CoreSvc.Session.CaptureAccount();
        var (infoOk, _, info) = await CoreSvc.Api.GetSpaceInfoAsync(mid);
        if (generation != _profileGeneration || !snapshot.IsCurrent || mid != _myMid) return;
        if (infoOk && info != null)
        {
            ProfileSignText.Text = string.IsNullOrWhiteSpace(info.Sign) ? "还没有填写个性签名" : info.Sign;
            FollowingCountText.Text = info.RelationStatsKnown ? VideoItem.FormatCount(info.Following) : "—";
            FollowersCountText.Text = info.RelationStatsKnown ? VideoItem.FormatCount(info.Follower) : "—";
            VideoCountText.Text = info.VideoCountKnown ? VideoItem.FormatCount(info.VideoCount) : "—";
        }
        else
        {
            ProfileSignText.Text = "个人资料暂时无法加载";
            FollowingCountText.Text = "—";
            FollowersCountText.Text = "—";
            VideoCountText.Text = "—";
        }
    }

    private void ShowLoggedOutOverview()
    {
        ++_profileGeneration;
        ProfileName.Text = ProfileUidText.Text = ProfileSignText.Text = "";
        ProfileLevelBadge.Visibility = Visibility.Collapsed;
        FollowingCountText.Text = FollowersCountText.Text = VideoCountText.Text = "—";
        _myMid = 0;
        _myName = "";
        _myVideos.Clear();
        _myVideosPage = 0;
        _myVideosHasMore = true;
        ProfileAvatar.Source = null;
        OverviewScroll.Visibility = Visibility.Collapsed;
        OverviewLoggedOut.Visibility = Visibility.Visible;
    }

    /// <summary>供自动化视觉审计展示已登录态「个人主页（资料卡 + 我的投稿）」排版。</summary>
    public void LoadAuditProfilePreview(IReadOnlyList<VideoItem>? sampleVideos)
    {
        OverviewLoggedOut.Visibility = Visibility.Collapsed;
        OverviewScroll.Visibility = Visibility.Visible;
        OverviewErrorText.Visibility = Visibility.Collapsed;
        OverviewLoadingRing.IsActive = false;
        OverviewLoadingRing.Visibility = Visibility.Collapsed;

        _myMid = 208259;
        _myName = "BiliTouch 创作者";
        ProfileName.Text = _myName;
        ProfileUidText.Text = $"UID：{_myMid}";
        ProfileLevelText.Text = "LV6";
        ProfileLevelBadge.Visibility = Visibility.Visible;
        ProfileSignText.Text = "原生 WinUI 3 + libmpv 硬件直出 · 全站跟手触控与弹幕体验打磨中";
        FollowingCountText.Text = "128";
        FollowersCountText.Text = "3.6万";
        VideoCountText.Text = sampleVideos != null ? sampleVideos.Count.ToString() : "0";

        _myVideos.Clear();
        if (sampleVideos != null)
        {
            foreach (var v in sampleVideos.Take(8))
                _myVideos.Add(v);
        }
        OverviewEmptyText.Visibility = _myVideos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateMyVideosGridColumns(OverviewScroll.ActualWidth > 100 ? OverviewScroll.ActualWidth : 1180);
    }

    public void RestoreOverviewSessionState()
    {
        if (!CoreSvc.Session.HasLogin) ShowLoggedOutOverview();
        else _ = LoadOverviewAsync();
    }

    private async Task LoadMoreMyVideosAsync()
    {
        if (_overviewLoading || !_myVideosHasMore || _myMid <= 0) return;
        int account = _accountGeneration;
        _overviewLoading = true;
        OverviewLoadingRing.IsActive = true;
        OverviewLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var (ok, err, items) = await CoreSvc.Api.GetSpaceVideosAsync(_myMid, _myVideosPage + 1, 30);
            if (account != _accountGeneration) return;
            if (!ok || items == null)
            {
                OverviewErrorText.Text = err ?? "加载投稿失败";
                OverviewErrorText.Visibility = Visibility.Visible;
                return;
            }
            var seen = _myVideos.Select(v => v.Bvid).ToHashSet();
            foreach (var v in items)
                if (seen.Add(v.Bvid)) _myVideos.Add(v);
            _myVideosPage++;
            _myVideosHasMore = items.Count >= 30;
        }
        finally
        {
            if (account == _accountGeneration)
            {
                _overviewLoading = false;
                OverviewLoadingRing.IsActive = false;
                OverviewLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnOverviewScrollSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateMyVideosGridColumns(e.NewSize.Width);

    private void OnOverviewScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (OverviewScroll.ScrollableHeight > 80 && OverviewScroll.ScrollableHeight - OverviewScroll.VerticalOffset < 240)
            _ = LoadMoreMyVideosAsync();
    }

    private void UpdateMyVideosGridColumns(double viewportWidth)
    {
        if (viewportWidth < 120) return;
        var avail = Math.Max(180.0, viewportWidth - 72.0);
        var (cols, slotW, _, coverH) = WinUiCardWall.Compute(avail, _overviewCols, WinUiResponsive.CurrentPosture, 16.0 / 9.0);
        _overviewCols = cols;
        _overviewCoverH = coverH;

        MyVideosLayout.MaximumRowsOrColumns = cols;
        MyVideosLayout.MinItemWidth = slotW;
        MyVideosLayout.MinItemHeight = coverH + VideoCardControl.NonCoverHeight;
        foreach (var card in _realizedMyCards)
            card.CoverHeight = coverH;
    }

    private void OnMyVideoElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is VideoCardControl card)
        {
            _realizedMyCards.Add(card);
            card.CoverHeight = _overviewCoverH;
        }
    }

    private void OnMyVideoElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is VideoCardControl card)
            _realizedMyCards.Remove(card);
    }

    private void OnCreationsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var pt = CreationsTitle.TransformToVisual(OverviewStack).TransformPoint(new Windows.Foundation.Point(0, 0));
            OverviewScroll.ChangeView(null, Math.Max(0, pt.Y - 12), null, disableAnimation: false);
        }
        catch { }
    }

    private void InvalidateTab(int idx)
    {
        if (idx < 0 || idx >= _tabLoaded.Length) return;
        _tabLoaded[idx] = false;
        if (_activeTab == idx && IsLoaded && CoreSvc.Session.HasLogin)
        {
            _tabLoaded[idx] = true;
            switch (idx)
            {
                case 0: _ = LoadOverviewAsync(); break;
                case 1: _ = LoadHistoryAsync(reset: true); break;
                case 2: _ = LoadFavFoldersAsync(); break;
                case 3: _ = LoadLaterAsync(); break;
            }
        }
    }

    private void OnLoginClick(object sender, RoutedEventArgs e) => AppShell.OpenLogin();

    // ---- 历史 / 收藏 / 稍后再看 / 离线缓存 ----

    private bool _historyHasMore = true;
    private int _historyGen;
    private bool _favHasMore = true;
    private int _favGen;
    private int _accountGeneration, _folderGeneration, _laterGeneration;

    private async Task LoadHistoryAsync(bool reset)
    {
        if (!CoreSvc.Session.HasLogin) { HistoryWall.ShowEmpty("登录后可查看云端观看历史"); return; }
        if (!reset && !_historyHasMore) return;
        var myGen = reset ? ++_historyGen : _historyGen;
        if (reset) { _historyPage = 1; _historyHasMore = true; _allHistory.Clear(); HistoryWall.ShowLoading("正在加载观看历史…"); }
        else HistoryWall.SetLoadingMore(true);

        var (ok, err, items) = await CoreSvc.Api.GetCloudHistoryAsync(_historyPage, 30);
        if (myGen != _historyGen) return;
        HistoryWall.SetLoadingMore(false);
        if (!ok || items == null || items.Count == 0)
        {
            if (reset) HistoryWall.ShowEmpty(err ?? "暂无观看历史", showRetry: true);
            else _historyHasMore = false;
            return;
        }
        if (items.Count < 30) _historyHasMore = false;
        _historyPage++;
        _allHistory.AddRange(items);
        if (reset) ApplyHistoryFilter();
        else HistoryWall.AppendItems(FilterHistory(items));
    }

    private IEnumerable<VideoItem> FilterHistory(IEnumerable<VideoItem> items)
    {
        var kw = HistorySearchBox.Text.Trim();
        return kw.Length == 0 ? items : items.Where(v =>
            v.Title.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
            v.Author.Contains(kw, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyHistoryFilter() => HistoryWall.SetItems(FilterHistory(_allHistory));

    private void OnHistoryFilterChanged(object sender, TextChangedEventArgs e) => ApplyHistoryFilter();

    private async void OnDeleteHistoryItem(VideoItem item)
    {
        try
        {
            if (item.Aid <= 0) return;
            var res = await CoreSvc.Api.DeleteHistoryAsync(item.Aid);
            if (res.ok) { _allHistory.Remove(item); HistoryWall.RemoveItem(item); AppShell.ShowToast("已删除历史记录"); }
            else AppShell.ShowToast($"删除失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"删除失败：{ex.Message}"); }
    }

    private async void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!CoreSvc.Session.HasLogin || XamlRoot == null) return;
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "清空云端观看历史",
                Content = "确定要清空你的全部 B 站云端观看历史吗？该操作不可撤销。",
                PrimaryButtonText = "确定清空",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var res = await CoreSvc.Api.ClearHistoryAsync();
            if (res.ok) { _allHistory.Clear(); _historyHasMore = false; HistoryWall.Clear(); HistoryWall.ShowEmpty("历史记录已清空"); AppShell.ShowToast("历史记录已清空"); }
            else AppShell.ShowToast($"清空失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"清空失败：{ex.Message}"); }
    }

    private async Task LoadFavFoldersAsync()
    {
        if (!CoreSvc.Session.HasLogin) { FavWall.ShowEmpty("登录后可查看我的收藏夹"); return; }
        int generation = ++_folderGeneration;
        FavWall.ShowLoading("正在加载收藏夹…");
        var (ok, err, folders) = await CoreSvc.Api.GetFavFoldersFullAsync();
        if (generation != _folderGeneration) return;
        if (!ok || folders == null || folders.Count == 0)
        {
            FavWall.ShowEmpty(err ?? "暂无收藏夹", showRetry: true);
            return;
        }
        _favFolders = folders;
        if (_selectedFolderId == 0 || !_favFolders.Any(f => f.Id == _selectedFolderId))
            _selectedFolderId = _favFolders[0].Id;

        RebuildFavFolderChips();
        await LoadFavVideosAsync(reset: true);
    }

    private void RebuildFavFolderChips()
    {
        FavFolderChips.Children.Clear();
        foreach (var f in _favFolders)
        {
            var folder = f;
            var active = folder.Id == _selectedFolderId;
            var btn = new Button
            {
                Content = $"{folder.Title} ({folder.MediaCount})",
                Padding = new Thickness(12, 6, 12, 6),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                Background = Application.Current.Resources[active ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush,
                Foreground = Application.Current.Resources[active ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush
            };
            if (!folder.IsDefault)
                ToolTipService.SetToolTip(btn, "右键可重命名或删除此收藏夹");
            btn.Click += (_, _) => { _selectedFolderId = folder.Id; RebuildFavFolderChips(); _ = LoadFavVideosAsync(reset: true); };

            var flyout = new MenuFlyout();
            var miRefresh = new MenuFlyoutItem { Text = "刷新此收藏夹", Icon = new FontIcon { Glyph = "\uE72C" } };
            miRefresh.Click += (_, _) => { _selectedFolderId = folder.Id; RebuildFavFolderChips(); _ = LoadFavVideosAsync(reset: true); };
            flyout.Items.Add(miRefresh);
            if (!folder.IsDefault)
            {
                var miRename = new MenuFlyoutItem { Text = "重命名收藏夹", Icon = new FontIcon { Glyph = "\uE8AC" } };
                miRename.Click += (_, _) => _ = ShowRenameFavFolderDialogAsync(folder);
                flyout.Items.Add(miRename);

                var miDelete = new MenuFlyoutItem { Text = "删除收藏夹", Icon = new FontIcon { Glyph = "\uE74D" } };
                miDelete.Click += (_, _) => _ = ShowDeleteFavFolderDialogAsync(folder);
                flyout.Items.Add(miDelete);
            }
            btn.ContextFlyout = flyout;
            FavFolderChips.Children.Add(btn);
        }

        if (CoreSvc.Session.HasLogin)
        {
            var addBtn = new Button
            {
                Content = "+ 新建收藏夹",
                Padding = new Thickness(12, 6, 12, 6),
                CornerRadius = new CornerRadius(8),
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
            };
            addBtn.Click += (_, _) => _ = ShowCreateFavFolderDialogAsync();
            FavFolderChips.Children.Add(addBtn);
        }
    }

    private async Task ShowCreateFavFolderDialogAsync()
    {
        try
        {
            if (XamlRoot == null || !CoreSvc.Session.HasLogin) return;
            var titleBox = new TextBox { Header = "收藏夹名称", PlaceholderText = "最多 20 字", MaxLength = 20 };
            var introBox = new TextBox { Header = "简介（可选）", PlaceholderText = "给收藏夹写一句话简介…", MaxLength = 200 };
            var privCheck = new CheckBox { Content = "设为私密收藏夹（仅自己可见）", IsChecked = false };
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(titleBox);
            panel.Children.Add(introBox);
            panel.Children.Add(privCheck);

            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "新建收藏夹",
                Content = panel,
                PrimaryButtonText = "创建",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var name = titleBox.Text.Trim();
            if (string.IsNullOrEmpty(name)) { AppShell.ShowToast("请输入收藏夹名称"); return; }

            var res = await CoreSvc.Api.CreateFavFolderAsync(name, introBox.Text.Trim(), privCheck.IsChecked == true);
            if (res.ok)
            {
                if (res.mediaId > 0) _selectedFolderId = res.mediaId;
                AppShell.ShowToast($"已创建收藏夹「{name}」");
                await LoadFavFoldersAsync();
            }
            else
            {
                AppShell.ShowToast($"创建失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"创建失败：{ex.Message}"); }
    }

    private async Task ShowRenameFavFolderDialogAsync(FavFolder folder)
    {
        try
        {
            if (XamlRoot == null || !CoreSvc.Session.HasLogin) return;
            var titleBox = new TextBox { Header = "新名称", Text = folder.Title, MaxLength = 20 };
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "重命名收藏夹",
                Content = titleBox,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var name = titleBox.Text.Trim();
            if (string.IsNullOrEmpty(name) || name == folder.Title) return;

            var res = await CoreSvc.Api.RenameFavFolderAsync(folder.Id, name, folder.Title);
            if (res.ok)
            {
                AppShell.ShowToast($"已重命名为「{name}」");
                await LoadFavFoldersAsync();
            }
            else
            {
                AppShell.ShowToast($"重命名失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"重命名失败：{ex.Message}"); }
    }

    private async Task ShowDeleteFavFolderDialogAsync(FavFolder folder)
    {
        try
        {
            if (XamlRoot == null || !CoreSvc.Session.HasLogin || folder.IsDefault) return;
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "删除收藏夹",
                Content = $"确定要永久删除收藏夹「{folder.Title}」（共 {folder.MediaCount} 个视频）吗？该操作不可撤销。",
                PrimaryButtonText = "确定删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var res = await CoreSvc.Api.DeleteFavFolderAsync(folder.Id);
            if (res.ok)
            {
                if (_selectedFolderId == folder.Id) _selectedFolderId = 0;
                AppShell.ShowToast($"已删除收藏夹「{folder.Title}」");
                await LoadFavFoldersAsync();
            }
            else
            {
                AppShell.ShowToast($"删除失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"删除失败：{ex.Message}"); }
    }

    private async Task LoadFavVideosAsync(bool reset)
    {
        if (_selectedFolderId <= 0) return;
        if (!reset && !_favHasMore) return;
        var folderId = _selectedFolderId;
        var myGen = reset ? ++_favGen : _favGen;
        if (reset) { FavWall.Clear(); _favPage = 1; _favHasMore = true; FavWall.ShowLoading("正在加载收藏视频…"); }
        else FavWall.SetLoadingMore(true);

        var (ok, err, items, hasMore) = await CoreSvc.Api.GetFavResourcesAsync(folderId, _favPage, 20);
        if (myGen != _favGen || folderId != _selectedFolderId) return;
        FavWall.SetLoadingMore(false);
        if (!ok || items == null || items.Count == 0)
        {
            if (reset) FavWall.ShowEmpty(err ?? "该收藏夹暂无视频");
            else _favHasMore = false;
            return;
        }
        _favHasMore = hasMore && items.Count >= 20;
        _favPage++;
        if (reset) FavWall.SetItems(items);
        else FavWall.AppendItems(items);
    }

    private async void OnRemoveFavItem(VideoItem item)
    {
        try
        {
            if (_selectedFolderId <= 0 || item.Aid <= 0) return;
            var res = await CoreSvc.Api.BatchDelFavResourcesAsync(_selectedFolderId, [item.Aid]);
            if (res.ok) { FavWall.RemoveItem(item); AppShell.ShowToast("已移出收藏夹"); }
            else AppShell.ShowToast($"移出失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"移出失败：{ex.Message}"); }
    }

    private WatchLaterQueue? _laterQueue;
    private bool _startingLater;

    private void ResetLaterQueue()
    {
        ++_laterGeneration;
        _laterQueue = null;
        PlayAllLaterButton.IsEnabled = false;
    }

    private async void OnPlayAllLaterClick(object sender, RoutedEventArgs e)
    {
        if (_startingLater || !CoreSvc.Session.HasLogin || _laterQueue is not { Items.Count: > 0 } queue) return;
        _startingLater = true;
        PlayAllLaterButton.IsEnabled = false;
        try { await AppShell.PlayWatchLaterAsync(queue); }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast("无法开始播放，请重试"); }
        finally
        {
            _startingLater = false;
            PlayAllLaterButton.IsEnabled = _laterQueue?.Items.Count > 0 && CoreSvc.Session.HasLogin;
        }
    }

    private async Task LoadLaterAsync()
    {
        ResetLaterQueue();
        LaterCountText.Text = "";
        if (!CoreSvc.Session.HasLogin) { LaterWall.ShowEmpty("登录后可查看稍后再看"); return; }
        int generation = _laterGeneration;
        LaterWall.ShowLoading("正在加载稍后再看…");
        var (ok, err, items, count) = await CoreSvc.Api.GetWatchLaterAsync();
        if (generation != _laterGeneration) return;
        if (!ok || items == null) { LaterWall.ShowEmpty(err ?? "加载失败", showRetry: true); return; }
        LaterCountText.Text = $"共 {count} 条稍后再看";
        if (items.Count == 0) { LaterWall.Clear(); LaterWall.ShowEmpty("稍后再看列表为空"); }
        else
        {
            LaterWall.SetItems(items);
            _laterQueue = new WatchLaterQueue(items);
            PlayAllLaterButton.IsEnabled = !_startingLater && _laterQueue.Items.Count > 0;
            if (_laterQueue.Items.Count == 0) LaterCountText.Text += " · 暂无可播放视频";
        }
    }

    private async void OnRemoveLaterItem(VideoItem item)
    {
        try
        {
            if (item.Aid <= 0) return;
            var res = await CoreSvc.Api.RemoveWatchLaterAsync(item.Aid);
            if (res.ok)
            {
                ResetLaterQueue();
                LaterWall.RemoveItem(item);
                UserStateBus.Instance.PublishWatchLater(item.Aid, item.Bvid, added: false);
                AppShell.ShowToast("已移出稍后再看");
            }
            else AppShell.ShowToast($"移出失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"移出失败：{ex.Message}"); }
    }

    private async void OnClearLaterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!CoreSvc.Session.HasLogin || XamlRoot == null) return;
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "清空稍后再看",
                Content = "确定要清空你的全部 B 站云端稍后再看列表吗？该操作不可撤销。",
                PrimaryButtonText = "确定清空",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

            var res = await CoreSvc.Api.ClearWatchLaterAsync();
            if (res.ok) { ResetLaterQueue(); LaterWall.Clear(); LaterCountText.Text = "共 0 条稍后再看"; LaterWall.ShowEmpty("稍后再看已清空"); AppShell.ShowToast("稍后再看已清空"); }
            else AppShell.ShowToast($"清空失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"清空失败：{ex.Message}"); }
    }

    // ---- 离线缓存（1:1 复刻 WPF CachePage + CacheViewModel：双态/两级分组/导入/批量管理） ----

    private IReadOnlyList<OfflineEntry> ActiveCacheSource() =>
        _auditCacheOverride ?? (IReadOnlyList<OfflineEntry>)CoreOfflineDownloadService.Instance.Items;

    public void LoadAuditCachePreview(IReadOnlyList<VideoItem> sample)
    {
        var list = new List<OfflineEntry>();
        var first = sample.Count > 0 ? sample[0] : null;
        var second = sample.Count > 1 ? sample[1] : first;
        var third = sample.Count > 2 ? sample[2] : first;

        // 1. 多集离线合集（展示两级合集折叠卡片 + 「合集 · 3 集」角标）
        for (var p = 1; p <= 3; p++)
        {
            list.Add(new OfflineEntry
            {
                Id = $"auditgroup{p}",
                Bvid = first?.Bvid ?? "BV1auditGroup",
                Title = first?.Title ?? "黑神话：悟空 全流程高画质离线合集",
                PartTitle = $"P{p} 第{p}回 实机演示",
                Page = p,
                Author = first?.Author ?? "BiliTouch 创作者",
                CoverUrl = first?.Cover ?? "",
                Quality = 116,
                State = OfflineState.Completed,
                Done = 142_000_000L * p,
                Total = 142_000_000L * p,
                DurationSeconds = 512,
                AddedAt = DateTimeOffset.Now.AddMinutes(-p)
            });
        }

        // 2. 官方 B 站客户端离线缓存示例
        list.Add(new OfflineEntry
        {
            Id = "auditext1",
            Bvid = second?.Bvid ?? "BV1auditExt",
            Title = second?.Title ?? "1080P60 官方客户端已缓存视频示例",
            Author = second?.Author ?? "哔哩哔哩UP主",
            CoverUrl = second?.Cover ?? "",
            Quality = 80,
            IsExternalClientCache = true,
            State = OfflineState.Completed,
            Done = 218_400_000L,
            Total = 218_400_000L,
            DurationSeconds = 740,
            AddedAt = DateTimeOffset.Now.AddMinutes(-10)
        });

        // 3. 本地导入视频示例
        list.Add(new OfflineEntry
        {
            Id = "auditlocal1",
            Bvid = "local-auditlocal1",
            ImportSource = @"C:\Videos\demo-1080p.mp4",
            Title = third?.Title ?? "本地导入 1080P 测试片",
            PartTitle = "本地视频",
            Author = "本地导入",
            CoverUrl = third?.Cover ?? "",
            State = OfflineState.Completed,
            Done = 86_200_000L,
            Total = 86_200_000L,
            DurationSeconds = 245,
            AddedAt = DateTimeOffset.Now.AddMinutes(-20)
        });

        // 4. 进行中任务示例（计入顶部摘要）
        list.Add(new OfflineEntry
        {
            Id = "auditdl1",
            Bvid = "BV1auditDl",
            Title = "正在缓存的 4K 视频任务",
            Author = "4K影视飓风",
            CoverUrl = first?.Cover ?? "",
            Quality = 120,
            State = OfflineState.Downloading,
            Done = 180_000_000L,
            Total = 420_000_000L,
            AddedAt = DateTimeOffset.Now
        });

        _auditCacheOverride = list;
        _selectedCacheGroupKey = null;
        _cacheCompletedTab = true;
        _cacheEditMode = false;
        CacheSubCompleted.IsChecked = true;
        SelectTab(4);
        RefreshCacheUi();
    }

    public void ClearAuditCachePreview()
    {
        _auditCacheOverride = null;
        _selectedCacheGroupKey = null;
        _cacheEditMode = false;
        RefreshCacheUi();
    }

    private async Task LoadCacheAsync()
    {
        CoreOfflineDownloadService.Instance.Load();
        RefreshCacheUi();
        await CoreOfflineDownloadService.Instance.RefreshExternalCachesAsync();
        RefreshCacheUi();
    }

    private List<CacheGroup> BuildCacheGroups()
    {
        return ActiveCacheSource()
            .Where(e => e.IsComplete == _cacheCompletedTab)
            .GroupBy(e => e.GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var eps = g.OrderBy(x => x.Page).ThenBy(x => x.AddedAt).ToList();
                var first = eps[0];
                var title = !string.IsNullOrWhiteSpace(first.GroupTitle) ? first.GroupTitle : first.Title;
                var cover = eps.Select(e => e.GroupCover).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? first.Cover;
                return new
                {
                    Latest = eps.Max(x => x.AddedAt),
                    Group = new CacheGroup(g.Key, title, first.Author, cover, eps)
                };
            })
            .OrderByDescending(x => x.Latest)
            .Select(x => x.Group)
            .ToList();
    }

    private void RefreshCacheUi()
    {
        var all = ActiveCacheSource();
        var doneCount = all.Count(e => e.IsComplete);
        var activeCount = all.Count - doneCount;
        CacheSummaryText.Text = $"已缓存 {doneCount} 集 · 进行中 {activeCount} 集";
        CacheDirText.Text = $"缓存位置：{AppPaths.DownloadDir}";
        CacheManageBtn.Content = _cacheEditMode ? "完成" : "管理";

        if (activeCount > 0 && _activeTab == 4) _cacheProgressTimer?.Start();
        else _cacheProgressTimer?.Stop();

        var groups = BuildCacheGroups();
        CacheGroup? activeGroup = null;
        if (!string.IsNullOrEmpty(_selectedCacheGroupKey))
        {
            activeGroup = groups.FirstOrDefault(g => string.Equals(g.Key, _selectedCacheGroupKey, StringComparison.OrdinalIgnoreCase) && g.IsMulti);
            if (activeGroup == null) _selectedCacheGroupKey = null;
        }

        var inDetail = activeGroup != null;
        CacheOverviewBar.Visibility = inDetail ? Visibility.Collapsed : Visibility.Visible;
        CacheDetailBar.Visibility = inDetail ? Visibility.Visible : Visibility.Collapsed;
        CacheEditBar.Visibility = _cacheEditMode ? Visibility.Visible : Visibility.Collapsed;
        if (inDetail && activeGroup != null)
        {
            CacheGroupTitleText.Text = activeGroup.Title;
            CacheGroupSummaryText.Text = activeGroup.DetailSummary;
        }

        UpdateCacheSelectionCount();
        RebuildCacheGrid(groups, activeGroup);
    }

    private void UpdateCacheSelectionCount()
    {
        var sel = ActiveCacheSource().Count(e => e.IsSelected);
        CacheSelectedCountText.Text = $"已选 {sel} 项";
    }

    private void OnCachePaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var cols = e.NewSize.Width is > 0 and < 740 ? 1 : 2;
        if (cols != _cacheGridCols)
        {
            _cacheGridCols = cols;
            if (_activeTab == 4) RefreshCacheUi();
        }
    }

    private readonly List<(OfflineEntry Entry, TextBlock StatusText, ProgressBar? ProgressBar)> _cacheLiveBinders = new();

    private void UpdateCacheProgressInPlace()
    {
        if (_cacheLiveBinders.Count == 0)
        {
            RefreshCacheUi();
            return;
        }
        // 原地刷新下载进度条与文字，绝不每 550ms 清空重建整棵卡片视觉树（消除闪烁与点不中按钮/勾选框）
        foreach (var (entry, statusTb, pb) in _cacheLiveBinders)
        {
            statusTb.Text = entry.StatusText;
            if (pb != null) pb.Value = entry.Percent;
        }
    }

    private void RebuildCacheGrid(List<CacheGroup> groups, CacheGroup? activeGroup)
    {
        _cacheLiveBinders.Clear();
        CacheCardsGrid.Children.Clear();
        CacheCardsGrid.ColumnDefinitions.Clear();
        CacheCardsGrid.RowDefinitions.Clear();

        var cols = Math.Max(1, _cacheGridCols);
        for (var c = 0; c < cols; c++)
            CacheCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cardList = new List<UIElement>();
        if (activeGroup != null)
        {
            foreach (var ep in activeGroup.Episodes)
                cardList.Add(BuildCacheEpisodeCard(ep));
        }
        else
        {
            foreach (var grp in groups)
                cardList.Add(BuildCacheGroupCard(grp));
        }

        if (cardList.Count == 0)
        {
            CacheEmptyText.Text = _cacheCompletedTab
                ? "还没有已完成的缓存，可在视频详情页点击「下载」、导入本地视频或扫描官方客户端缓存"
                : "暂时没有正在进行的缓存任务";
            CacheEmptyText.Visibility = Visibility.Visible;
            return;
        }

        CacheEmptyText.Visibility = Visibility.Collapsed;
        var rows = (cardList.Count + cols - 1) / cols;
        for (var r = 0; r < rows; r++)
            CacheCardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < cardList.Count; i++)
        {
            var el = cardList[i];
            Grid.SetRow((FrameworkElement)el, i / cols);
            Grid.SetColumn((FrameworkElement)el, i % cols);
            CacheCardsGrid.Children.Add(el);
        }
    }

    private static void BindCacheCover(Image img, string? cover)
    {
        if (string.IsNullOrWhiteSpace(cover)) return;
        if (File.Exists(cover))
        {
            try
            {
                var bi = new BitmapImage { DecodePixelWidth = 300 };
                bi.UriSource = new Uri(cover);
                img.Source = bi;
                return;
            }
            catch { }
        }
        WinUiImageCache.SetDecodeWidth(img, 300);
        WinUiImageCache.SetUrl(img, cover);
    }

    private UIElement BuildCacheGroupCard(CacheGroup grp)
    {
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        BindCacheCover(coverImg, grp.Cover);

        var coverGrid = new Grid();
        coverGrid.Children.Add(coverImg);
        if (!string.IsNullOrWhiteSpace(grp.BadgeText))
        {
            coverGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0x14, 0x16, 0x1A)),
                Child = new TextBlock { Text = grp.BadgeText, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) }
            });
        }

        var coverBox = new Border
        {
            Width = 148,
            Height = 84,
            CornerRadius = new CornerRadius(8),
            Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
            Child = coverGrid
        };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        infoStack.Children.Add(new TextBlock
        {
            Text = grp.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        });
        if (!string.IsNullOrWhiteSpace(grp.Author))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = grp.IsMulti ? $"{grp.Author} · {grp.Primary.QualityText}" : $"{grp.Author} · {grp.Primary.QualityText}",
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
            });
        }
        var statusTb = new TextBlock
        {
            Text = grp.PreviewText,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
        };
        infoStack.Children.Add(statusTb);
        if (!grp.IsMulti && !grp.Primary.IsComplete)
        {
            var pb = new ProgressBar { Maximum = 100, Value = grp.Primary.Percent, Height = 4, Margin = new Thickness(0, 2, 0, 0) };
            infoStack.Children.Add(pb);
            _cacheLiveBinders.Add((grp.Primary, statusTb, pb));
        }

        UIElement rightCtrl;
        if (_cacheEditMode)
        {
            var cb = new CheckBox
            {
                Content = "选择",
                MinWidth = 0,
                IsChecked = grp.Episodes.All(e => e.IsSelected),
                VerticalAlignment = VerticalAlignment.Center
            };
            cb.Click += (_, _) =>
            {
                var on = cb.IsChecked == true;
                foreach (var ep in grp.Episodes) ep.IsSelected = on;
                UpdateCacheSelectionCount();
            };
            rightCtrl = cb;
        }
        else
        {
            var btn = new Button
            {
                Content = grp.ActionText,
                Style = Application.Current.Resources[grp.IsMulti ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style,
                MinHeight = 34,
                Padding = new Thickness(12, 5, 12, 5),
                VerticalAlignment = VerticalAlignment.Center
            };
            btn.Click += (_, _) => ActivateCacheGroup(grp);
            rightCtrl = btn;
        }

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(coverBox, 0);
        Grid.SetColumn(infoStack, 1);
        Grid.SetColumn((FrameworkElement)rightCtrl, 2);
        row.Children.Add(coverBox);
        row.Children.Add(infoStack);
        row.Children.Add(rightCtrl);

        var card = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(12),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = row
        };
        var suppressCacheTap = VideoCardContextMenuHelper.AttachGesture(
            card,
            (anchor, pos) => ShowCacheGroupContextMenu(anchor, pos, grp),
            shouldIgnoreSource: src => IsButtonOrCheckBox(src, card));
        card.Tapped += (_, e) =>
        {
            if (suppressCacheTap() || IsButtonOrCheckBox(e.OriginalSource as DependencyObject, card)) return;
            ActivateCacheGroup(grp);
        };
        return card;
    }

    private UIElement BuildCacheEpisodeCard(OfflineEntry ep)
    {
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        BindCacheCover(coverImg, ep.Cover);

        var coverGrid = new Grid();
        coverGrid.Children.Add(coverImg);
        coverGrid.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6, 6, 0, 0),
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0x14, 0x16, 0x1A)),
            Child = new TextBlock { Text = $"P{Math.Max(1, ep.Page)}", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) }
        });

        var coverBox = new Border
        {
            Width = 136,
            Height = 78,
            CornerRadius = new CornerRadius(8),
            Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
            Child = coverGrid
        };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        infoStack.Children.Add(new TextBlock
        {
            Text = ep.DisplayPartTitle,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = ep.QualityText,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
        });
        var statusTb = new TextBlock
        {
            Text = ep.StatusText,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
        };
        infoStack.Children.Add(statusTb);
        if (!ep.IsComplete)
        {
            var pb = new ProgressBar { Maximum = 100, Value = ep.Percent, Height = 4, Margin = new Thickness(0, 2, 0, 0) };
            infoStack.Children.Add(pb);
            _cacheLiveBinders.Add((ep, statusTb, pb));
        }

        UIElement rightCtrl;
        if (_cacheEditMode)
        {
            var cb = new CheckBox
            {
                Content = "选择",
                MinWidth = 0,
                IsChecked = ep.IsSelected,
                VerticalAlignment = VerticalAlignment.Center
            };
            cb.Click += (_, _) =>
            {
                ep.IsSelected = cb.IsChecked == true;
                UpdateCacheSelectionCount();
            };
            rightCtrl = cb;
        }
        else
        {
            var btn = new Button
            {
                Content = ep.ActionText,
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                MinHeight = 34,
                Padding = new Thickness(12, 5, 12, 5),
                VerticalAlignment = VerticalAlignment.Center
            };
            btn.Click += (_, _) => ActivateCacheEntry(ep);
            rightCtrl = btn;
        }

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(coverBox, 0);
        Grid.SetColumn(infoStack, 1);
        Grid.SetColumn((FrameworkElement)rightCtrl, 2);
        row.Children.Add(coverBox);
        row.Children.Add(infoStack);
        row.Children.Add(rightCtrl);

        var card = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(12),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = row
        };
        var suppressEpTap = VideoCardContextMenuHelper.AttachGesture(
            card,
            (anchor, pos) => ShowCacheEntryContextMenu(anchor, pos, ep),
            shouldIgnoreSource: src => IsButtonOrCheckBox(src, card));
        card.Tapped += (_, e) =>
        {
            if (suppressEpTap() || IsButtonOrCheckBox(e.OriginalSource as DependencyObject, card)) return;
            ActivateCacheEntry(ep);
        };
        return card;
    }

    private void ShowCacheGroupContextMenu(FrameworkElement anchor, Windows.Foundation.Point? pos, CacheGroup grp)
    {
        if (!grp.IsMulti)
        {
            ShowCacheEntryContextMenu(anchor, pos, grp.Primary);
            return;
        }
        var flyout = new MenuFlyout();
        var miOpen = new MenuFlyoutItem { Text = $"展开合集（{grp.Episodes.Count} 集）", Icon = new FontIcon { Glyph = "\uE8B7" } };
        miOpen.Click += (_, _) => ActivateCacheGroup(grp);
        flyout.Items.Add(miOpen);

        var primaryBvid = grp.Primary.Bvid;
        if (!string.IsNullOrWhiteSpace(primaryBvid) && primaryBvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
        {
            var miDetail = new MenuFlyoutItem { Text = "打开原视频详情页", Icon = new FontIcon { Glyph = "\uE768" } };
            miDetail.Click += (_, _) => AppShell.OpenBvid(primaryBvid, grp.Title);
            flyout.Items.Add(miDetail);

            var miCopy = new MenuFlyoutItem { Text = "复制视频链接", Icon = new FontIcon { Glyph = "\uE8C8" } };
            miCopy.Click += (_, _) =>
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText($"https://www.bilibili.com/video/{primaryBvid}");
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                try { Windows.ApplicationModel.DataTransfer.Clipboard.Flush(); } catch { }
                AppShell.ShowToast("已复制链接到剪贴板");
            };
            flyout.Items.Add(miCopy);
        }

        var miDir = new MenuFlyoutItem { Text = "打开缓存文件夹", Icon = new FontIcon { Glyph = "\uE838" } };
        miDir.Click += (_, _) => OnOpenCacheDirClick(anchor, new RoutedEventArgs());
        flyout.Items.Add(miDir);

        var native = grp.Episodes.Where(x => !x.IsExternalClientCache).ToList();
        if (native.Count > 0 && _auditCacheOverride == null)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var miDel = new MenuFlyoutItem { Text = $"删除合集缓存（{native.Count} 集）", Icon = new FontIcon { Glyph = "\uE74D" } };
            miDel.Click += async (_, _) => await ConfirmDeleteCacheEntriesAsync(native, grp.Title);
            flyout.Items.Add(miDel);
        }

        if (pos.HasValue && double.IsFinite(pos.Value.X) && double.IsFinite(pos.Value.Y))
            flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pos.Value });
        else
            flyout.ShowAt(anchor);
    }

    private void ShowCacheEntryContextMenu(FrameworkElement anchor, Windows.Foundation.Point? pos, OfflineEntry ep)
    {
        var isBiliBv = !string.IsNullOrWhiteSpace(ep.Bvid) && ep.Bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase);
        var menuItem = new VideoItem
        {
            Bvid = isBiliBv ? ep.Bvid : "",
            Title = ep.Title,
            Author = ep.Author,
            Cover = ep.Cover ?? ""
        };
        var options = new VideoCardMenuOptions
        {
            PlayLabel = ep.IsComplete ? "播放离线缓存" : ep.ActionText,
            OnPlay = _ => ActivateCacheEntry(ep),
            SecondaryOpenLabel = isBiliBv ? "打开原视频详情页" : null,
            OnSecondaryOpen = isBiliBv ? _ => AppShell.OpenBvid(ep.Bvid, ep.Title, ep.Cid) : null,
            HideCache = true,
            HideBlockActions = true,
            ExtraActionLabel = !ep.IsExternalClientCache && _auditCacheOverride == null ? "删除此条缓存" : null,
            OnExtraAction = !ep.IsExternalClientCache && _auditCacheOverride == null
                ? v => _ = ConfirmDeleteCacheEntriesAsync([ep], ep.DisplayPartTitle)
                : null
        };
        var flyout = VideoCardContextMenuHelper.BuildFlyout(menuItem, options, anchor);
        var miDir = new MenuFlyoutItem { Text = "打开缓存文件夹", Icon = new FontIcon { Glyph = "\uE838" } };
        miDir.Click += (_, _) => OnOpenCacheDirClick(anchor, new RoutedEventArgs());
        var insertAt = options.ExtraActionLabel != null && flyout.Items.Count >= 2 ? flyout.Items.Count - 2 : flyout.Items.Count;
        flyout.Items.Insert(insertAt, miDir);

        if (pos.HasValue && double.IsFinite(pos.Value.X) && double.IsFinite(pos.Value.Y))
            flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pos.Value });
        else
            flyout.ShowAt(anchor);
    }

    private async Task ConfirmDeleteCacheEntriesAsync(List<OfflineEntry> entries, string label)
    {
        if (entries.Count == 0 || XamlRoot == null) return;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除缓存",
            Content = entries.Count == 1
                ? $"确定删除「{label}」及本地缓存文件？"
                : $"确定删除「{label}」共 {entries.Count} 项缓存及本地视频文件？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;
        foreach (var item in entries)
            CoreOfflineDownloadService.Instance.Remove(item, deleteFile: true);
        RefreshCacheUi();
        AppShell.ShowToast(entries.Count == 1 ? "已删除离线缓存" : $"已删除 {entries.Count} 项离线缓存");
    }

    private static bool IsButtonOrCheckBox(DependencyObject? d, DependencyObject stop)
    {
        for (; d != null && !ReferenceEquals(d, stop); d = VisualTreeHelper.GetParent(d))
            if (d is Button or CheckBox) return true;
        return false;
    }

    private void ActivateCacheGroup(CacheGroup grp)
    {
        if (_cacheEditMode)
        {
            var next = !grp.Episodes.All(e => e.IsSelected);
            foreach (var ep in grp.Episodes) ep.IsSelected = next;
            RefreshCacheUi();
            return;
        }
        if (grp.IsMulti)
        {
            _selectedCacheGroupKey = grp.Key;
            RefreshCacheUi();
            return;
        }
        ActivateCacheEntry(grp.Primary);
    }

    private void ActivateCacheEntry(OfflineEntry entry)
    {
        if (_cacheEditMode)
        {
            entry.IsSelected = !entry.IsSelected;
            RefreshCacheUi();
            return;
        }
        if (entry.IsComplete)
        {
            if (entry.HasPlayableMedia)
            {
                AppShell.OpenOffline(entry);
            }
            else
            {
                AppShell.ShowToast("缓存文件已移动或删除");
                entry.State = OfflineState.Failed;
                entry.Error = "文件已移动或删除";
                entry.Notify();
                RefreshCacheUi();
            }
        }
        else if (entry.State is OfflineState.Downloading or OfflineState.Queued)
        {
            CoreOfflineDownloadService.Instance.Pause(entry);
            RefreshCacheUi();
        }
        else
        {
            CoreOfflineDownloadService.Instance.Resume(entry);
            RefreshCacheUi();
        }
    }

    private void OnCacheSubTabChecked(object sender, RoutedEventArgs e)
    {
        if (CacheSubCompleted == null || CacheSubDownloading == null) return;
        var nextCompleted = CacheSubCompleted.IsChecked == true;
        if (_cacheCompletedTab == nextCompleted) return;
        _cacheCompletedTab = nextCompleted;
        _selectedCacheGroupKey = null;
        ExitCacheEditMode();
        RefreshCacheUi();
    }

    private void OnCacheBackFromGroupClick(object sender, RoutedEventArgs e)
    {
        _selectedCacheGroupKey = null;
        RefreshCacheUi();
    }

    private void OnCacheToggleEditClick(object sender, RoutedEventArgs e)
    {
        if (_cacheEditMode) ExitCacheEditMode();
        else _cacheEditMode = true;
        RefreshCacheUi();
    }

    private void OnCacheExitEditClick(object sender, RoutedEventArgs e)
    {
        ExitCacheEditMode();
        RefreshCacheUi();
    }

    private void ExitCacheEditMode()
    {
        _cacheEditMode = false;
        foreach (var e in ActiveCacheSource()) e.IsSelected = false;
    }

    private void OnCacheSelectAllClick(object sender, RoutedEventArgs e)
    {
        var groups = BuildCacheGroups();
        List<OfflineEntry> scope;
        if (!string.IsNullOrEmpty(_selectedCacheGroupKey))
            scope = groups.FirstOrDefault(g => string.Equals(g.Key, _selectedCacheGroupKey, StringComparison.OrdinalIgnoreCase))?.Episodes ?? new();
        else
            scope = groups.SelectMany(g => g.Episodes).ToList();

        var selectAll = scope.Any(x => !x.IsSelected);
        foreach (var item in scope) item.IsSelected = selectAll;
        RefreshCacheUi();
    }

    private async void OnCacheDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        var selected = ActiveCacheSource().Where(x => x.IsSelected).ToList();
        if (selected.Count == 0) { AppShell.ShowToast("请先勾选要删除的缓存项"); return; }

        var native = selected.Where(x => !x.IsExternalClientCache).ToList();
        var externalCount = selected.Count - native.Count;
        if (native.Count == 0)
        {
            AppShell.ShowToast("哔哩哔哩官方客户端离线缓存请在官方客户端内管理（原文件已保留）");
            ExitCacheEditMode();
            RefreshCacheUi();
            return;
        }

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "删除缓存",
            Content = $"确定删除选中的 {native.Count} 项缓存及本地视频文件？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;

        foreach (var item in native)
            CoreOfflineDownloadService.Instance.Remove(item, deleteFile: true);
        ExitCacheEditMode();
        RefreshCacheUi();
        AppShell.ShowToast(externalCount > 0
            ? $"已删除 {native.Count} 项；另有 {externalCount} 项官方客户端缓存未删除原文件"
            : $"已删除 {native.Count} 项离线缓存");
    }

    private async void OnImportVideoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            foreach (var ext in new[] { ".mp4", ".mkv", ".flv", ".avi", ".mov", ".webm", ".ts", ".m4v", ".wmv" })
                picker.FileTypeFilter.Add(ext);
            if (App.MainWindow != null)
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;

            CoreOfflineDownloadService.Instance.Import(files.Select(f => f.Path));
            _cacheCompletedTab = false;
            CacheSubDownloading.IsChecked = true;
            _selectedCacheGroupKey = null;
            RefreshCacheUi();
            AppShell.ShowToast($"已加入 {files.Count} 个导入任务（原文件保留）");
        }
        catch (Exception ex)
        {
            AppShell.ShowToast("导入失败：" + ex.Message);
        }
    }

    private void OnScanExternalCacheClick(object sender, RoutedEventArgs e)
    {
        AppShell.ShowToast("正在扫描哔哩哔哩官方客户端离线缓存…");
        _ = LoadCacheAsync();
    }

    private void OnOpenCacheDirClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DownloadDir);
        LinkLauncher.OpenInExplorer(AppPaths.DownloadDir);
    }

    private void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        CoreSvc.Session.Clear();
        AppShell.ShowToast("已退出登录");
        ShowLoggedOutOverview();
    }

    private void OnOpenFollowingClick(object sender, RoutedEventArgs e) { if (_myMid > 0) AppShell.OpenUserRelations(_myMid, _myName, showFollowers: false); }
    private void OnOpenFollowersClick(object sender, RoutedEventArgs e) { if (_myMid > 0) AppShell.OpenUserRelations(_myMid, _myName, showFollowers: true); }
}
