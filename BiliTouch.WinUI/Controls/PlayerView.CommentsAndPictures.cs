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

    public bool IsCommentDetailOpen => CommentDetailPanel.Visibility == Visibility.Visible;

    private bool UsesDetachedCommentsLayout => _mountedLayout is PlayerLayoutMode.Web or PlayerLayoutMode.Portrait;

    private ScrollViewer ActiveCommentsScrollViewer => UsesDetachedCommentsLayout ? WebLeftScroll : CommentsScroll;

    private void WireCommentControlEvents(CommentItemControl ctrl, CommentItem item, long aid, bool isDetailReply)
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
        if (!isDetailReply)
        {
            ctrl.DetailRequested += ShowCommentDetail;
        }
        else
        {
            ctrl.ViewConversationRequested += OnViewConversationRequested;
        }
        ctrl.PictureClicked += OpenCommentPicture;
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
        var show = _activeAid > 0 && !_isFullscreen && (UsesDetachedCommentsLayout || _sideTab == 1);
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

        var res = await CoreSvc.Api.PostCommentDetailedAsync(_activeAid, txt, _replyRoot, _replyParent, 1);
        if (res.Ok)
        {
            CommentInput.Text = "";
            var detailRoot = _detailThreadRoot;
            if (IsCommentDetailOpen && detailRoot != null)
            {
                SetReplyTarget(detailRoot, detailRoot, openPanel: false, focus: false);
                ShowHud(string.IsNullOrWhiteSpace(res.SuccessToast) ? "回复发送成功" : res.SuccessToast);
                await ReloadDetailThreadRepliesAsync(detailRoot);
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

    private void ShowCommentDetail(CommentItem threadRoot)
    {
        if (_disposed || threadRoot == null) return;
        CloseCommentPicture();

        if (!IsCommentDetailOpen)
        {
            _savedCommentScrollOffset = ActiveCommentsScrollViewer.VerticalOffset;
            _savedCommentTabLabel = SideTabComments.Content?.ToString() ?? "评论";
        }

        _detailThreadRoot = threadRoot;
        SortRepliesInPlace(threadRoot);

        var focusCtrl = new CommentItemControl
        {
            Item = threadRoot,
            IsFocusHeaderMode = true
        };
        WireCommentControlEvents(focusCtrl, threadRoot, _activeAid, isDetailReply: false);
        CommentDetailFocusHost.Content = focusCtrl;

        RebuildDetailRepliesUi(threadRoot);

        CommentsStack.Visibility = Visibility.Collapsed;
        BtnMoreComments.Visibility = Visibility.Collapsed;
        CommentDetailPanel.Visibility = Visibility.Visible;
        if (!UsesDetachedCommentsLayout) SideTabComments.Content = "评论详情";

        // 进详情页默认切回复语义为回复楼主，但不强弹输入面板打扰阅读
        SetReplyTarget(threadRoot, threadRoot, openPanel: false, focus: false);
        UpdateCommentFloatingChromeVisibility();

        if (UsesDetachedCommentsLayout)
            CommentDetailPanel.StartBringIntoView();
        else
            CommentsScroll.ChangeView(null, 0, null, disableAnimation: true);

        if (threadRoot.HasMoreReplies)
            _ = AutoCompleteThreadRepliesAsync(threadRoot);
    }

    private void RebuildDetailRepliesUi(CommentItem root)
    {
        DetailRepliesStack.Children.Clear();
        var total = Math.Max(root.ReplyCount, root.Replies.Count);
        CommentDetailCountText.Text = total > 0 ? $"相关回复共 {total} 条" : "暂无回复";

        foreach (var r in root.Replies)
        {
            var ctrl = new CommentItemControl { Item = r, IsDetailReplyMode = true };
            WireCommentControlEvents(ctrl, r, _activeAid, isDetailReply: true);
            DetailRepliesStack.Children.Add(ctrl);
        }

        BtnMoreDetailReplies.Content = string.IsNullOrEmpty(root.ReplyMoreText) ? "展开更多回复" : root.ReplyMoreText;
        BtnMoreDetailReplies.Visibility = root.HasMoreReplies ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SortRepliesInPlace(CommentItem root)
    {
        var prioritizeHot = _commentSort != 2;
        if (root.Replies.Count >= 2)
        {
            var ordered = prioritizeHot
                ? CommentItem.OrderRepliesByHotPriority(root.Replies).ToList()
                : root.Replies.OrderByDescending(r => r.Ctime).ThenByDescending(r => r.Rpid).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var idx = root.Replies.IndexOf(ordered[i]);
                if (idx != i) root.Replies.Move(idx, i);
            }
        }
        root.SyncPreviewReplies(prioritizeHot: prioritizeHot);
    }

    private async Task AutoCompleteThreadRepliesAsync(CommentItem root)
    {
        var aidAtStart = _activeAid;
        var guard = 0;
        try
        {
            while (!_disposed && root.HasMoreReplies && guard++ < 3)
            {
                var (_, _, more) = await CoreSvc.Api.GetReplyRepliesAsync(aidAtStart, root.Rpid, pn: root.RepliesNextPage, ps: 20);
                if (_disposed || _activeAid != aidAtStart || !IsCommentDetailOpen || !ReferenceEquals(_detailThreadRoot, root)) return;
                if (more.Count == 0)
                {
                    root.ReplyCount = root.Replies.Count;
                    break;
                }
                root.RepliesNextPage++;
                var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
                var added = 0;
                foreach (var r in more)
                {
                    if (r.Rpid > 0 && seen.Add(r.Rpid)) { root.Replies.Add(r); added++; }
                }
                if (added == 0) break;
                await Task.Yield();
            }
            if (_disposed || !IsCommentDetailOpen || !ReferenceEquals(_detailThreadRoot, root)) return;
            SortRepliesInPlace(root);
            RebuildDetailRepliesUi(root);
        }
        catch { }
    }

    private async Task ReloadDetailThreadRepliesAsync(CommentItem root)
    {
        var aidAtStart = _activeAid;
        var (_, _, list) = await CoreSvc.Api.GetReplyRepliesAsync(aidAtStart, root.Rpid, pn: 1, ps: 20);
        if (_disposed || _activeAid != aidAtStart || list.Count == 0) return;
        root.RepliesNextPage = 2;
        root.Replies.Clear();
        var seen = new HashSet<long>();
        foreach (var r in list)
            if (r.Rpid > 0 && seen.Add(r.Rpid)) root.Replies.Add(r);
        if (root.ReplyCount < root.Replies.Count) root.ReplyCount = root.Replies.Count;
        SortRepliesInPlace(root);
        if (IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, root))
            RebuildDetailRepliesUi(root);
    }

    private async void OnLoadMoreDetailRepliesClick(object sender, RoutedEventArgs e)
    {
        var root = _detailThreadRoot;
        if (_disposed || root == null || _activeAid <= 0 || root.IsLoadingReplies) return;
        root.IsLoadingReplies = true;
        BtnMoreDetailReplies.IsEnabled = false;
        try
        {
            var (_, _, more) = await CoreSvc.Api.GetReplyRepliesAsync(_activeAid, root.Rpid, pn: root.RepliesNextPage, ps: 20);
            if (_disposed) return;
            root.RepliesNextPage++;
            var seen = new HashSet<long>(root.Replies.Select(x => x.Rpid));
            foreach (var r in more)
                if (r.Rpid > 0 && seen.Add(r.Rpid)) root.Replies.Add(r);
            if (more.Count == 0 || root.Replies.Count >= root.ReplyCount)
                root.ReplyCount = root.Replies.Count;
            SortRepliesInPlace(root);
            if (IsCommentDetailOpen && ReferenceEquals(_detailThreadRoot, root))
                RebuildDetailRepliesUi(root);
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally
        {
            root.IsLoadingReplies = false;
            if (!_disposed) BtnMoreDetailReplies.IsEnabled = true;
        }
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
        _detailThreadRoot?.TrimRepliesToPreview();
        _detailThreadRoot = null;

        CommentDetailPanel.Visibility = Visibility.Collapsed;
        CommentDetailFocusHost.Content = null;
        DetailRepliesStack.Children.Clear();
        CommentsStack.Visibility = Visibility.Visible;
        BtnMoreComments.Visibility = _commentCursor != null ? Visibility.Visible : Visibility.Collapsed;
        if (!UsesDetachedCommentsLayout) SideTabComments.Content = _savedCommentTabLabel;

        ClearReplyTarget();
        UpdateCommentFloatingChromeVisibility();

        if (restoreScroll)
        {
            var targetOffset = _savedCommentScrollOffset;
            DispatcherQueue.TryEnqueue(() =>
            {
                ActiveCommentsScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
                if (closingRpid > 0)
                {
                    var origin = CommentsStack.Children.OfType<CommentItemControl>().FirstOrDefault(c => c.Item?.Rpid == closingRpid);
                    if (origin != null)
                    {
                        origin.Rebind();
                        FlashHighlightElement(origin);
                    }
                }
            });
        }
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
