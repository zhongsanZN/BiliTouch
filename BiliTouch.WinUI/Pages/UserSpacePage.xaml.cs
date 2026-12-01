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
    private bool _isFollowing;
    private int _activeTab;
    private int _videoPage = 1;
    private bool _dynamicsLoaded;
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
        DynamicsRepeater.ItemsSource = _dynamics;
        VideosWall.LoadMoreRequested += () => _ = LoadVideosAsync(reset: false);
        VideosWall.RetryRequested += () => _ = LoadVideosAsync(reset: true);
        Loaded += (_, _) =>
        {
            if (_swipe == null)
            {
                _swipe = WinUiHorizontalSwipe.Install(
                    PanesHost,
                    [VideosWall, DynamicsScroll],
                    () => _activeTab,
                    SelectTab,
                    TabBarHost,
                    OnSwipeProgress);

                _gestures = WinUiModuleGestures.Install(
                    PanesHost,
                    PanesHost,
                    () => _activeTab == 0 ? VideosWall.InnerScrollViewer : DynamicsScroll,
                    () => _activeTab == 0 ? LoadVideosAsync(reset: true) : LoadDynamicsAsync());
            }
            UpdateTabIndicator();
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadProfileAsync();
            _ = LoadVideosAsync(reset: true);
        };
    }

    private async Task LoadProfileAsync()
    {
        var (ok, _, info) = await CoreSvc.Api.GetSpaceInfoAsync(_mid);
        if (ok && info != null)
        {
            _name = info.Name;
            NameText.Text = info.Name;
            SignText.Text = string.IsNullOrWhiteSpace(info.Sign) ? "这个人很懒，什么都没写" : info.Sign;
            if (info.Level > 0)
            {
                LevelText.Text = $"LV{info.Level}";
                LevelBadge.Visibility = Visibility.Visible;
            }
            WinUiImageCache.SetDecodeWidth(AvatarImg, 140);
            WinUiImageCache.SetUrl(AvatarImg, info.Face);
        }

        var stat = await CoreSvc.Api.GetRelationStatAsync(_mid);
        if (stat.ok)
        {
            FollowingText.Text = $"关注 {VideoItem.FormatCount(stat.following)}";
            FollowerText.Text = $"粉丝 {VideoItem.FormatCount(stat.follower)}";
        }

        if (CoreSvc.Session.HasLogin)
        {
            var rel = await CoreSvc.Api.GetRelationAsync(_mid);
            if (rel.ok)
            {
                _isFollowing = rel.value;
                UpdateFollowBtn();
            }
        }
    }

    private void UpdateFollowBtn()
    {
        FollowBtn.Content = _isFollowing ? "已关注" : "+ 关注";
        FollowBtn.Style = Application.Current.Resources[_isFollowing ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style;
    }

    private async void OnToggleFollowClick(object sender, RoutedEventArgs e)
    {
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
        var next = !_isFollowing;
        var res = await CoreSvc.Api.FollowUpAsync(_mid, next);
        if (res.ok)
        {
            _isFollowing = next;
            UpdateFollowBtn();
            AppShell.ShowToast(next ? $"已关注 {_name}" : $"已取消关注 {_name}");
        }
        else AppShell.ShowToast($"操作失败：{res.err}");
    }

    private void SelectTab(int idx)
    {
        _activeTab = Math.Clamp(idx, 0, 1);
        _syncingTabs = true;
        TabVideos.IsChecked = _activeTab == 0;
        TabDynamics.IsChecked = _activeTab == 1;
        _syncingTabs = false;

        VideosWall.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        DynamicsScroll.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        _swipe?.SyncSelectedIndex(_activeTab);
        UpdateTabIndicator();

        if (_activeTab == 1 && !_dynamicsLoaded)
        {
            _dynamicsLoaded = true;
            _ = LoadDynamicsAsync();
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
        RadioButton[] tabs = [TabVideos, TabDynamics];
        if (fromIdx < 0 || fromIdx >= tabs.Length || toIdx < 0 || toIdx >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIdx], tabs[toIdx], TabBarHost, progress);
    }

    private void UpdateTabIndicator(bool animate = true)
    {
        RadioButton[] tabs = [TabVideos, TabDynamics];
        var target = tabs[Math.Clamp(_activeTab, 0, 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private async Task LoadVideosAsync(bool reset)
    {
        if (reset) { _videoPage = 1; VideosWall.ShowLoading("正在加载投稿视频…"); }
        else VideosWall.SetLoadingMore(true);

        var (ok, err, items) = await CoreSvc.Api.GetSpaceVideosAsync(_mid, _videoPage, 30);
        VideosWall.SetLoadingMore(false);
        if (!ok || items == null || items.Count == 0)
        {
            if (reset) VideosWall.ShowEmpty(err ?? "该 UP 暂无投稿视频", showRetry: true);
            return;
        }
        _videoPage++;
        if (reset) VideosWall.SetItems(items);
        else VideosWall.AppendItems(items);
    }

    private async Task LoadDynamicsAsync()
    {
        var (ok, _, items, _, _) = await CoreSvc.Api.GetSpaceDynamicsAsync(_mid, "");
        if (ok && items != null)
        {
            _dynamics.Clear();
            foreach (var d in items) _dynamics.Add(d);
        }
    }

    private void OnFollowingClick(object sender, RoutedEventArgs e) => AppShell.OpenUserRelations(_mid, _name, showFollowers: false);
    private void OnFollowersClick(object sender, RoutedEventArgs e) => AppShell.OpenUserRelations(_mid, _name, showFollowers: true);
}
