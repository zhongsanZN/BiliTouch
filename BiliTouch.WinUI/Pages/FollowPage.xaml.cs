using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace BiliTouch.WinUI.Pages;

public sealed partial class FollowPage : Page
{
    private readonly List<FollowUser> _allUps = new();
    private readonly ObservableCollection<FollowUser> _visibleUps = new();
    private readonly ObservableCollection<DynamicItem> _allDynamics = new();
    private readonly ObservableCollection<DynamicItem> _videoDynamics = new();

    private long _selectedMid; // 0 = 全部关注
    private int _activeTab;    // 0 = 综合, 1 = 仅视频
    private bool _cardWallMode;

    private string _allOffset = "";
    private bool _allHasMore = true;
    private bool _allLoading;
    private bool _allLoaded;

    private string _videoOffset = "";
    private bool _videoHasMore = true;
    private bool _videoLoading;
    private bool _videoLoaded;

    private bool _initialized;
    private bool _syncingTabs;
    private bool _suppressUpSelection;
    // 手动切换仅影响本轮浏览。下次刷新始终先显示未读。
    private FollowSortMode _sortMode = FollowSortMode.UnreadFirst;
    private readonly Dictionary<long, bool> _reportedUnread = new();

    private WinUiModuleGestures? _gestures;
    private WinUiHorizontalSwipe? _swipe;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;
    public FrameworkElement LeftUpPaneElement => DesktopLeftPane;
    public FrameworkElement TabletUpStripElement => TabletUpStrip;

    public FollowPage()
    {
        InitializeComponent();
        _syncingTabs = true;
        TabModeAll.IsChecked = true;
        _syncingTabs = false;
        UpListView.ItemsSource = _visibleUps;
        UpListView.ContainerContentChanging += OnUpContainerChanging;
        AllDynamicRepeater.ItemsSource = _allDynamics;
        VideoDynamicRepeater.ItemsSource = _videoDynamics;
        FollowVideoWall.LoadMoreRequested += () => _ = LoadVideoFeedAsync(reset: false);
        FollowVideoWall.RetryRequested += () => { _firstFeed = null; _ = LoadVideoFeedAsync(reset: true); };
        _cardWallMode = CoreSvc.Settings.FollowCardWall;

        CoreSvc.Session.AccountChanged += (_, _) => CoreHost.PostToUi(() =>
        {
            InvalidateFeeds();
            InvalidateFollowList();
            FollowCountText.Text = "";
            _selectedMid = 0;
            _upLatestDynKey.Clear();
            _upLatestTs.Clear();
            _upFollowOrder.Clear();
            _allUps.Clear();
            _visibleUps.Clear();
            _allDynamics.Clear();
            _videoDynamics.Clear();
            FollowVideoWall.Clear();
            FollowingLiveItems.Children.Clear();
            FollowingLiveCard.Visibility = Visibility.Collapsed;
            if (_initialized) _ = ReloadAllAsync();
        });
        UserStateBus.Instance.SubscribeFollow(this, static (p, ev) => { p.InvalidateFollowList(); if (p._initialized) _ = p.ReloadAllAsync(); });
        UserStateBus.Instance.SubscribeDynamicPublished(this, static (p, item) =>
        {
            if (p._initialized && p._selectedMid == 0)
                p._allDynamics.Insert(0, item);
        });
        UserStateBus.Instance.SubscribeDynamicMutated(this, static (p, m) =>
        {
            foreach (var list in new[] { p._allDynamics, p._videoDynamics })
            {
                var target = list.FirstOrDefault(x => string.Equals(x.Id, m.DynamicId, StringComparison.Ordinal));
                if (target != null && !ReferenceEquals(target, m.AlreadyAppliedTo))
                {
                    if (m.Liked.HasValue && target.IsLiked != m.Liked.Value)
                    {
                        target.IsLiked = m.Liked.Value;
                        target.LikeCount = Math.Max(0, target.LikeCount + (m.Liked.Value ? 1 : -1));
                    }
                    if (m.CommentDelta != 0) target.CommentCount = Math.Max(0, target.CommentCount + m.CommentDelta);
                    if (m.RepostDelta != 0) target.ForwardCount = Math.Max(0, target.ForwardCount + m.RepostDelta);
                }
            }
        });
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_gestures == null)
        {
            _gestures = WinUiModuleGestures.Install(
                FeedHost,
                FeedHost,
                GetActiveScrollViewer,
                ReloadAllAsync);

            _swipe = WinUiHorizontalSwipe.Install(
                FeedHost,
                [AllDynamicScroller, VideoFeedPane],
                () => _activeTab,
                SetActiveTab,
                TabBarHost,
                OnSwipeProgress);
        }

        UpdateToolbarStyles();
        PositionTabIndicator(_activeTab);
        if (!_initialized)
        {
            _initialized = true;
            await ReloadAllAsync();
        }
    }

    private ScrollViewer? GetActiveScrollViewer()
    {
        if (_activeTab == 0) return AllDynamicScroller;
        return _cardWallMode ? FollowVideoWall.InnerScrollViewer : VideoDynamicScroller;
    }

    public void OnNavReselected()
    {
        var sc = GetActiveScrollViewer();
        if (sc != null && sc.VerticalOffset > 60)
            sc.ChangeView(null, 0, null, disableAnimation: false);
        else
            _ = ReloadAllAsync();
    }

    private int _reloadGeneration;

    public async Task ReloadAllAsync()
    {
        var generation = ++_reloadGeneration;
        var account = CoreSvc.Session.CaptureAccount();
        bool Current() => generation == _reloadGeneration && account.IsCurrent;
        if (!CoreSvc.Session.HasLogin)
        {
            NotLoggedInPanel.Visibility = Visibility.Visible;
            MainContentGrid.Visibility = Visibility.Collapsed;
            FollowCountText.Text = "";
            return;
        }

        NotLoggedInPanel.Visibility = Visibility.Collapsed;
        MainContentGrid.Visibility = Visibility.Visible;

        // 正文优先进入限速队列。刷新手势只等当前标签，不等关注分页、红点或直播。
        InvalidateFeeds();
        if (_selectedMid == 0) _upLatestDynKey.Clear();
        if (!_sidebarLoading)
        {
            _readThisRefresh.Clear();
            _readAllThisRefresh = false;
            _reportedUnread.Clear();
        }
        var restoreUnread = _sortMode != FollowSortMode.UnreadFirst;
        _sortMode = FollowSortMode.UnreadFirst;
        var feed = _activeTab == 0 ? LoadAllFeedAsync(reset: true) : LoadVideoFeedAsync(reset: true);
        _ = LoadFollowingLiveAsync(Current);
        if (restoreUnread) ApplyUpSortAndFilter();
        else UpdateSortChipsUi();
        if (!_sidebarLoading) _ = LoadFollowUsersAsync();
        await feed;
    }

    private void InvalidateFeeds()
    {
        ++_allFeedGen;
        ++_videoFeedGen;
        _firstFeed = null;
        _allLoaded = _videoLoaded = _allLoading = _videoLoading = false;
        AllLoadingRing.IsActive = VideoLoadingRing.IsActive = false;
        FollowVideoWall.SetLoadingMore(false);
    }

    private int _sidebarGeneration;
    private bool _sidebarLoading;
    private long _followListExpires;
    private readonly HashSet<long> _readThisRefresh = new();
    private bool _readAllThisRefresh;

    private void InvalidateFollowList()
    {
        ++_sidebarGeneration;
        _sidebarLoading = false;
        _followListExpires = 0;
        _reportedUnread.Clear();
        _readThisRefresh.Clear();
        _readAllThisRefresh = false;
    }

    private readonly Dictionary<long, string> _upLatestDynKey = new();

    private async Task LoadFollowingLiveAsync(Func<bool> current)
    {
        try
        {
            var (ok, _, lives) = await CoreSvc.Api.GetFollowingLiveAsync();
            if (!current()) return;
            var count = FollowingLiveStrip.Populate(FollowingLiveItems, ok ? lives : null, compact: false);
            FollowingLiveHeader.Text = $"正在直播 ({count})";
            FollowingLiveCard.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (current()) FollowingLiveCard.Visibility = Visibility.Collapsed;
            CoreHost.ReportError(ex);
        }
    }

    private async Task LoadFollowUsersAsync()
    {
        if (!long.TryParse(CoreSvc.Session.Current.DedeUserID, out var myMid) || myMid <= 0) return;
        var account = CoreSvc.Session.CaptureAccount();
        var generation = ++_sidebarGeneration;
        bool Current() => generation == _sidebarGeneration && account.IsCurrent;
        _sidebarLoading = true;
        try
        {
            // 短时间内刷新只更新红点，关注变更和切号都会立即失效。
            if (Environment.TickCount64 >= _followListExpires)
            {
                var users = new List<FollowUser> { new() { Mid = 0, Name = "全部关注" } };
                var seenMids = new HashSet<long>();
                var cold = _allUps.Count == 0;
                bool complete = true;
                for (var page = 1; page <= 20; page++)
                {
                    var (ok, _, list) = await CoreSvc.Api.GetFollowingsAsync(myMid, page, 50);
                    if (!Current()) return;
                    if (!ok || list == null) { complete = false; break; }
                    var before = users.Count;
                    foreach (var u in list)
                        if (u.Mid > 0 && seenMids.Add(u.Mid)) users.Add(u);
                    if (list.Count < 50 || users.Count == before) break;
                    if (cold && page == 1) ShowFollowList(users, partial: true);
                }
                if (complete || (cold && users.Count > 1)) ShowFollowList(users, !complete);
                if (complete) _followListExpires = Environment.TickCount64 + 180_000;
            }

            if (_allUps.Count <= 1 || _readAllThisRefresh) return;
            var unread = await CoreSvc.Api.GetDynamicUnreadStateAsync();
            if (!Current() || !unread.ok || _readAllThisRefresh) return;
            foreach (var entry in unread.authors) _reportedUnread[entry.Key] = entry.Value;
            var changed = false;
            foreach (var u in _allUps)
                changed |= UpdateUnread(u);
            if (changed) ApplyUpSortAndFilter();
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally
        {
            if (generation == _sidebarGeneration) _sidebarLoading = false;
        }
    }

    // 门户和正文可能以任意顺序返回。用户本轮已读操作优先，缺少门户数据才用本地基准。
    private bool UpdateUnread(FollowUser u)
    {
        if (u.Mid == 0) return false;
        bool unread;
        if (_readAllThisRefresh || _readThisRefresh.Contains(u.Mid)) unread = false;
        else if (!_reportedUnread.TryGetValue(u.Mid, out unread))
        {
            if (!_upLatestDynKey.TryGetValue(u.Mid, out var key) ||
                !DynamicSeenStore.TryGet(u.Mid, out var seen)) return false;
            unread = seen != key;
        }
        if ((u.NewCount > 0) == unread) return false;
        u.NewCount = unread ? 1 : 0;
        return true;
    }

    private void ShowFollowList(List<FollowUser> users, bool partial)
    {
        var previous = _allUps.ToDictionary(u => u.Mid, u => u.NewCount);
        foreach (var u in users)
        {
            if (previous.TryGetValue(u.Mid, out var count)) u.NewCount = count;
            UpdateUnread(u);
        }
        _upFollowOrder.Clear();
        _allUps.Clear();
        _allUps.AddRange(users);
        FollowCountText.Text = partial ? $"· 已加载 {users.Count - 1} 位 UP" : $"· 关注 {users.Count - 1} 位 UP";
        ApplyUpSortAndFilter();
    }

    private readonly Dictionary<long, long> _upLatestTs = new();
    private readonly Dictionary<long, int> _upFollowOrder = new();
    private int _allFeedGen;
    private int _videoFeedGen;

    private void ApplyUpSortAndFilter()
    {
        var kw = UpSearchBox.Text.Trim();
        var mode = _sortMode;
        for (var i = 1; i < _allUps.Count; i++)
        {
            if (!_upFollowOrder.ContainsKey(_allUps[i].Mid))
                _upFollowOrder[_allUps[i].Mid] = i;
        }
        var rest = _allUps.Skip(1)
            .Where(u => string.IsNullOrEmpty(kw) || u.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var ordered = FollowSorting.Arrange(rest, _upLatestTs, _upFollowOrder, mode);

        _suppressUpSelection = true;
        try
        {
            if (_allUps.Count > 0) ordered.Insert(0, _allUps[0]);
            if (!_visibleUps.SequenceEqual(ordered))
            {
                _visibleUps.Clear();
                foreach (var u in ordered) _visibleUps.Add(u);
            }

            var selected = _visibleUps.FirstOrDefault(u => u.Mid == _selectedMid) ?? _visibleUps.FirstOrDefault();
            if (selected != null && !ReferenceEquals(UpListView.SelectedItem, selected))
                UpListView.SelectedItem = selected;
        }
        finally
        {
            _suppressUpSelection = false;
        }

        RebuildTabletStrip();
        UpdateSortChipsUi();
    }

    private void RebuildTabletStrip()
    {
        TabletUpItems.Children.Clear();
        foreach (var u in _visibleUps.Take(32))
        {
            var user = u;
            var selected = user.Mid == _selectedMid;
            var sp = new StackPanel { Width = 60, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };

            UIElement inner;
            if (user.Mid == 0)
            {
                inner = new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), BiliIcons.DynamicPath),
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    Fill = Application.Current.Resources[selected ? "BiliAccentBrush" : "BiliTextSecondaryBrush"] as Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                var avatar = new Image { Stretch = Stretch.UniformToFill };
                if (!string.IsNullOrEmpty(user.Face))
                {
                    WinUiImageCache.SetDecodeWidth(avatar, 96);
                    WinUiImageCache.SetUrl(avatar, user.Face);
                }
                inner = avatar;
            }

            var ringGrid = new Grid { Width = 48, Height = 48 };
            var circle = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(23),
                Background = Application.Current.Resources[selected ? "BiliAccentSoftFillBrush" : "BiliPlaceholderBrush"] as Brush,
                BorderBrush = selected ? Application.Current.Resources["BiliAccentBrush"] as Brush : null,
                BorderThickness = new Thickness(selected ? 2 : 0),
                Child = inner
            };
            ringGrid.Children.Add(circle);
            if (user.NewCount > 0)
            {
                ringGrid.Children.Add(new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = Application.Current.Resources["BiliUnreadDotBrush"] as Brush,
                    Stroke = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
                    StrokeThickness = 1.5,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 1, 0)
                });
            }

            sp.Children.Add(ringGrid);
            sp.Children.Add(new TextBlock
            {
                Text = user.Name,
                FontSize = 11.5,
                FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = Application.Current.Resources[selected ? "BiliAccentTextBrush" : "BiliTextPrimaryBrush"] as Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var btn = new Button
            {
                Content = sp,
                Padding = new Thickness(4, 2, 4, 2),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            btn.Click += (_, _) => SelectUp(user);
            TabletUpItems.Children.Add(btn);
        }
    }

    private void OnUpContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is FollowUser u && args.ItemContainer.ContentTemplateRoot is Grid g && g.Children.Count >= 2 && g.Children[1] is Border b && b.Child is Grid avatarGrid && avatarGrid.Children.Count >= 2 && avatarGrid.Children[1] is Image img)
        {
            if (u.Mid == 0 || string.IsNullOrEmpty(u.Face))
            {
                img.Source = null;
                if (avatarGrid.Children[0] is FontIcon fi)
                {
                    fi.Glyph = u.Mid == 0 ? "\uE716" : "\uE77B";
                    fi.Visibility = Visibility.Visible;
                }
            }
            else
            {
                if (avatarGrid.Children[0] is FontIcon fi) fi.Visibility = Visibility.Collapsed;
                WinUiImageCache.SetDecodeWidth(img, 96);
                WinUiImageCache.SetUrl(img, u.Face);
            }
        }
    }

    private void OnUpSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUpSelection) return;
        if (UpListView.SelectedItem is FollowUser u) SelectUp(u);
    }

    private void SelectUp(FollowUser u)
    {
        // 点击未读 UP 原地消除红点并持久化至 DynamicSeenStore，刷新后不再复燃
        if (u.Mid > 0) _readThisRefresh.Add(u.Mid);
        _selectedMid = u.Mid;
        var cleared = UpdateUnread(u);
        if (u.Mid > 0 && _upLatestDynKey.TryGetValue(u.Mid, out var latestKey) && !string.IsNullOrEmpty(latestKey))
        {
            DynamicSeenStore.Set(u.Mid, latestKey);
            DynamicSeenStore.Flush();
        }
        if (cleared && _sortMode == FollowSortMode.UnreadFirst) ApplyUpSortAndFilter();
        else RebuildTabletStrip();
        InvalidateFeeds();
        if (_activeTab == 0) _ = LoadAllFeedAsync(reset: true);
        else _ = LoadVideoFeedAsync(reset: true);
    }

    // 全部关注的两个标签来自同一个 feed/all。只共享本轮首页，单 UP 投稿和翻页各走自己的游标。
    private Task<(bool ok, string? err, List<DynamicItem>? items, string? nextOffset, bool hasMore)>? _firstFeed;

    private async Task<(bool ok, string? err, List<DynamicItem>? items, string? nextOffset, bool hasMore)>
        FirstFeedAsync()
    {
        var pending = _firstFeed ??= CoreSvc.Api.GetDynamicFeedFullAsync();
        var result = await pending;
        if (!result.ok && _firstFeed == pending) _firstFeed = null;
        return result;
    }

    private async Task<(bool ok, string? err, List<VideoItem>? items, string? nextOffset, bool hasMore)>
        LoadFollowVideosAsync(bool reset, int generation, Func<bool> current)
    {
        var offset = _videoOffset;
        // 图文密集时第一屏可能没有任何视频，不能把空白页误报为没有视频。
        for (var attempt = 0; ; attempt++)
        {
            var page = reset && attempt == 0
                ? await FirstFeedAsync()
                : await CoreSvc.Api.GetDynamicFeedFullAsync(offset);
            var videos = page.items?.Where(d => d.Video != null).Select(d => d.Video!).ToList();
            if (!page.ok || videos is not { Count: 0 } || !page.hasMore ||
                string.IsNullOrEmpty(page.nextOffset) || page.nextOffset == offset ||
                attempt >= 2 || generation != _videoFeedGen || !current())
                return (page.ok, page.err, videos, page.nextOffset, page.hasMore);
            offset = page.nextOffset;
        }
    }

    private async Task LoadAllFeedAsync(bool reset)
    {
        if (!CoreSvc.Session.HasLogin) return;
        if (!reset && (!_allLoaded || _allLoading || !_allHasMore)) return;

        var myGen = ++_allFeedGen;
        var account = CoreSvc.Session.CaptureAccount();
        var targetMid = _selectedMid;
        _allLoading = true;
        if (reset)
        {
            _allOffset = "";
            _allHasMore = true;
            _allDynamics.Clear();
            AllEmptyText.Visibility = Visibility.Collapsed;
            AllLoadingRing.IsActive = true;
        }

        try
        {
            var (ok, err, list, next, hasMore) = reset && targetMid == 0
                ? await FirstFeedAsync()
                : await CoreSvc.Api.GetDynamicFeedFullAsync(string.IsNullOrEmpty(_allOffset) ? null : _allOffset, targetMid);
            if (myGen != _allFeedGen || !account.IsCurrent) return;

            _allOffset = next ?? "";
            _allHasMore = hasMore && !string.IsNullOrEmpty(_allOffset);
            _allLoaded = true;
            if (!ok || list == null || list.Count == 0)
            {
                if (reset)
                {
                    AllEmptyText.Text = err ?? "暂无动态内容";
                    AllEmptyText.Visibility = Visibility.Visible;
                }
                return;
            }
            var tsChanged = false;
            var baselineAdded = false;
            var unreadChanged = false;
            foreach (var d in list)
            {
                _allDynamics.Add(d);
                if (d.AuthorMid > 0)
                {
                    var key = !string.IsNullOrEmpty(d.Video?.Bvid) ? d.Video.Bvid : d.Id;
                    if (!string.IsNullOrEmpty(key) && !_upLatestDynKey.ContainsKey(d.AuthorMid))
                    {
                        _upLatestDynKey[d.AuthorMid] = key;
                        if (targetMid == 0)
                        {
                            if (!DynamicSeenStore.TryGet(d.AuthorMid, out _) ||
                                _readAllThisRefresh || _readThisRefresh.Contains(d.AuthorMid))
                            {
                                // 首次建立本地基准，避免首次启动满屏红点
                                DynamicSeenStore.Set(d.AuthorMid, key);
                                baselineAdded = true;
                            }
                            var up = _allUps.FirstOrDefault(x => x.Mid == d.AuthorMid);
                            if (up != null) unreadChanged |= UpdateUnread(up);
                        }
                        else if (targetMid == d.AuthorMid)
                        {
                            DynamicSeenStore.Set(d.AuthorMid, key);
                            baselineAdded = true;
                        }
                    }
                    if (d.PubTs > 0 && (!_upLatestTs.TryGetValue(d.AuthorMid, out var prev) || d.PubTs > prev))
                    {
                        _upLatestTs[d.AuthorMid] = d.PubTs;
                        tsChanged = true;
                    }
                }
            }
            if (baselineAdded) DynamicSeenStore.Flush();
            if (unreadChanged || (reset && targetMid == 0 && tsChanged && _sortMode != FollowSortMode.FollowOrder))
                ApplyUpSortAndFilter();
        }
        finally
        {
            if (myGen == _allFeedGen)
            {
                _allLoading = false;
                AllLoadingRing.IsActive = false;
            }
        }
    }

    private async Task LoadVideoFeedAsync(bool reset)
    {
        if (!CoreSvc.Session.HasLogin) return;
        if (!reset && (!_videoLoaded || _videoLoading || !_videoHasMore)) return;

        var myGen = ++_videoFeedGen;
        var account = CoreSvc.Session.CaptureAccount();
        var targetMid = _selectedMid;
        _videoLoading = true;
        if (reset)
        {
            _videoOffset = "";
            _videoHasMore = true;
            _videoDynamics.Clear();
            FollowVideoWall.Clear();
            VideoEmptyText.Visibility = Visibility.Collapsed;
            VideoLoadingRing.IsActive = true;
            if (_cardWallMode) FollowVideoWall.ShowLoading("正在加载动态视频…");
        }
        else if (_cardWallMode)
        {
            FollowVideoWall.SetLoadingMore(true);
        }

        try
        {
            var (ok, err, vids, next, hasMore) = targetMid > 0
                ? await LoadSingleUpVideosAsync(targetMid, _videoOffset)
                : await LoadFollowVideosAsync(reset, myGen, () => account.IsCurrent);
            if (myGen != _videoFeedGen || !account.IsCurrent) return;

            _videoOffset = next ?? "";
            _videoHasMore = hasMore && !string.IsNullOrEmpty(_videoOffset);
            _videoLoaded = true;
            if (!ok || vids == null || vids.Count == 0)
            {
                if (reset)
                {
                    VideoEmptyText.Text = err ?? "暂无视频动态";
                    VideoEmptyText.Visibility = Visibility.Visible;
                    FollowVideoWall.ShowEmpty(err ?? "暂无视频动态", showRetry: true);
                }
                return;
            }

            if (reset) FollowVideoWall.SetItems(vids);
            else FollowVideoWall.AppendItems(vids);

            var tsChanged = false;
            foreach (var v in vids)
            {
                if (v.OwnerMid > 0 && v.Pubdate > 0 && (!_upLatestTs.TryGetValue(v.OwnerMid, out var prev) || v.Pubdate > prev))
                {
                    _upLatestTs[v.OwnerMid] = v.Pubdate;
                    tsChanged = true;
                }
                _videoDynamics.Add(new DynamicItem
                {
                    Id = v.Bvid,
                    Kind = DynamicKind.Video,
                    AuthorMid = v.OwnerMid,
                    AuthorName = v.Author,
                    AuthorFace = v.AuthorFace,
                    PubTimeText = v.PubText,
                    PubAction = "投稿了视频",
                    Video = v
                });
            }
            if (reset && targetMid == 0 && tsChanged && _sortMode != FollowSortMode.FollowOrder)
                ApplyUpSortAndFilter();
        }
        finally
        {
            if (myGen == _videoFeedGen)
            {
                _videoLoading = false;
                VideoLoadingRing.IsActive = false;
                FollowVideoWall.SetLoadingMore(false);
            }
        }
    }

    private static async Task<(bool ok, string? err, List<VideoItem>? items, string nextOffset, bool hasMore)> LoadSingleUpVideosAsync(long mid, string offset)
    {
        var page = int.TryParse(offset, out var p) && p > 0 ? p : 1;
        var res = await CoreSvc.Api.GetSpaceVideosAsync(mid, page, 30);
        return (res.ok, res.err, res.items, (page + 1).ToString(), res.items != null && res.items.Count >= 20);
    }

    private void SetActiveTab(int idx)
    {
        _activeTab = Math.Clamp(idx, 0, 1);
        _syncingTabs = true;
        TabModeAll.IsChecked = _activeTab == 0;
        TabModeVideo.IsChecked = _activeTab == 1;
        _syncingTabs = false;

        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_activeTab);
        }
        else
        {
            AllDynamicScroller.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            VideoFeedPane.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateToolbarStyles();
        PositionTabIndicator(_activeTab);

        if (_activeTab == 0 && !_allLoaded && !_allLoading) _ = LoadAllFeedAsync(reset: true);
        if (_activeTab == 1 && !_videoLoaded && !_videoLoading) _ = LoadVideoFeedAsync(reset: true);
    }

    private void OnModeTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SetActiveTab(idx);
    }

    private void OnSwipeProgress(int fromIdx, int toIdx, double progress)
    {
        RadioButton[] tabs = [TabModeAll, TabModeVideo];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabBarHost, progress);
    }

    private void PositionTabIndicator(int idx, bool animate = true)
    {
        RadioButton[] tabs = [TabModeAll, TabModeVideo];
        var target = tabs[Math.Clamp(idx, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private void UpdateToolbarStyles()
    {
        var onBg = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush;
        var onFg = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var offBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        var offFg = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;

        LayoutToggleBtn.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        LayoutToggleBtn.Background = _cardWallMode ? onBg : offBg;
        LayoutToggleBtn.Foreground = _cardWallMode ? onFg : offFg;
        LayoutToggleText.Text = _cardWallMode ? "动态卡" : "卡片墙";
        LayoutToggleIcon.Glyph = _cardWallMode ? "\uE8FD" : "\uF0E2";

        VideoDynamicScroller.Visibility = _cardWallMode ? Visibility.Collapsed : Visibility.Visible;
        FollowVideoWall.Visibility = _cardWallMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSortChipsUi()
    {
        var mode = _sortMode;
        var onBg = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush;
        var onFg = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var offBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var offFg = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;

        SortRecentBtn.Background = mode == FollowSortMode.RecentUpdate ? onBg : offBg;
        SortRecentBtn.Foreground = mode == FollowSortMode.RecentUpdate ? onFg : offFg;
        SortUnreadBtn.Background = mode == FollowSortMode.UnreadFirst ? onBg : offBg;
        SortUnreadBtn.Foreground = mode == FollowSortMode.UnreadFirst ? onFg : offFg;
        SortOrderBtn.Background = mode == FollowSortMode.FollowOrder ? onBg : offBg;
        SortOrderBtn.Foreground = mode == FollowSortMode.FollowOrder ? onFg : offFg;
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 780;
        DesktopLeftPane.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        LeftRailCol.Width = narrow ? new GridLength(0) : new GridLength(256);
        TabletUpStrip.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        PositionTabIndicator(_activeTab);
    }

    private void OnAllScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_allLoading && _allHasMore && AllDynamicScroller.ScrollableHeight > 120 &&
            AllDynamicScroller.VerticalOffset >= AllDynamicScroller.ScrollableHeight - 400)
        {
            _ = LoadAllFeedAsync(reset: false);
        }
    }

    private void OnVideoScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_videoLoading && _videoHasMore && VideoDynamicScroller.ScrollableHeight > 120 &&
            VideoDynamicScroller.VerticalOffset >= VideoDynamicScroller.ScrollableHeight - 400)
        {
            _ = LoadVideoFeedAsync(reset: false);
        }
    }

    private void OnUpSearchChanged(object sender, TextChangedEventArgs e) => ApplyUpSortAndFilter();

    private void OnLayoutToggleClick(object sender, RoutedEventArgs e)
    {
        _cardWallMode = !_cardWallMode;
        CoreSvc.Settings.FollowCardWall = _cardWallMode;
        CoreSvc.Settings.Save();
        UpdateToolbarStyles();
        if (!_videoLoaded && !_videoLoading) _ = LoadVideoFeedAsync(reset: true);
    }

    private void OnSortRecentClick(object sender, RoutedEventArgs e) { _sortMode = FollowSortMode.RecentUpdate; ApplyUpSortAndFilter(); }
    private void OnSortUnreadClick(object sender, RoutedEventArgs e) { _sortMode = FollowSortMode.UnreadFirst; ApplyUpSortAndFilter(); }
    private void OnSortOrderClick(object sender, RoutedEventArgs e) { _sortMode = FollowSortMode.FollowOrder; ApplyUpSortAndFilter(); }
    private void OnMarkAllReadClick(object sender, RoutedEventArgs e)
    {
        _readAllThisRefresh = true;
        foreach (var u in _allUps)
        {
            u.NewCount = 0;
            if (u.Mid > 0 && _upLatestDynKey.TryGetValue(u.Mid, out var key) && !string.IsNullOrEmpty(key))
                DynamicSeenStore.Set(u.Mid, key);
        }
        DynamicSeenStore.Flush();
        ApplyUpSortAndFilter();
        AppShell.ShowToast("已全部标记为已读");
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = ReloadAllAsync();
    private void OnLoginClick(object sender, RoutedEventArgs e) => AppShell.OpenLogin();
    private void OnPublishClick(object sender, RoutedEventArgs e) => AppShell.OpenDynamicPublish();

    /// <summary>仅用于 --ui-audit 离线视觉验收：在隔离无登录配置下预览动态页真实排版与动态卡渲染效果。</summary>
    internal void LoadAuditPreview(VideoItem? sampleVideo)
    {
        _initialized = true;
        NotLoggedInPanel.Visibility = Visibility.Collapsed;
        MainContentGrid.Visibility = Visibility.Visible;
        AllEmptyText.Visibility = Visibility.Collapsed;
        AllLoadingRing.IsActive = false;

        _allUps.Clear();
        _allUps.Add(new FollowUser { Mid = 0, Name = "全部关注", Face = "" });
        _allUps.Add(new FollowUser { Mid = 1001, Name = sampleVideo?.Author ?? "影视飓风", Face = sampleVideo?.AuthorFace ?? "", NewCount = 2 });
        _allUps.Add(new FollowUser { Mid = 1002, Name = "极客湾Geekerwan", Face = "", NewCount = 1 });
        _allUps.Add(new FollowUser { Mid = 1003, Name = "老师好我叫何同学", Face = "", NewCount = 0 });
        FollowCountText.Text = "· 关注 3 位 UP";
        ApplyUpSortAndFilter();

        _allDynamics.Clear();
        _allDynamics.Add(new DynamicItem
        {
            Id = "audit-dyn-1",
            Kind = DynamicKind.Video,
            AuthorMid = sampleVideo?.OwnerMid ?? 1001,
            AuthorName = sampleVideo?.Author ?? "影视飓风",
            AuthorFace = sampleVideo?.AuthorFace ?? "",
            PubTimeText = "12 分钟前",
            PubAction = "投稿了视频",
            Text = "本期带来了全新的 4K 120Hz 硬件解码管线实测，感谢 @极客湾Geekerwan 和各位观众老爷的支持！欢迎在评论区聊聊体验~",
            LikeCount = 18420,
            CommentCount = 1236,
            ForwardCount = 540,
            Video = sampleVideo ?? new VideoItem
            {
                Bvid = "BV1xx411c7mD",
                Title = "BiliTouch v0.4 WinUI 3 全硬件直出管线实测体验",
                Author = "影视飓风",
                Duration = "10:25"
            }
        });
        _allDynamics.Add(new DynamicItem
        {
            Id = "audit-dyn-2",
            Kind = DynamicKind.Forward,
            AuthorMid = 1002,
            AuthorName = "极客湾Geekerwan",
            PubTimeText = "2 小时前",
            PubAction = "转发动态",
            Text = "实测 WinUI 3 + libmpv D3D11 零拷贝与 Win2D 硬件弹幕确实丝滑，@BiliTouch 触控跟手手感很扎实！",
            LikeCount = 6320,
            CommentCount = 412,
            ForwardCount = 188,
            Original = new DynamicItem
            {
                AuthorName = "哔哩哔哩技术团队",
                Text = "桌面触控与平板大屏体验持续打磨中，欢迎大家反馈建议与皮肤主题创意。",
                Video = sampleVideo
            }
        });
    }
}
