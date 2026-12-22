using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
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
    private bool _allowFeedSortOnce;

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
        FollowVideoWall.RetryRequested += () => _ = LoadVideoFeedAsync(reset: true);
        _cardWallMode = CoreSvc.Settings.FollowCardWall;

        CoreSvc.Session.AccountChanged += (_, _) => CoreHost.PostToUi(() => _ = ReloadAllAsync());
        UserStateBus.Instance.SubscribeFollow(this, static (p, ev) => { if (p._initialized) _ = p.ReloadAllAsync(); });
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

    public async Task ReloadAllAsync()
    {
        if (!CoreSvc.Session.HasLogin)
        {
            NotLoggedInPanel.Visibility = Visibility.Visible;
            MainContentGrid.Visibility = Visibility.Collapsed;
            FollowCountText.Text = "";
            return;
        }

        NotLoggedInPanel.Visibility = Visibility.Collapsed;
        MainContentGrid.Visibility = Visibility.Visible;

        await LoadFollowUsersAsync();
        _ = LoadFollowingLiveAsync();
        _allowFeedSortOnce = _selectedMid == 0;
        _allLoaded = false;
        _videoLoaded = false;
        if (_activeTab == 0) await LoadAllFeedAsync(reset: true);
        else await LoadVideoFeedAsync(reset: true);
    }

    private readonly Dictionary<long, string> _upLatestDynKey = new();

    private async Task LoadFollowingLiveAsync()
    {
        try
        {
            var (ok, _, lives) = await CoreSvc.Api.GetFollowingLiveAsync();
            FollowingLiveItems.Children.Clear();
            if (!ok || lives == null || lives.Count == 0)
            {
                FollowingLiveCard.Visibility = Visibility.Collapsed;
                return;
            }
            FollowingLiveHeader.Text = $"正在直播 ({lives.Count})";
            FollowingLiveCard.Visibility = Visibility.Visible;
            foreach (var lv in lives)
            {
                var item = lv;
                var avatar = new Image { Stretch = Stretch.UniformToFill };
                WinUiImageCache.SetDecodeWidth(avatar, 96);
                WinUiImageCache.SetUrl(avatar, !string.IsNullOrWhiteSpace(item.AuthorFace) ? item.AuthorFace : item.Cover);

                var avatarRing = new Border
                {
                    Width = 42,
                    Height = 42,
                    CornerRadius = new CornerRadius(21),
                    BorderThickness = new Thickness(2),
                    BorderBrush = Application.Current.Resources["BiliAccentBrush"] as Brush,
                    Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = avatar
                };

                var col = new StackPanel { Width = 96, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
                col.Children.Add(avatarRing);
                col.Children.Add(new TextBlock
                {
                    Text = item.Author,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                col.Children.Add(new TextBlock
                {
                    Text = item.Title,
                    FontSize = 10.5,
                    Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var chip = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6),
                    CornerRadius = new CornerRadius(10),
                    Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush,
                    Child = col
                };
                ToolTipService.SetToolTip(chip, $"{item.Author}：{item.Title}");
                chip.Tapped += (_, _) =>
                {
                    if (item.RoomId > 0) AppShell.OpenLiveRoom(item.RoomId, item.Title);
                };
                FollowingLiveItems.Children.Add(chip);
            }
        }
        catch { FollowingLiveCard.Visibility = Visibility.Collapsed; }
    }

    private async Task LoadFollowUsersAsync()
    {
        _allUps.Clear();
        _allUps.Add(new FollowUser { Mid = 0, Name = "全部关注", Face = "" });

        if (long.TryParse(CoreSvc.Session.Current.DedeUserID, out var myMid) && myMid > 0)
        {
            // 分页拉取全部关注 UP（突破原先只拉第 1 页 50 位的限制，上限 20 页 = 1000 位）
            var seenMids = new HashSet<long>();
            for (var page = 1; page <= 20; page++)
            {
                var (ok, _, list) = await CoreSvc.Api.GetFollowingsAsync(myMid, page, 50);
                if (!ok || list == null || list.Count == 0) break;
                var added = 0;
                foreach (var u in list)
                {
                    if (u.Mid > 0 && seenMids.Add(u.Mid))
                    {
                        _allUps.Add(u);
                        added++;
                    }
                }
                if (list.Count < 50 || added == 0) break;
            }

            var unread = await CoreSvc.Api.GetDynamicUnreadAuthorsAsync();
            foreach (var u in _allUps)
                if (u.Mid > 0 && unread.Contains(u.Mid)) u.NewCount = 1;
        }

        FollowCountText.Text = $"· 关注 {Math.Max(0, _allUps.Count - 1)} 位 UP";
        ApplyUpSortAndFilter();
    }

    private readonly Dictionary<long, long> _upLatestTs = new();
    private readonly Dictionary<long, int> _upFollowOrder = new();
    private int _allFeedGen;
    private int _videoFeedGen;

    private void ApplyUpSortAndFilter()
    {
        var kw = UpSearchBox.Text.Trim();
        var mode = CoreSvc.Settings.FollowSortMode;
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
            _visibleUps.Clear();
            if (_allUps.Count > 0) _visibleUps.Add(_allUps[0]);
            foreach (var u in ordered) _visibleUps.Add(u);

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
        _allowFeedSortOnce = false;
        _selectedMid = u.Mid;
        if (u.NewCount > 0) u.NewCount = 0;
        if (u.Mid > 0 && _upLatestDynKey.TryGetValue(u.Mid, out var latestKey) && !string.IsNullOrEmpty(latestKey))
        {
            DynamicSeenStore.Set(u.Mid, latestKey);
            DynamicSeenStore.Flush();
        }
        RebuildTabletStrip();
        _allLoaded = false;
        _videoLoaded = false;
        if (_activeTab == 0) _ = LoadAllFeedAsync(reset: true);
        else _ = LoadVideoFeedAsync(reset: true);
    }

    private async Task LoadAllFeedAsync(bool reset)
    {
        if (!CoreSvc.Session.HasLogin) return;
        if (!reset && (_allLoading || !_allHasMore)) return;

        var myGen = ++_allFeedGen;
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
            var (ok, err, list, next, hasMore) = await CoreSvc.Api.GetDynamicFeedFullAsync(
                string.IsNullOrEmpty(_allOffset) ? null : _allOffset,
                targetMid);
            if (myGen != _allFeedGen) return;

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
                            if (!DynamicSeenStore.TryGet(d.AuthorMid, out var seen))
                            {
                                // 首次建立本地基准，避免首次启动满屏红点
                                DynamicSeenStore.Set(d.AuthorMid, key);
                                baselineAdded = true;
                            }
                            else
                            {
                                var up = _allUps.FirstOrDefault(x => x.Mid == d.AuthorMid);
                                if (up != null)
                                    up.NewCount = string.Equals(seen, key, StringComparison.Ordinal) ? 0 : Math.Max(1, up.NewCount);
                            }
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
            if (reset && targetMid == 0 && _allowFeedSortOnce)
            {
                _allowFeedSortOnce = false;
                if (tsChanged && CoreSvc.Settings.FollowSortMode != FollowSortMode.FollowOrder)
                    ApplyUpSortAndFilter();
            }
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
        if (!reset && (_videoLoading || !_videoHasMore)) return;

        var myGen = ++_videoFeedGen;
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
                : await CoreSvc.Api.GetDynamicFeedAsync(_videoOffset);
            if (myGen != _videoFeedGen) return;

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
            if (reset && targetMid == 0 && _allowFeedSortOnce)
            {
                _allowFeedSortOnce = false;
                if (tsChanged && CoreSvc.Settings.FollowSortMode != FollowSortMode.FollowOrder)
                    ApplyUpSortAndFilter();
            }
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

        if (_activeTab == 0 && !_allLoaded) _ = LoadAllFeedAsync(reset: true);
        if (_activeTab == 1 && !_videoLoaded) _ = LoadVideoFeedAsync(reset: true);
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
        var mode = CoreSvc.Settings.FollowSortMode;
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
        if (!_videoLoaded) _ = LoadVideoFeedAsync(reset: true);
    }

    private void OnSortRecentClick(object sender, RoutedEventArgs e) { CoreSvc.Settings.SetFollowSortMode(FollowSortMode.RecentUpdate); ApplyUpSortAndFilter(); }
    private void OnSortUnreadClick(object sender, RoutedEventArgs e) { CoreSvc.Settings.SetFollowSortMode(FollowSortMode.UnreadFirst); ApplyUpSortAndFilter(); }
    private void OnSortOrderClick(object sender, RoutedEventArgs e) { CoreSvc.Settings.SetFollowSortMode(FollowSortMode.FollowOrder); ApplyUpSortAndFilter(); }
    private void OnMarkAllReadClick(object sender, RoutedEventArgs e)
    {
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
