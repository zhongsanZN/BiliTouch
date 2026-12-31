using BiliTouch.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private WatchLaterCursor? _laterCursor;
    private WatchLaterQueue? _watchLater => _laterCursor?.Queue;
    private long _laterAccountVersion;

    private bool IsCurrentLaterQueue(WatchLaterQueue queue) =>
        !_disposed && _watchLater == queue && CoreSvc.Session.HasLogin && CoreSvc.Session.AccountVersion == _laterAccountVersion;

    private void SetWatchLaterQueue(WatchLaterQueue? queue)
    {
        if (ReferenceEquals(_watchLater, queue)) return;
        _laterCursor = queue == null ? null : new WatchLaterCursor(queue);
        _laterAccountVersion = CoreSvc.Session.AccountVersion;
        SeasonStack.Children.Clear();
        SeasonSection.Visibility = Visibility.Collapsed;
        // 只在队列入口临时开启连播，离开时恢复用户偏好。队列内手动改变模式仍有效。
        ApplyEndMode(queue == null ? CoreSvc.Settings.PlayEndMode : 0, persist: false);
    }

    private bool MoveInWatchLater(int step)
    {
        if (_watchLater is not { } queue || !IsCurrentLaterQueue(queue)
            || queue.Adjacent(_activeBvid, step) is not { } item) return false;
        _ = PlayInPlaceAsync(item.Bvid, item.Title, queue: queue);
        return true;
    }

    private bool SkipUnavailableLater(string? error)
    {
        if (_laterCursor is not { } cursor || !IsCurrentLaterQueue(cursor.Queue)
            || cursor.AfterUnavailable(error) is not { } next) return false;
        // A definite unavailable entry follows the restored traversal direction; don't retry it forever.
        if (_videoHistory.SkipReturn(CurrentAccountVersion, _playbackSessionGen)) SyncVideoBack();
        _ = PlayInPlaceAsync(next.Bvid, next.Title, queue: cursor.Queue);
        ShowHud("该视频暂不可播放，已跳过");
        return true;
    }

    private void ShowWatchLaterQueue(WatchLaterQueue queue, string bvid, bool multiPart)
    {
        var index = queue.IndexOf(bvid);
        SeasonSection.Visibility = Visibility.Visible;
        SeasonHeaderText.Text = $"稍后再看 · {index + 1}/{queue.Items.Count}";
        BtnNextEp.Visibility = multiPart || queue.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        // 限定高度，让 ListView 只为可见行创建容器。
        var list = new ListView
        {
            MaxHeight = 320,
            IsItemClickEnabled = true,
            DisplayMemberPath = nameof(VideoItem.Title),
            ItemsSource = queue.Items,
            SelectedIndex = index
        };
        list.ItemClick += (_, args) =>
        {
            if (IsCurrentLaterQueue(queue) && args.ClickedItem is VideoItem item && item.Bvid != _activeBvid)
                _ = PlayInPlaceAsync(item.Bvid, item.Title, queue: queue);
        };
        SeasonStack.Children.Add(list);
        if (index >= 0) list.ScrollIntoView(queue.Items[index]);
        SyncSmtcMetadata();
    }
}
