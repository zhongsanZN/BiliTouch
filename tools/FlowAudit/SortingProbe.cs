using BiliTouch.Models;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Pages
{
    public sealed partial class FollowPage
    {
        internal async Task CheckSortingAsync(Action<bool, string> check)
        {
            bool Order(params long[] ids) => _visibleUps.Select(u => u.Mid).SequenceEqual(ids);
            check(Order(0, 77, 55, 11, 44), "unread-first-after-parallel-load");
            OnSortOrderClick(this, new RoutedEventArgs());
            check(Order(0, 11, 77, 44, 55), "manual-order");
            await ReloadAllAsync();
            check(Order(0, 77, 55, 11, 44), "refresh-same-timestamps-same-unread");
            UpListView.SelectedItem = _visibleUps[1];
            check(Order(0, 55, 11, 77, 44) && _selectedMid == 77, "selected-author-clears-dot");
            OnMarkAllReadClick(this, new RoutedEventArgs());
            check(_visibleUps.All(u => u.NewCount == 0), "mark-all-read");
        }
    }
}

namespace BiliTouch.WinUI.Controls
{
    public sealed partial class PlayerView
    {
        internal async Task CheckThreadSortAsync(Action<bool, string> check)
        {
            var longTitle = string.Concat(Enumerable.Repeat("长标题测试 LongTitle 超长标题 ", 12)) + "标题末尾";
            TopTitleText.Text = DetailTitleText.Text = longTitle;
            await Task.Delay(180);
            check(DetailTitleText.MaxLines == 0 && DetailTitleText.ActualHeight > 46 &&
                !DetailTitleText.IsTextTrimmed, "detail-title-wrap-" + DetailTitleText.ActualHeight);
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(DetailTitleText);
            check(bitmap.PixelHeight > 46 && bitmap.PixelWidth > 0, "detail-title-render");
            TopTitleText.Text = DetailTitleText.Text = "测试";
            _activeAid = 42;
            SelectSideTab(1);
            var initial = _commentSort;
            var root = new CommentItem { Rpid = 10, UserName = "楼主", Content = "测试", ReplyCount = 4 };
            root.Replies.Add(new CommentItem { Rpid = 14, Ctime = 200, LikeCount = 14, Content = "十四" });
            bool Order(params long[] ids) => DetailRepliesStack.Children.OfType<CommentItemControl>()
                .Select(c => c.Item!.Rpid).SequenceEqual(ids);
            ShowCommentDetail(root);
            check(!_detailByHot && root.IsLoadingReplies, "open-chronological");
            OnDetailHotClick(this, new RoutedEventArgs());
            for (var i = 0; i < 150 && root.IsLoadingReplies; i++) await Task.Delay(25);
            check(Order(13, 14, 12, 11) && root.RepliesNextPage == 2, "hot-while-loading-dedup");
            var first = DetailRepliesStack.Children[0];
            OnDetailTimeClick(this, new RoutedEventArgs());
            check(Order(11, 12, 13, 14), "oldest-first-tie-by-rpid");
            check(ReferenceEquals(first, DetailRepliesStack.Children[2]) && initial == _commentSort,
                "reuse-controls-parent-sort-preserved");
            OnDetailHotClick(this, new RoutedEventArgs());
            CloseCommentDetail(false);
            ShowCommentDetail(new CommentItem { Rpid = 21, Content = "新楼" });
            check(!_detailByHot, "new-thread-resets-to-time");
            CloseCommentDetail(false);
        }
    }
}
