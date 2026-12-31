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
    private readonly VideoReturnHistory _videoHistory = new();
    private OfflineEntry? _offlineSource;

    private long CurrentAccountVersion => CoreSvc.Session.AccountVersion;
    private bool IsCurrentVideoSource(int session) => !_disposed && session == _playbackSessionGen
        && _videoHistory.IsCurrent(CurrentAccountVersion, session);

    private VideoReturn? PendingVideoReturn => _videoHistory.Pending(CurrentAccountVersion, _playbackSessionGen);

    private void SyncVideoBack() => BtnVideoBack.IsEnabled =
        _videoHistory.Peek(CurrentAccountVersion, _playbackSessionGen) != null;

    private void ClearVideoHistory()
    {
        _videoHistory.Clear();
        _offlineSource = null;
        SyncVideoBack();
    }

    private void BeginVideoSource(int session, long account, VideoReturn? previous)
    {
        _videoHistory.BeginSource(account, session, previous);
        SyncVideoBack();
    }

    private void OnVideoHistoryAccountChanged(object? sender, EventArgs e)
    {
        if (_disposed || IsCurrentVideoSource(_playbackSessionGen)) return;
        var wasLoading = _awaitingStream && (!string.IsNullOrWhiteSpace(_activeBvid) || _activeEpId > 0);
        ClearVideoHistory();
        // In-flight and already-displayed recommendations belong to the old page/account.
        RelatedStack.Children.Clear();
        SetWatchLaterQueue(null);
        if (wasLoading)
        {
            StopSeamlessMorph(restoreUi: true);
            HideLoadingOverlay();
            ShowErrorOverlay("账号已切换", "请重试当前视频。");
        }
    }

    private void RestoreReturnEndMode(VideoReturn? previous)
    {
        if (previous == null) return;
        ApplyEndMode(previous.EndMode, persist: false);
        // The loop shortcut also remembers the underlying auto-next/stop choice.
        _autoPlayNext = previous.AutoPlayNext;
    }

    private void PrepareVideoReturn(VideoReturn previous, int session)
    {
        if (!IsCurrentVideoSource(session) || !ReferenceEquals(previous, PendingVideoReturn) ||
            _videoHistory.HasPreparedReturn) return;
        RestoreRecommendations(previous, session);
        _videoHistory.MarkPrepared(previous, CurrentAccountVersion, session);
        CompleteVideoReturnIfReady();
    }

    private void CompleteVideoReturnIfReady()
    {
        if (_awaitingStream || !_videoHistory.HasPreparedReturn) return;
        // Use the engine's current loaded media, not a stale queued first-frame event from another video.
        var started = _engine is { State: not PlaybackState.Error, HasStartedCurrentMedia: true };
        if (_videoHistory.CompleteReturn(CurrentAccountVersion, _playbackSessionGen, started)) SyncVideoBack();
    }

    private void ConsumeUnavailableVideoReturn(string? error)
    {
        if (_videoHistory.ConsumeUnavailable(CurrentAccountVersion, _playbackSessionGen, error)) SyncVideoBack();
    }

    private void AbandonPendingVideoReturn()
    {
        _videoHistory.AbandonReturn();
        SyncVideoBack();
    }

    private ScrollViewer RelatedScroll => UsesDetachedCommentsLayout ? RecommendedScroll : IntroScroll;

    // 并排布局中推荐列表在简介下方。用列表相对视口的位置定位，避免简介高度变化导致错行。
    private double RelatedTop => RelatedStack.TransformToVisual(RelatedScroll).TransformPoint(default).Y;

    private VideoItem[] VisibleRecommendations() => RelatedStack.Children.OfType<Border>()
        .Where(row => row.Visibility == Visibility.Visible)
        .Select(row => row.Tag).OfType<VideoItem>().ToArray();

    private void RestoreRecommendations(VideoReturn previous, int session)
    {
        if (!IsCurrentVideoSource(session) || previous.AccountVersion != CurrentAccountVersion) return;
        BindRelatedItems(previous.Recommendations, session);
        if (previous.Recommendations.Length == 0) return;

        SelectSideTab(UsesDetachedCommentsLayout ? 1 : 0);
        // 在新列表排版后恢复滚动。快速连续回退时，过期回调不能改变下一页。
        void RestoreOffset(object? sender, object args)
        {
            RelatedStack.LayoutUpdated -= RestoreOffset;
            if (!IsCurrentVideoSource(session)) return;
            var scroll = RelatedScroll;
            var offset = scroll.VerticalOffset + RelatedTop - previous.ListTop;
            scroll.ChangeView(null, Math.Clamp(offset, 0, scroll.ScrollableHeight), null, disableAnimation: true);
        }
        RelatedStack.LayoutUpdated += RestoreOffset;
    }

    private void RememberCurrentVideo()
    {
        var account = CurrentAccountVersion;
        if (!IsCurrentVideoSource(_playbackSessionGen) || PendingVideoReturn != null) return;
        var position = _readyForResume && _engine is { State: not PlaybackState.Ended } engine
            ? Math.Max(0, engine.Position.TotalSeconds) : 0;
        var cursor = _laterCursor is { } current && IsCurrentLaterQueue(current.Queue) ? current.Snapshot() : null;
        var mode = _engine?.IsLooping == true ? 1 : _autoPlayNext ? 0 : 2;
        _videoHistory.Remember(new(_activeBvid, TopTitleText.Text, _activeCid, _activeEpId,
            position, cursor, _offlineSource, account, VisibleRecommendations(), RelatedTop, mode, _autoPlayNext),
            account, _playbackSessionGen);
        SyncVideoBack();
    }

    private Task PlayRecommendationAsync(VideoItem item, int sourceSession)
    {
        if (!IsCurrentVideoSource(sourceSession) ||
            string.IsNullOrWhiteSpace(item.Bvid) || item.Bvid == _activeBvid) return Task.CompletedTask;
        RememberCurrentVideo();
        return PlayInPlaceAsync(item.Bvid, item.Title);
    }

    private async Task ReturnToVideoAsync(VideoReturn previous)
    {
        if (_disposed || !ReferenceEquals(previous, _videoHistory.Peek(CurrentAccountVersion, _playbackSessionGen))) return;
        try
        {
            StopSeamlessMorph(restoreUi: true);
            if (previous.Offline is { } file)
                await PlayOfflineInPlaceAsync(file, previous);
            else
                await PlayInPlaceAsync(previous.Bvid, previous.Title, previous.Cid, previous.EpId,
                    queue: previous.QueueCursor?.Queue, previous: previous);
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_disposed && ReferenceEquals(previous, PendingVideoReturn))
            {
                HideLoadingOverlay();
                ShowErrorOverlay("无法返回上一个视频", ex.Message);
            }
        }
    }

    private async void OnVideoBackClick(object sender, RoutedEventArgs args)
    {
        if (_disposed) return;
        if (_videoHistory.Peek(CurrentAccountVersion, _playbackSessionGen) is { } previous)
            await ReturnToVideoAsync(previous);
        else SyncVideoBack();
    }
}
