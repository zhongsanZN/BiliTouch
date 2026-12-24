using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF PlayerWindow.Comments.cs（楼中楼详情、FAB 悬浮评论输入、完整表情与收藏集面板）
/// 与 PlayerWindow.CommentImages.cs（网页/竖图评论原地展开、并排横图左栏 34%/66% 分屏原生展开）。
/// </summary>
public sealed partial class PlayerView
{
    // ---- 1. 评论详情（楼中楼）状态 ----
    private CommentItem? _detailThreadRoot;
    private bool _detailByHot;
    private int _detailLoadGeneration;
    private double _savedCommentScrollOffset;
    private string _savedCommentTabLabel = "评论";
    private bool _composerOpen;
    private bool _composerExpanded;
    private Flyout? _commentEmoteFlyout;
    private EmotePickerControl? _commentEmotePicker;

    // ---- 2. 原生评论图片展开方案（Inline + Split）状态 ----
    private WinUiInlineImageGallery? _commentGallery;
    private CommentItemControl? _commentPictureOwner;
    private bool _pictureSplitActive;
    private bool _commentPicturePortrait;
    private int _commentScrollRestoreGen;
    private double? _pendingTabRestoreCommentOffset;

    public bool IsCommentDetailOpen => CommentDetailPanel.Visibility == Visibility.Visible;

    private bool UsesDetachedCommentsLayout => _mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait;

    private ScrollViewer ActiveCommentsScrollViewer => UsesDetachedCommentsLayout ? WebLeftScroll : CommentsScroll;

    private void WireCommentControlEvents(CommentItemControl ctrl, CommentItem item, long aid, bool isDetailReply, bool wireDetailOpen = true)
    {
        ctrl.TargetOid = aid;
        ctrl.ReplyType = 1;
        ctrl.IsDetailReplyMode = isDetailReply;
        ctrl.ReplyRequested += target =>
        {
            if (!CoreSvc.Session.HasLogin)
            {
                ShowHud("请先登录后再回复");
                return;
            }
            var root = _detailThreadRoot != null && _detailThreadRoot.Replies.Contains(target)
                ? _detailThreadRoot
                : (isDetailReply && _detailThreadRoot != null ? _detailThreadRoot : target);
            if (!IsCommentDetailOpen)
                ShowCommentDetail(root);
            SetReplyTarget(root, target, openPanel: true, focus: true);
        };
        if (!isDetailReply && wireDetailOpen)
        {
            ctrl.DetailRequested += ShowCommentDetail;
        }
        else
        {
            ctrl.ViewConversationRequested += OnViewConversationRequested;
        }
        ctrl.PictureClicked += OpenCommentPicture;
        ctrl.TimestampClicked += sec =>
        {
            if (_disposed || _engine == null) return;
            var dur = _engine.Duration.TotalSeconds;
            if (dur > 0 && sec > dur) sec = Math.Max(0, dur - 1);
            SeekByUser(TimeSpan.FromSeconds(sec));
            _engine.Danmaku.ResetClock(sec);
            ShowHud($"空降至 {FormatTime(TimeSpan.FromSeconds(sec))}", "\uE768");
        };
        ctrl.Deleted += deletedItem =>
        {
            if (_disposed) return;
            if (isDetailReply && _detailThreadRoot != null)
            {
                _detailThreadRoot.Replies.Remove(deletedItem);
                _detailThreadRoot.ReplyCount = Math.Max(0, _detailThreadRoot.ReplyCount - 1);
                _detailThreadRoot.SyncPreviewReplies(prioritizeHot: _commentSort != 2);
                RebuildDetailRepliesUi(_detailThreadRoot);
            }
            else
            {
                if (IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, deletedItem))
                    CloseCommentDetail(restoreScroll: false);
                CommentsStack.Children.Remove(ctrl);
                for (var i = CommentsStack.Children.Count - 1; i >= 0; i--)
                {
                    if (CommentsStack.Children[i] is CommentItemControl existing && existing.Item?.Rpid == deletedItem.Rpid)
                        CommentsStack.Children.RemoveAt(i);
                }
                _commentRpids.Remove(deletedItem.Rpid);
            }
        };
    }

    // ---- 悬浮评论 FAB + 可展开输入面板 + 完整 EmotePickerControl ----

    private void MountCommentFloatingChrome(bool detached)
    {
        if (detached)
        {
            if (SidePanelContentRoot.Children.Contains(CommentFloatingChrome))
            {
                SidePanelContentRoot.Children.Remove(CommentFloatingChrome);
                Grid.SetRow(CommentFloatingChrome, 0);
                Grid.SetRowSpan(CommentFloatingChrome, 1);
                Canvas.SetZIndex(CommentFloatingChrome, 20);
                WebLeftPane.Children.Add(CommentFloatingChrome);
            }
        }
        else
        {
            if (WebLeftPane.Children.Contains(CommentFloatingChrome))
            {
                WebLeftPane.Children.Remove(CommentFloatingChrome);
                Grid.SetRow(CommentFloatingChrome, 0);
                Grid.SetRowSpan(CommentFloatingChrome, 5);
                Canvas.SetZIndex(CommentFloatingChrome, 20);
                SidePanelContentRoot.Children.Add(CommentFloatingChrome);
            }
        }
        UpdateCommentFloatingChromeVisibility();
    }

    private void UpdateCommentFloatingChromeVisibility()
    {
        var show = _activeAid > 0 && !_isFullscreen && !_isPip && (UsesDetachedCommentsLayout || _sideTab == 1);
        CommentFloatingChrome.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BtnBackToComments.Visibility = (show && IsCommentDetailOpen) ? Visibility.Visible : Visibility.Collapsed;
        if (!show && _composerOpen)
            SetComposerOpen(false);
    }

    private void SetComposerOpen(bool open)
    {
        _composerOpen = open;
        CommentComposerPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        CommentFabIcon.Text = open ? "\uE70D" : "\uE70F";
        ToolTipService.SetToolTip(CommentFab, open ? "收起评论输入" : "写评论");
    }

    private void OnCommentFabClick(object sender, RoutedEventArgs e)
    {
        if (!CoreSvc.Session.HasLogin)
        {
            ShowHud("请先登录账号后再发表评论");
            return;
        }
        var next = !_composerOpen;
        SetComposerOpen(next);
        if (next) CommentInput.Focus(FocusState.Programmatic);
    }

    private void OnComposerExpandClick(object sender, RoutedEventArgs e)
    {
        _composerExpanded = !_composerExpanded;
        CommentInput.Height = _composerExpanded ? 200 : 66;
        ComposerExpandIcon.Text = _composerExpanded ? "\uE70D" : "\uE70E";
    }

    private void SetReplyTarget(CommentItem root, CommentItem target, bool openPanel, bool focus)
    {
        _replyRoot = root.Rpid;
        _replyParent = target.Rpid;
        CommentReplyTargetText.Text = $"回复 @{target.UserName}";
        CommentReplyHintBar.Visibility = Visibility.Visible;
        CommentInput.PlaceholderText = $"回复 @{target.UserName}…";
        if (openPanel) SetComposerOpen(true);
        if (focus) CommentInput.Focus(FocusState.Programmatic);
    }

    private void ClearReplyTarget()
    {
        _replyRoot = 0;
        _replyParent = 0;
        CommentReplyHintBar.Visibility = Visibility.Collapsed;
        CommentReplyTargetText.Text = "";
        CommentInput.PlaceholderText = "发一条友善的评论…";
    }

    private void OnCommentReplyCancelClick(object sender, RoutedEventArgs e)
    {
        ClearReplyTarget();
        CommentInput.Focus(FocusState.Programmatic);
    }

    private void OnEmotePickerClick(object sender, RoutedEventArgs e)
    {
        if (_commentEmotePicker == null)
        {
            _commentEmotePicker = new EmotePickerControl();
            _commentEmotePicker.EmoteSelected += entry =>
            {
                var current = CommentInput.Text ?? "";
                var start = Math.Clamp(CommentInput.SelectionStart, 0, current.Length);
                var len = Math.Clamp(CommentInput.SelectionLength, 0, current.Length - start);
                var next = current.Remove(start, len).Insert(start, entry.Text);
                if (CommentInput.MaxLength > 0 && next.Length > CommentInput.MaxLength) return;
                CommentInput.Text = next;
                CommentInput.SelectionStart = Math.Min(next.Length, start + entry.Text.Length);
                _commentEmoteFlyout?.Hide();
                CommentInput.Focus(FocusState.Programmatic);
            };
            _commentEmoteFlyout = new Flyout { Content = _commentEmotePicker };
        }
        _commentEmoteFlyout!.ShowAt((FrameworkElement)sender);
        _ = _commentEmotePicker.EnsureLoadedAsync();
    }

    private void OnCommentInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (!shift)
            {
                e.Handled = true;
                _ = PostCommentAsync();
            }
        }
    }

    private void OnPostCommentClick(object sender, RoutedEventArgs e) => _ = PostCommentAsync();

    private async Task PostCommentAsync()
    {
        var txt = CommentInput.Text.Trim();
        if (string.IsNullOrEmpty(txt) || _activeAid <= 0) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        var session = _playbackSessionGen;
        var thread = _detailThreadRoot;
        var res = await CoreSvc.Api.PostCommentDetailedAsync(_activeAid, txt, _replyRoot, _replyParent, 1);
        if (_disposed || session != _playbackSessionGen || thread != _detailThreadRoot || CommentInput.Text.Trim() != txt) return;
        if (res.Ok)
        {
            CommentInput.Text = "";
            var detailRoot = _detailThreadRoot;
            if (IsCommentDetailOpen && detailRoot != null)
            {
                SetReplyTarget(detailRoot, detailRoot, openPanel: false, focus: false);
                ShowHud(string.IsNullOrWhiteSpace(res.SuccessToast) ? "回复发送成功" : res.SuccessToast);
                if (res.Reply is { Rpid: > 0 } posted)
                {
                    if (!detailRoot.Replies.Any(r => r.Rpid == posted.Rpid))
                    {
                        detailRoot.Replies.Add(posted);
                        detailRoot.ReplyCount = Math.Max(detailRoot.ReplyCount + 1, detailRoot.Replies.Count);
                        detailRoot.SyncPreviewReplies(prioritizeHot: _commentSort != 2);
                        RebuildDetailRepliesUi(detailRoot);
                    }
                }
                else await LoadDetailRepliesAsync(detailRoot, reload: true);
            }
            else
            {
                ClearReplyTarget();
                SetComposerOpen(false);
                ShowHud(string.IsNullOrWhiteSpace(res.SuccessToast) ? "评论发送成功" : res.SuccessToast);
                await LoadCommentsAsync(true);
            }
        }
        else
        {
            if (res.NeedCaptcha && !string.IsNullOrEmpty(res.CaptchaUrl))
                AppShell.OpenBrowser(res.CaptchaUrl, "评论人机验证");
            ShowHud($"发送失败：{res.Err}");
        }
    }

    // ---- 楼中楼评论详情页（1:1 对齐 WPF ShowCommentDetail / CloseCommentDetail） ----

    private int _noticeGeneration;

    internal async Task FocusNotificationAsync(MessageNotification notice)
    {
        int session = _playbackSessionGen, request = ++_noticeGeneration;
        long aid = _activeAid;
        if (_disposed || aid <= 0) return;
        if (!UsesDetachedCommentsLayout) SelectSideTab(1);
        else if (!_commentsLoaded) _ = LoadCommentsAsync(reset: true);
        var previous = _commentScrollRestoreGen;
        var thread = await CoreSvc.Api.FindNoticeThreadAsync(aid, 1, notice.ReplyId, notice.RootReplyId);
        if (_disposed || session != _playbackSessionGen || aid != _activeAid ||
            request != _noticeGeneration || previous != _commentScrollRestoreGen ||
            (!UsesDetachedCommentsLayout && _sideTab != 1)) return;
        if (thread == null)
        {
            ShowHud("暂时找不到这条评论，可能已删除或不可见", "\uE946");
            return;
        }
        ShowCommentDetail(thread, notice.ReplyId);
    }

    internal async Task AuditCommentFocusAsync()
    {
        var root = new CommentItem { Rpid=10, UserName="楼主", Content="评论定位测试", ReplyCount=20 };
        for (int n=1; n<=20; ++n)
            root.Replies.Add(new CommentItem { Rpid=10+n, UserName="回复 "+n, Content="第 "+n+" 条回复" });
        ShowCommentDetail(root, 28);
        await Task.Delay(350);
        var target = DetailRepliesStack.Children.OfType<CommentItemControl>().Single(c => c.Item?.Rpid == 28);
        var viewer = ActiveCommentsScrollViewer;
        var y = target.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point()).Y;
        if (((Border)target.FindName("RootBorder")).Background == null || y < -1 || y > viewer.ActualHeight - 10)
            throw new InvalidOperationException($"Selected reply at {y} outside viewport {viewer.ActualHeight}");
    }

    private void ShowCommentDetail(CommentItem threadRoot) => ShowCommentDetail(threadRoot, 0);

    private void ShowCommentDetail(CommentItem threadRoot, long focusId)
    {
        if (_disposed || threadRoot == null) return;
        CloseCommentPicture();

        if (!IsCommentDetailOpen)
        {
            _savedCommentScrollOffset = ActiveCommentsScrollViewer.VerticalOffset;
            _savedCommentTabLabel = SideTabComments.Content?.ToString() ?? "评论";
        }

        CancelDetailLoad();
        _detailThreadRoot = threadRoot;
        _detailByHot = false;

        var focusCtrl = new CommentItemControl
        {
            IsFocusHeaderMode = true,
            Item = threadRoot
        };
        WireCommentControlEvents(focusCtrl, threadRoot, _activeAid, isDetailReply: false, wireDetailOpen: false);
        CommentDetailFocusHost.Content = focusCtrl;

        RebuildDetailRepliesUi(threadRoot);

        CommentsSortHeader.Visibility = Visibility.Collapsed;
        CommentsStack.Visibility = Visibility.Collapsed;
        BtnMoreComments.Visibility = Visibility.Collapsed;
        CommentDetailPanel.Visibility = Visibility.Visible;
        if (!UsesDetachedCommentsLayout)
        {
            SideTabComments.Content = "评论详情";
            MoveSideTabIndicator(animate: false);
        }

        // 进详情页默认切回复语义为回复楼主，但不强弹输入面板打扰阅读
        SetReplyTarget(threadRoot, threadRoot, openPanel: false, focus: false);
        UpdateCommentFloatingChromeVisibility();

        var enterGen = ++_commentScrollRestoreGen;
        if (UsesDetachedCommentsLayout)
        {
            // 等 CommentDetailPanel 完成真实布局后再显式定位，避免布局前 StartBringIntoView 引起网页布局错位/视频遮挡
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_disposed || enterGen != _commentScrollRestoreGen || !IsCommentDetailOpen) return;
                WebLeftScroll.UpdateLayout();
                if (_mountedLayout == PlayerLayoutMode.Web)
                {
                    var inlineH = _webCachedInlineH > 100 ? _webCachedInlineH : WebVideoPlaceholder.ActualHeight;
                    var targetY = (_savedCommentScrollOffset >= inlineH * 0.68 && WebLeftScroll.ScrollableHeight >= inlineH)
                        ? inlineH
                        : 0.0;
                    WebLeftScroll.ChangeView(null, targetY, null, disableAnimation: true);
                }
                else
                {
                    WebLeftScroll.ChangeView(null, 0, null, disableAnimation: true);
                }
            });
        }
        else
        {
            CommentsScroll.UpdateLayout();
            CommentsScroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        if (focusId != 0)
        {
            var target = focusId == threadRoot.Rpid ? focusCtrl :
                DetailRepliesStack.Children.OfType<CommentItemControl>().FirstOrDefault(c => c.Item?.Rpid == focusId);
            if (target == null) return;
            target.HighlightNotice();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_disposed || enterGen != _commentScrollRestoreGen || !IsCommentDetailOpen) return;
                var scroller = ActiveCommentsScrollViewer;
                scroller.UpdateLayout();
                var position = target.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point());
                scroller.ChangeView(null, Math.Max(0, scroller.VerticalOffset + position.Y - 12), null, true);
            });
        }
        else if (threadRoot.HasMoreReplies)
            _ = LoadDetailRepliesAsync(threadRoot, pages: 3);
    }

    private void OnDetailTimeClick(object sender, RoutedEventArgs e) => SetDetailSort(false);
    private void OnDetailHotClick(object sender, RoutedEventArgs e) => SetDetailSort(true);

    private void SetDetailSort(bool byHot)
    {
        if (_detailThreadRoot == null || _detailByHot == byHot) return;
        _detailByHot = byHot;
        RebuildDetailRepliesUi(_detailThreadRoot);
    }

    private void RebuildDetailRepliesUi(CommentItem root)
    {
        CommentItemControl.UpdateReplySortButtons(DetailTimeBtn, DetailHotBtn, _detailByHot);
        var total = Math.Max(root.ReplyCount, root.Replies.Count);
        CommentDetailCountText.Text = total > 0 ? $"相关回复共 {total} 条" : "暂无回复";

        // 按模型复用已绑定控件，翻页仅插入新回复，排序不重建头像、富文本和图片。
        var children = DetailRepliesStack.Children;
        var realized = new Dictionary<CommentItem, CommentItemControl>();
        foreach (var ctrl in children.OfType<CommentItemControl>())
            if (ctrl.Item != null) realized[ctrl.Item] = ctrl;
        int index = 0;
        foreach (var reply in root.OrderedDetailReplies(_detailByHot))
        {
            if (!realized.TryGetValue(reply, out var ctrl))
            {
                ctrl = new CommentItemControl { IsDetailReplyMode = true, Item = reply };
                WireCommentControlEvents(ctrl, reply, _activeAid, isDetailReply: true);
            }
            else if (index < children.Count && ReferenceEquals(children[index], ctrl))
            {
                index++;
                continue;
            }
            else children.Remove(ctrl);
            children.Insert(index++, ctrl);
        }
        while (children.Count > index) children.RemoveAt(children.Count - 1);

        BtnMoreDetailReplies.Content = root.IsLoadingReplies ? "正在加载回复…" : root.ReplyMoreText;
        BtnMoreDetailReplies.IsEnabled = !root.IsLoadingReplies;
        BtnMoreDetailReplies.Visibility = root.HasMoreReplies ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelDetailLoad()
    {
        ++_detailLoadGeneration;
        if (_detailThreadRoot != null) _detailThreadRoot.IsLoadingReplies = false;
    }

    private async Task LoadDetailRepliesAsync(CommentItem root, int pages = 1, bool reload = false)
    {
        if (_disposed || _activeAid <= 0 || (root.IsLoadingReplies && !reload)) return;
        var generation = ++_detailLoadGeneration;
        var aid = _activeAid;
        var account = CoreSvc.Session.CaptureAccount();
        bool Current() => !_disposed && generation == _detailLoadGeneration && aid == _activeAid &&
            IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, root);
        root.IsLoadingReplies = true;
        BtnMoreDetailReplies.IsEnabled = false;
        BtnMoreDetailReplies.Content = "正在加载回复…";
        var failed = false;
        try
        {
            for (var i = 0; i < pages && (reload || root.HasMoreReplies); i++)
            {
                var page = reload ? 1 : root.RepliesNextPage;
                var result = await CoreSvc.Api.GetReplyRepliesAsync(aid, root.Rpid, pn: page, ps: 20);
                if (!Current() || !account.IsCurrent) return;
                if (!result.ok) { failed = true; break; }
                if (result.items.Count == 0)
                {
                    root.ReplyCount = root.Replies.Count;
                    break;
                }
                if (!reload) root.RepliesNextPage = page + 1;
                var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
                foreach (var reply in result.items)
                    if (reply.Rpid > 0 && seen.Add(reply.Rpid)) root.Replies.Add(reply);
                root.ReplyCount = Math.Max(root.ReplyCount, root.Replies.Count);
                root.SyncPreviewReplies(prioritizeHot: _commentSort != 2);
                // 每页返回即可阅读，沿用用户等待期间选择的顺序。
                RebuildDetailRepliesUi(root);
            }
        }
        catch (Exception ex) { failed = true; CoreHost.ReportError(ex); }
        finally
        {
            if (Current())
            {
                root.IsLoadingReplies = false;
                root.NotifyRepliesChanged();
                BtnMoreDetailReplies.IsEnabled = true;
                BtnMoreDetailReplies.Visibility = root.HasMoreReplies ? Visibility.Visible : Visibility.Collapsed;
                BtnMoreDetailReplies.Content = failed ? "加载失败，点击重试" : root.ReplyMoreText;
                if (failed && !root.HasMoreReplies) ShowHud("回复刷新失败");
            }
        }
    }

    private void OnLoadMoreDetailRepliesClick(object sender, RoutedEventArgs e)
    {
        if (_detailThreadRoot is { } root) _ = LoadDetailRepliesAsync(root);
    }

    private void OnViewConversationRequested(CommentItem reply)
    {
        if (reply.ParentRpid <= 0) return;
        var targetCtrl = DetailRepliesStack.Children
            .OfType<CommentItemControl>()
            .FirstOrDefault(c => c.Item?.Rpid == reply.ParentRpid);
        if (targetCtrl == null)
        {
            ShowHud("被回复的那条尚未加载，请先点下方「展开更多回复」");
            return;
        }
        targetCtrl.StartBringIntoView();
        FlashHighlightElement(targetCtrl);
    }

    private void OnCommentDetailBackClick(object sender, RoutedEventArgs e) => CloseCommentDetail(restoreScroll: true);

    private void CloseCommentDetail(bool restoreScroll)
    {
        if (!IsCommentDetailOpen) return;
        CloseCommentPicture();
        var closingRpid = _detailThreadRoot?.Rpid ?? 0;
        CancelDetailLoad();
        _detailThreadRoot?.TrimRepliesToPreview();
        _detailThreadRoot = null;

        CommentDetailPanel.Visibility = Visibility.Collapsed;
        CommentDetailFocusHost.Content = null;
        DetailRepliesStack.Children.Clear();
        CommentsSortHeader.Visibility = Visibility.Visible;
        CommentsStack.Visibility = Visibility.Visible;
        BtnMoreComments.Visibility = _commentCursor != null ? Visibility.Visible : Visibility.Collapsed;
        if (!UsesDetachedCommentsLayout)
        {
            SideTabComments.Content = _savedCommentTabLabel;
            MoveSideTabIndicator(animate: false);
        }

        // 先重绑来源评论卡片，确保 ScrollViewer 测量前各卡片高度已就绪
        var origin = closingRpid > 0
            ? CommentsStack.Children.OfType<CommentItemControl>().FirstOrDefault(c => c.Item?.Rpid == closingRpid)
            : null;
        origin?.Rebind();

        ClearReplyTarget();
        UpdateCommentFloatingChromeVisibility();

        if (restoreScroll)
        {
            _pendingTabRestoreCommentOffset = null;
            RestoreCommentsScrollPosition(_savedCommentScrollOffset, origin);
        }
        else if (!UsesDetachedCommentsLayout && _savedCommentScrollOffset > 0)
        {
            // 并排模式经由切去「简介」退出的详情页，记住原滚位待切回「评论」时恢复
            _pendingTabRestoreCommentOffset = _savedCommentScrollOffset;
        }
    }

    private void RestoreCommentsScrollPosition(double targetOffset, CommentItemControl? highlightTarget = null)
    {
        var restoreGen = ++_commentScrollRestoreGen;
        void Apply(bool flash)
        {
            if (_disposed || restoreGen != _commentScrollRestoreGen || IsCommentDetailOpen) return;
            var sv = ActiveCommentsScrollViewer;
            sv.UpdateLayout();
            var clamped = Math.Clamp(targetOffset, 0, Math.Max(0, sv.ScrollableHeight));
            sv.ChangeView(null, clamped, null, disableAnimation: true);
            if (flash && highlightTarget != null)
                FlashHighlightElement(highlightTarget);
        }

        // 同步 UpdateLayout 后立即恢复，避免先闪到顶部；再用 Low 优先级补一次校准以吸收异步排版高度变化
        Apply(flash: true);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_disposed || restoreGen != _commentScrollRestoreGen || IsCommentDetailOpen) return;
            var sv = ActiveCommentsScrollViewer;
            sv.UpdateLayout();
            var clamped = Math.Clamp(targetOffset, 0, Math.Max(0, sv.ScrollableHeight));
            if (Math.Abs(sv.VerticalOffset - clamped) > 2.0)
                sv.ChangeView(null, clamped, null, disableAnimation: true);
        });
    }

    private static async void FlashHighlightElement(FrameworkElement fe)
    {
        try
        {
            for (var i = 0; i < 2; i++)
            {
                if (!fe.IsLoaded) return;
                fe.Opacity = 0.35;
                await Task.Delay(130);
                if (!fe.IsLoaded) return;
                fe.Opacity = 1.0;
                await Task.Delay(130);
            }
        }
        catch
        {
            try { fe.Opacity = 1.0; } catch { }
        }
    }

    // ---- 原生评论图片展开方案（1:1 复刻 WPF PlayerWindow.CommentImages.cs） ----

    private bool UseInlineCommentPicture =>
        UsesDetachedCommentsLayout
        || _mountedLayout == PlayerLayoutMode.TabletPortrait
        || (_commentGallery is { NaturalHeight: > 0, NaturalWidth: > 0 } g
            ? g.NaturalHeight > g.NaturalWidth
            : _commentPicturePortrait);

    private void OpenCommentPicture(CommentItemControl ownerCtrl, CommentPicture picture, IReadOnlyList<CommentPicture> allPics)
    {
        if (_disposed) return;
        CloseCommentPicture();

        _commentPictureOwner = ownerCtrl;
        _commentPicturePortrait = picture.Height > picture.Width && picture.Width > 0;
        ownerCtrl.PicturesWrapElement.SizeChanged += OnInlinePictureOwnerSizeChanged;

        var urls = allPics.Select(p => p.Url).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        if (urls.Count == 0) urls.Add(picture.Url);

        _commentGallery = new WinUiInlineImageGallery(showPopoutButton: true);
        _commentGallery.CloseRequested += CloseCommentPicture;
        _commentGallery.ImageReady += UpdateCommentPicturePlacement;

        UpdateCommentPicturePlacement();
        _ = _commentGallery.OpenAsync(urls, Math.Max(0, urls.IndexOf(picture.Url)));
    }

    private void OnInlinePictureOwnerSizeChanged(object sender, SizeChangedEventArgs e) => UpdateInlinePictureSize();

    private void UpdateCommentPicturePlacement()
    {
        if (_commentGallery == null || _disposed) return;
        var hidden = _isFullscreen || _isFillWindow || _listenMode;
        if (hidden)
        {
            RestorePictureSplit();
            return;
        }

        if (UseInlineCommentPicture && _commentPictureOwner != null)
        {
            RestorePictureSplit();
            var slot = _commentPictureOwner.InlinePictureSlotElement;
            if (!ReferenceEquals(slot.Content, _commentGallery))
            {
                OriginalImageHost.Content = null;
                _commentGallery.SetInline(true);
                _commentPictureOwner.SetInlinePictureExpanded(true);
                slot.Content = _commentGallery;
            }
            UpdateInlinePictureSize();
            DispatcherQueue.TryEnqueue(() =>
            {
                try { _commentGallery?.StartBringIntoView(); } catch { }
            });
        }
        else
        {
            // 并排模式 + 横图：左列上 34% 视频保持实时播放，下 66% 原生展开交互大图画廊！
            if (_commentPictureOwner != null)
                _commentPictureOwner.SetInlinePictureExpanded(false);
            _commentGallery.SetInline(false);
            _commentGallery.Height = double.NaN;
            OriginalImageHost.Content = _commentGallery;
            OriginalPicturePane.Visibility = Visibility.Visible;
            _pictureSplitActive = true;
            UpdatePictureSplitGeometry();
        }
    }

    private void UpdateInlinePictureSize()
    {
        if (_commentGallery != null && UseInlineCommentPicture && _pictureSplitActive)
        {
            UpdateCommentPicturePlacement();
            return;
        }
        if (!UseInlineCommentPicture || _commentGallery == null || _commentPictureOwner == null) return;
        var slot = _commentPictureOwner.InlinePictureSlotElement;
        var availW = Math.Max(180, (_commentPictureOwner.ActualWidth > 60 ? _commentPictureOwner.ActualWidth - 42 : 300));
        slot.Width = availW;
        _commentGallery.Height = _commentGallery.NaturalWidth > 0
            ? Math.Clamp(availW * _commentGallery.NaturalHeight / _commentGallery.NaturalWidth, 180, 1400)
            : 280;
    }

    private void UpdatePictureSplitGeometry()
    {
        if (!_pictureSplitActive || UsesDetachedCommentsLayout || _disposed) return;
        var bodyW = BodyGrid.ActualWidth > 100 ? BodyGrid.ActualWidth : 1280;
        var bodyH = BodyGrid.ActualHeight > 100 ? BodyGrid.ActualHeight : 716;
        var colW = Math.Max(320, bodyW - 400);
        var videoH = Math.Round(Math.Min(colW * 9.0 / 16.0, Math.Max(140, bodyH * 0.34)));

        PictureVideoSpacer.Height = videoH;
        VideoStageHost.HorizontalAlignment = HorizontalAlignment.Left;
        VideoStageHost.VerticalAlignment = VerticalAlignment.Top;
        VideoStageHost.Width = colW;
        VideoStageHost.Height = videoH;
        Canvas.SetZIndex(VideoStageHost, 5);
    }

    private void RestorePictureSplit()
    {
        OriginalPicturePane.Visibility = Visibility.Collapsed;
        OriginalImageHost.Content = null;
        if (!_pictureSplitActive) return;
        _pictureSplitActive = false;
        if (UsesDetachedCommentsLayout || _mountedLayout == PlayerLayoutMode.TabletPortrait) return;

        VideoStageHost.Width = double.NaN;
        VideoStageHost.Height = double.NaN;
        VideoStageHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        VideoStageHost.VerticalAlignment = VerticalAlignment.Stretch;
        Canvas.SetZIndex(VideoStageHost, 0);
    }

    private void CloseCommentPicture()
    {
        if (_commentGallery != null)
        {
            _commentGallery.CloseRequested -= CloseCommentPicture;
            _commentGallery.ImageReady -= UpdateCommentPicturePlacement;
            _commentGallery.Cancel();
            _commentGallery = null;
        }
        if (_commentPictureOwner != null)
        {
            _commentPictureOwner.PicturesWrapElement.SizeChanged -= OnInlinePictureOwnerSizeChanged;
            _commentPictureOwner.SetInlinePictureExpanded(false);
            _commentPictureOwner = null;
        }
        RestorePictureSplit();
    }

    /// <summary>供自动化视觉审计展示并排模式左列 34%/66% 原生评论图片展开态。</summary>
    public void PreviewCommentPictureSplitForAudit(string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return;
        CloseCommentPicture();
        _commentPicturePortrait = false;
        _commentGallery = new WinUiInlineImageGallery(showPopoutButton: true);
        _commentGallery.CloseRequested += CloseCommentPicture;
        _commentGallery.SetInline(false);
        OriginalImageHost.Content = _commentGallery;
        OriginalPicturePane.Visibility = Visibility.Visible;
        _pictureSplitActive = true;
        UpdatePictureSplitGeometry();
        _ = _commentGallery.OpenAsync(new[] { imageUrl }, 0);
    }

    public void ClearCommentPictureForAudit() => CloseCommentPicture();

    public void SetControlBarVisibleForAudit(bool visible) => SetControlBarVisible(visible);
}
