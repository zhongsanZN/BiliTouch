using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private const int MaxVideoHistory = 32;

    // 每个播放器独立保存导航记录。仅保留推荐数据，不持有原来的控件树或临时播放地址。
    private sealed record VideoReturn(string Bvid, string Title, long Cid, long EpId,
        double Position, WatchLaterQueue? Queue, OfflineEntry? Offline, long AccountVersion,
        VideoItem[] Recommendations, double ListTop);

    private readonly List<VideoReturn> _videoHistory = new();
    private OfflineEntry? _offlineSource;

    private void ClearVideoHistory()
    {
        _videoHistory.Clear();
        _offlineSource = null;
        BtnVideoBack.IsEnabled = false;
    }

    private ScrollViewer RelatedScroll => UsesDetachedCommentsLayout ? RecommendedScroll : IntroScroll;

    // 并排布局中推荐列表在简介下方。用列表相对视口的位置定位，避免简介高度变化导致错行。
    private double RelatedTop => RelatedStack.TransformToVisual(RelatedScroll).TransformPoint(default).Y;

    private VideoItem[] VisibleRecommendations() => RelatedStack.Children.OfType<Border>()
        .Where(row => row.Visibility == Visibility.Visible)
        .Select(row => row.Tag).OfType<VideoItem>().ToArray();

    private void RestoreRecommendations(VideoReturn previous, int session)
    {
        if (previous.AccountVersion != CoreSvc.Session.AccountVersion) return;
        BindRelatedItems(previous.Recommendations, session);
        if (previous.Recommendations.Length == 0) return;

        SelectSideTab(UsesDetachedCommentsLayout ? 1 : 0);
        // 在新列表排版后恢复滚动。快速连续回退时，过期回调不能改变下一页。
        void RestoreOffset(object? sender, object args)
        {
            RelatedStack.LayoutUpdated -= RestoreOffset;
            if (_disposed || session != _playbackSessionGen) return;
            var scroll = RelatedScroll;
            var offset = scroll.VerticalOffset + RelatedTop - previous.ListTop;
            scroll.ChangeView(null, Math.Clamp(offset, 0, scroll.ScrollableHeight), null, disableAnimation: true);
        }
        RelatedStack.LayoutUpdated += RestoreOffset;
    }

    private void RememberCurrentVideo()
    {
        var account = CoreSvc.Session.AccountVersion;
        if (_videoHistory.Count > 0 && _videoHistory[^1].AccountVersion != account)
            _videoHistory.Clear();
        if (_videoHistory.Count >= MaxVideoHistory) _videoHistory.RemoveAt(0);
        var position = _readyForResume && _engine is { State: not PlaybackState.Ended } engine
            ? Math.Max(0, engine.Position.TotalSeconds) : 0;
        _videoHistory.Add(new(_activeBvid, TopTitleText.Text, _activeCid, _activeEpId,
            position, _watchLater is { } queue && IsCurrentLaterQueue(queue) ? queue : null,
            _offlineSource, account, VisibleRecommendations(), RelatedTop));
        BtnVideoBack.IsEnabled = true;
    }

    private Task PlayRecommendationAsync(VideoItem item, int sourceSession)
    {
        if (_disposed || sourceSession != _playbackSessionGen ||
            string.IsNullOrWhiteSpace(item.Bvid) || item.Bvid == _activeBvid) return Task.CompletedTask;
        RememberCurrentVideo();
        return PlayInPlaceAsync(item.Bvid, item.Title);
    }

    private async void OnVideoBackClick(object sender, RoutedEventArgs args)
    {
        if (_disposed || _videoHistory.Count == 0) return;
        var previous = _videoHistory[^1];
        if (previous.AccountVersion != CoreSvc.Session.AccountVersion)
        {
            ClearVideoHistory();
            return;
        }
        _videoHistory.RemoveAt(_videoHistory.Count - 1);
        BtnVideoBack.IsEnabled = _videoHistory.Count > 0;
        try
        {
            StopSeamlessMorph(restoreUi: true);
            if (previous.Offline is { HasPlayableMedia: true } file)
                await PlayOfflineInPlaceAsync(file, previous);
            else
                await PlayInPlaceAsync(previous.Bvid, previous.Title, previous.Cid, previous.EpId,
                    queue: previous.Queue, previous: previous);
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed) ShowHud("返回上一个视频失败");
        }
    }
}
