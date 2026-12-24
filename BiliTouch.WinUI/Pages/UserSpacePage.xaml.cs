using System;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Pages;

public sealed partial class UserSpacePage : Page
{
    private readonly long _mid;
    private string _name;
    private string _rawSign = "";
    private bool _isFollowing;
    private int _activeTab;
    private int _videoPage = 1;
    private bool _dynamicsLoaded;
    private string _dynamicsOffset = "";
    private bool _dynamicsHasMore = true;
    private bool _dynamicsLoading;
    private int _dynamicsGen;

    private bool _articlesLoaded;
    private int _articlePage = 1;
    private bool _articlesHasMore = true;
    private bool _articlesLoading;
    private int _articlesGen;

    private bool _syncingTabs;
    private readonly ObservableCollection<DynamicItem> _dynamics = new();

    private WinUiHorizontalSwipe? _swipe;
    private WinUiModuleGestures? _gestures;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;

    private bool _loadedOnce;

    public UserSpacePage(long mid, string? name = null)
    {
        InitializeComponent();
        _syncingTabs = true;
        TabVideos.IsChecked = true;
        _syncingTabs = false;
        _mid = mid;
        _name = name ?? $"UID {mid}";
        NameText.Text = _name;
        WinUiQuickCopyHelper.Attach(SignHost, () => _rawSign, label: "UP 主简介");
        DynamicsRepeater.ItemsSource = _dynamics;
        VideosWall.LoadMoreRequested += () => _ = LoadVideosAsync(reset: false);
        VideosWall.RetryRequested += () => _ = LoadVideosAsync(reset: true);
        BiliTouch.Services.UserStateBus.Instance.SubscribeFollow(this, static (p, e) =>
        {
            if (e.Mid == p._mid)
            {
                ++p._relationGeneration;
                p._isFollowing = e.Followed;
                p.UpdateFollowBtn();
            }
        });
        Loaded += (_, _) =>
        {
            if (_swipe == null)
            {
                _swipe = WinUiHorizontalSwipe.Install(
                    PanesHost,
                    [VideosWall, DynamicsScroll, ArticlesScroll],
                    () => _activeTab,
                    SelectTab,
                    TabBarHost,
                    OnSwipeProgress);

                _gestures = WinUiModuleGestures.Install(
                    PanesHost,
                    PanesHost,
                    () => _activeTab switch { 0 => VideosWall.InnerScrollViewer, 1 => DynamicsScroll, _ => ArticlesScroll },
                    () => _activeTab switch { 0 => LoadVideosAsync(reset: true), 1 => LoadDynamicsAsync(reset: true), _ => LoadArticlesAsync(reset: true) });
            }
            UpdateTabIndicator();
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadVideosAsync(reset: true);
            if (CoreSvc.Session.HasLogin) _ = LoadRelationAsync();
            _ = LoadProfileAsync();
        };
    }

    private async Task LoadProfileAsync()
    {
        var (ok, _, info) = await CoreSvc.Api.GetSpaceInfoAsync(_mid);
        if (ok && info != null)
        {
            _name = info.Name;
            NameText.Text = info.Name;
            _rawSign = (info.Sign ?? "").Trim();
            SignText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush;
            SignText.RenderRichText(string.IsNullOrWhiteSpace(_rawSign) ? "这个人很懒，什么都没写" : _rawSign);
            if (info.Level > 0)
            {
                LevelText.Text = $"LV{info.Level}";
                LevelBadge.Visibility = Visibility.Visible;
            }
            WinUiImageCache.SetDecodeWidth(AvatarImg, 140);
            WinUiImageCache.SetUrl(AvatarImg, info.Face);
        }

        // GetSpaceInfoAsync 已合并 relation/stat，只有资料缺失时才需要单独补查。
        if (ok && info is { RelationStatsKnown: true })
        {
            ShowStats(info.Following, info.Follower);
        }
        else
        {
            var stat = await CoreSvc.Api.GetRelationStatAsync(_mid);
            if (stat.ok) ShowStats(stat.following, stat.follower);
        }

        void ShowStats(long following, long follower)
        {
            FollowingText.Text = $"关注 {VideoItem.FormatCount(following)}";
            FollowerText.Text = $"粉丝 {VideoItem.FormatCount(follower)}";
        }
    }

    private int _relationGeneration;

    private async Task LoadRelationAsync()
    {
        var generation = ++_relationGeneration;
        var account = CoreSvc.Session.CaptureAccount();
        var rel = await CoreSvc.Api.GetRelationAsync(_mid);
        if (!rel.ok || generation != _relationGeneration || !account.IsCurrent) return;
        _isFollowing = rel.value;
        UpdateFollowBtn();
    }

    private void UpdateFollowBtn()
    {
        FollowBtn.Content = _isFollowing ? "已关注" : "+ 关注";
        FollowBtn.Style = Application.Current.Resources[_isFollowing ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style;
    }

    private async void OnToggleFollowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var account = CoreSvc.Session.CaptureAccount();
            var generation = ++_relationGeneration;
            var next = !_isFollowing;
            var res = await CoreSvc.Api.FollowUpAsync(_mid, next);
            if (generation != _relationGeneration || !account.IsCurrent) return;
            if (res.ok)
            {
                _isFollowing = next;
                UpdateFollowBtn();
                BiliTouch.Services.UserStateBus.Instance.PublishFollow(_mid, next);
                AppShell.ShowToast(next ? $"已关注 {_name}" : $"已取消关注 {_name}");
            }
            else AppShell.ShowToast($"操作失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"操作失败：{ex.Message}"); }
    }

    private void SelectTab(int idx)
    {
        _activeTab = Math.Clamp(idx, 0, 2);
        _syncingTabs = true;
        TabVideos.IsChecked = _activeTab == 0;
        TabDynamics.IsChecked = _activeTab == 1;
        TabArticles.IsChecked = _activeTab == 2;
        _syncingTabs = false;

        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_activeTab);
        }
        else
        {
            VideosWall.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            DynamicsScroll.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            ArticlesScroll.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateTabIndicator();

        if (_activeTab == 1 && !_dynamicsLoaded)
        {
            _dynamicsLoaded = true;
            _ = LoadDynamicsAsync(reset: true);
        }
        else if (_activeTab == 2 && !_articlesLoaded)
        {
            _articlesLoaded = true;
            _ = LoadArticlesAsync(reset: true);
        }
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SelectTab(idx);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabIndicator(animate: false);

    private void OnSwipeProgress(int fromIdx, int toIdx, double progress)
    {
        RadioButton[] tabs = [TabVideos, TabDynamics, TabArticles];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabBarHost, progress);
    }

    private void UpdateTabIndicator(bool animate = true)
    {
        RadioButton[] tabs = [TabVideos, TabDynamics, TabArticles];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private bool _videosHasMore = true;
    private int _videosGen;

    private async Task LoadVideosAsync(bool reset)
    {
        if (!reset && !_videosHasMore) return;
        var myGen = reset ? ++_videosGen : _videosGen;
        if (reset) { _videoPage = 1; _videosHasMore = true; VideosWall.ShowLoading("正在加载投稿视频…"); }
        else VideosWall.SetLoadingMore(true);

        var (ok, err, items) = await CoreSvc.Api.GetSpaceVideosAsync(_mid, _videoPage, 30);
        if (myGen != _videosGen) return;
        VideosWall.SetLoadingMore(false);
        if (!ok || items == null || items.Count == 0)
        {
            if (reset) VideosWall.ShowEmpty(err ?? "该 UP 暂无投稿视频", showRetry: true);
            else _videosHasMore = false;
            return;
        }
        if (items.Count < 30) _videosHasMore = false;
        _videoPage++;
        if (reset) VideosWall.SetItems(items);
        else VideosWall.AppendItems(items);
    }

    private async Task LoadDynamicsAsync(bool reset)
    {
        if (!reset && (_dynamicsLoading || !_dynamicsHasMore)) return;
        var myGen = reset ? ++_dynamicsGen : _dynamicsGen;
        _dynamicsLoading = true;
        if (reset)
        {
            _dynamicsOffset = "";
            _dynamicsHasMore = true;
            _dynamics.Clear();
            DynamicsEmptyText.Visibility = Visibility.Collapsed;
            BtnMoreDynamics.Visibility = Visibility.Collapsed;
        }
        DynamicsLoadingRing.IsActive = true;
        try
        {
            var (ok, err, items, nextOffset, hasMore) = await CoreSvc.Api.GetSpaceDynamicsAsync(_mid, _dynamicsOffset);
            if (myGen != _dynamicsGen) return;
            if (!ok || items == null || items.Count == 0)
            {
                _dynamicsHasMore = false;
                if (reset)
                {
                    DynamicsEmptyText.Text = err ?? "该 UP 暂无动态";
                    DynamicsEmptyText.Visibility = Visibility.Visible;
                }
                return;
            }
            foreach (var d in items) _dynamics.Add(d);
            _dynamicsOffset = nextOffset ?? "";
            _dynamicsHasMore = hasMore && !string.IsNullOrEmpty(_dynamicsOffset);
            BtnMoreDynamics.Visibility = _dynamicsHasMore ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            if (myGen == _dynamicsGen)
            {
                _dynamicsLoading = false;
                DynamicsLoadingRing.IsActive = false;
            }
        }
    }

    private void OnDynamicsScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_dynamicsLoading && _dynamicsHasMore && DynamicsScroll.ScrollableHeight > 120 &&
            DynamicsScroll.VerticalOffset >= DynamicsScroll.ScrollableHeight - 360)
        {
            _ = LoadDynamicsAsync(reset: false);
        }
    }

    private void OnLoadMoreDynamicsClick(object sender, RoutedEventArgs e) => _ = LoadDynamicsAsync(reset: false);

    private async Task LoadArticlesAsync(bool reset)
    {
        if (!reset && (_articlesLoading || !_articlesHasMore)) return;
        var myGen = reset ? ++_articlesGen : _articlesGen;
        _articlesLoading = true;
        if (reset)
        {
            _articlePage = 1;
            _articlesHasMore = true;
            ArticlesStack.Children.Clear();
            ArticlesEmptyText.Visibility = Visibility.Collapsed;
            BtnMoreArticles.Visibility = Visibility.Collapsed;
        }
        ArticlesLoadingRing.IsActive = true;
        try
        {
            var (ok, err, items, hasMore, total) = await CoreSvc.Api.GetSpaceArticlesAsync(_mid, _articlePage, 20);
            if (myGen != _articlesGen) return;
            if (total > 0) TabArticles.Content = $"专栏 ({total})";
            if (!ok || items == null || items.Count == 0)
            {
                _articlesHasMore = false;
                if (reset)
                {
                    ArticlesEmptyText.Text = err ?? "该 UP 暂无专栏文章";
                    ArticlesEmptyText.Visibility = Visibility.Visible;
                }
                return;
            }

            foreach (var art in items)
            {
                var a = art;
                var row = new Grid { ColumnSpacing = 14 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (a.HasCover)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(152) });

                var textCol = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                textCol.Children.Add(new TextBlock
                {
                    Text = a.Title,
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2
                });
                if (!string.IsNullOrWhiteSpace(a.Summary))
                {
                    textCol.Children.Add(new TextBlock
                    {
                        Text = a.Summary,
                        FontSize = 12.5,
                        Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
                        TextWrapping = TextWrapping.Wrap,
                        MaxLines = 2,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                textCol.Children.Add(new TextBlock
                {
                    Text = $"{a.PubTimeText} · {a.StatLine}",
                    FontSize = 11.5,
                    Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Microsoft.UI.Xaml.Media.Brush
                });
                row.Children.Add(textCol);

                if (a.HasCover)
                {
                    var covImg = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
                    WinUiImageCache.SetDecodeWidth(covImg, 320);
                    WinUiImageCache.SetUrl(covImg, a.Cover);
                    var covBox = new Border
                    {
                        Height = 92,
                        CornerRadius = new CornerRadius(8),
                        Background = Application.Current.Resources["BiliPlaceholderBrush"] as Microsoft.UI.Xaml.Media.Brush,
                        Child = covImg
                    };
                    Grid.SetColumn(covBox, 1);
                    row.Children.Add(covBox);
                }

                var card = new Border
                {
                    Padding = new Thickness(16, 12, 16, 12),
                    CornerRadius = new CornerRadius(12),
                    Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Microsoft.UI.Xaml.Media.Brush,
                    BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Microsoft.UI.Xaml.Media.Brush,
                    BorderThickness = new Thickness(1),
                    Child = row
                };
                var artId = !string.IsNullOrWhiteSpace(a.OpusId) ? a.OpusId : a.ArticleId;
                card.Tapped += (_, _) => { if (!string.IsNullOrWhiteSpace(artId)) AppShell.OpenArticle(artId, a.Title); };
                ArticlesStack.Children.Add(card);
            }

            _articlePage++;
            _articlesHasMore = hasMore;
            BtnMoreArticles.Visibility = _articlesHasMore ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            if (myGen == _articlesGen)
            {
                _articlesLoading = false;
                ArticlesLoadingRing.IsActive = false;
            }
        }
    }

    private void OnArticlesScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_articlesLoading && _articlesHasMore && ArticlesScroll.ScrollableHeight > 120 &&
            ArticlesScroll.VerticalOffset >= ArticlesScroll.ScrollableHeight - 360)
        {
            _ = LoadArticlesAsync(reset: false);
        }
    }

    private void OnLoadMoreArticlesClick(object sender, RoutedEventArgs e) => _ = LoadArticlesAsync(reset: false);

    private void OnFollowingClick(object sender, RoutedEventArgs e) => AppShell.OpenUserRelations(_mid, _name, showFollowers: false);
    private void OnFollowersClick(object sender, RoutedEventArgs e) => AppShell.OpenUserRelations(_mid, _name, showFollowers: true);
}
