using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 1:1 复刻原版 WPF Views/Pages/DynamicDetailPage.xaml/.cs + DynamicDetailViewModel：
/// - 完整拉取 GetDynamicDetailAsync（及专栏原文 GetNativeArticleAsync），修复原动态截断与 CommentOid/CommentType 错位；
/// - 桌面左 3* 右 2* 双栏分屏 + 平板竖屏自动上下堆叠；
/// - 评论图片左下角原生 InlineImageGallery 展开（不弹窗！）；
/// - 完整 EmotePickerControl（全部/收藏集/小黄脸/颜文字）与小/大表情富文本渲染。
/// </summary>
public sealed partial class DynamicDetailPage : Page
{
    private readonly DynamicItem _item;
    private readonly HashSet<long> _seenRpids = new();
    private int _sortMode = 2; // 2=最热(B站动态接口), 0=最新
    private int _page = 1;
    private bool _hasMore = true;
    private bool _loadingComments;
    private bool _commentsReady;
    private int _commentGen;
    private long _replyRoot;
    private long _replyParent;

    private WinUiModuleGestures? _gestures;
    private WinUiInlineImageGallery? _inlineGallery;
    private Flyout? _emoteFlyout;
    private EmotePickerControl? _emotePicker;
    private bool _initialized;

    private MessageNotification? _notice;

    public DynamicDetailPage(DynamicItem item, MessageNotification? notice = null)
    {
        _notice = notice;
        InitializeComponent();
        ActionReaction.AttachTyping(ReplyBox, TypingSlot);
        _item = item;
        MainCard.IsDetail = true;
        MainCard.Item = item;
        MainCard.CommentRequested += () => ReplyBox.Focus(FocusState.Programmatic);
        MainCard.ImageRequested += (urls, idx, author) => ShowInlineImage(urls, idx, string.IsNullOrEmpty(author) ? "动态图片" : $"{author} 的动态图片");

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        WinUiResponsive.PostureChanged -= OnPostureChanged;
        WinUiResponsive.PostureChanged += OnPostureChanged;
        ApplyPostureLayout();

        if (_gestures == null)
        {
            _gestures = WinUiModuleGestures.Install(
                CommentsScrollHost, CommentsScrollHost, () => CommentsScroller, () => LoadCommentsAsync(reset: true));
        }

        UpdateSortStyles();
        if (_initialized) return;
        _initialized = true;

        // 1:1 对齐 WPF DynamicDetailViewModel.InitializeCoreAsync：
        // 若列表项已带合法 CommentOid/CommentType 则立刻并发拉评论，同时拉完整动态详情并在 ID 变更时刷新评论
        var prevIdentity = (_item.CommentOid, _item.CommentType);
        var hasIdentity = long.TryParse(prevIdentity.CommentOid, out var oidCheck) && oidCheck > 0 && prevIdentity.CommentType > 0;
        _commentsReady = hasIdentity;
        var initialCommentsTask = hasIdentity ? LoadCommentsAsync(reset: true) : Task.CompletedTask;

        await RefreshDetailAsync();
        _commentsReady = true;

        if (!hasIdentity || prevIdentity != (_item.CommentOid, _item.CommentType))
            await LoadCommentsAsync(reset: true);
        else
            await initialCommentsTask;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        WinUiResponsive.PostureChanged -= OnPostureChanged;
        CloseInlineImage();
    }

    private void OnPostureChanged() => DispatcherQueue.TryEnqueue(ApplyPostureLayout);

    private void OnDetailBodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (WinUiResponsive.CurrentPosture == WinUiLayoutPosture.TabletPortrait)
            UpdatePortraitBodyCap();
    }

    private void ApplyPostureLayout()
    {
        var tablet = WinUiResponsive.CurrentPosture == WinUiLayoutPosture.TabletPortrait || ActualWidth is > 100 and < 780;
        if (tablet)
        {
            DetailBody.Margin = new Thickness(12, 6, 12, 12);
            DetailLeftCol.MinWidth = 0;
            DetailLeftCol.Width = new GridLength(1, GridUnitType.Star);
            DetailMidCol.Width = new GridLength(0);
            DetailRightCol.MinWidth = 0;
            DetailRightCol.Width = new GridLength(0);
            DetailDivider.Visibility = Visibility.Collapsed;
            DetailTopRow.Height = GridLength.Auto;
            UpdatePortraitBodyCap();

            Grid.SetRow(DynamicBodyScroll, 0);
            Grid.SetColumn(DynamicBodyScroll, 0);
            Grid.SetColumnSpan(DynamicBodyScroll, 3);
            Grid.SetRow(CommentsPane, 1);
            Grid.SetColumn(CommentsPane, 0);
            Grid.SetColumnSpan(CommentsPane, 3);
        }
        else
        {
            DetailBody.Margin = new Thickness(24, 10, 24, 18);
            DetailTopRow.MaxHeight = double.PositiveInfinity;
            DetailTopRow.Height = new GridLength(0);
            DetailLeftCol.MinWidth = 260;
            DetailLeftCol.Width = new GridLength(3, GridUnitType.Star);
            DetailMidCol.Width = new GridLength(20);
            DetailRightCol.MinWidth = 300;
            DetailRightCol.Width = new GridLength(2, GridUnitType.Star);
            DetailDivider.Visibility = Visibility.Visible;

            Grid.SetRow(DynamicBodyScroll, 1);
            Grid.SetColumn(DynamicBodyScroll, 0);
            Grid.SetColumnSpan(DynamicBodyScroll, 1);
            Grid.SetRow(CommentsPane, 1);
            Grid.SetColumn(CommentsPane, 2);
            Grid.SetColumnSpan(CommentsPane, 1);
        }
    }

    private void UpdatePortraitBodyCap()
    {
        var h = DetailColumns.ActualHeight > 0 ? DetailColumns.ActualHeight : ActualHeight;
        DetailTopRow.MaxHeight = h > 0 ? Math.Max(220, Math.Round(h * 0.45)) : 380;
    }

    private async Task RefreshDetailAsync()
    {
        if (string.IsNullOrWhiteSpace(_item.Id)) return;
        DetailLoadingBar.Visibility = Visibility.Visible;
        DetailLoadingRing.IsActive = true;
        DetailErrorBar.Visibility = Visibility.Collapsed;
        try
        {
            var res = await CoreSvc.Api.GetDynamicDetailAsync(_item.Id);
            if (res.ok && res.item != null)
            {
                _item.RefreshFrom(res.item);
                if (_item.Kind == DynamicKind.Article && !string.IsNullOrWhiteSpace(_item.ArticleId))
                {
                    var art = await CoreSvc.Api.GetNativeArticleAsync(_item.ArticleId);
                    if (art.ok)
                    {
                        _item.Text = art.text;
                        _item.Pictures = art.pictures;
                    }
                }
                MainCard.RefreshFromItem();
            }
            else if (!string.IsNullOrWhiteSpace(res.err) && string.IsNullOrWhiteSpace(_item.Text) && _item.Pictures.Count == 0 && _item.Video == null)
            {
                DetailErrorText.Text = res.err;
                DetailErrorBar.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            DetailErrorText.Text = "完整动态加载失败：" + ex.Message;
            DetailErrorBar.Visibility = Visibility.Visible;
        }
        finally
        {
            DetailLoadingRing.IsActive = false;
            DetailLoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSortStyles()
    {
        var hotOn = _sortMode == 2;
        var onBg = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush;
        var onFg = Application.Current.Resources["BiliAccentTextStrongBrush"] as Brush;
        var offBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        var offFg = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;

        SortHotBtn.Background = hotOn ? onBg : offBg;
        SortHotBtn.Foreground = hotOn ? onFg : offFg;
        SortHotBtn.FontWeight = hotOn ? FontWeights.Bold : FontWeights.Normal;

        SortTimeBtn.Background = !hotOn ? onBg : offBg;
        SortTimeBtn.Foreground = !hotOn ? onFg : offFg;
        SortTimeBtn.FontWeight = !hotOn ? FontWeights.Bold : FontWeights.Normal;
    }

    private async Task LoadCommentsAsync(bool reset)
    {
        if (!_commentsReady) return;
        if (!reset && (_loadingComments || !_hasMore)) return;

        var gen = reset ? ++_commentGen : _commentGen;
        if (reset)
        {
            _page = 1;
            _hasMore = true;
            _seenRpids.Clear();
            CommentsStack.Children.Clear();
            BtnLoadMore.Visibility = Visibility.Collapsed;
            BtnRetryComments.Visibility = Visibility.Collapsed;
            CommentsStatusText.Visibility = Visibility.Collapsed;
        }

        _loadingComments = true;
        LoadingRing.IsActive = true;
        try
        {
            var oid = !string.IsNullOrWhiteSpace(_item.CommentOid) ? _item.CommentOid : _item.Id;
            var type = _item.CommentType > 0 ? _item.CommentType : 17;
            var (ok, err, items, hasMore, total) = await CoreSvc.Api.GetDynamicRepliesAsync(oid, type, _page, _sortMode);
            if (gen != _commentGen) return;

            if (!ok)
            {
                if (reset)
                {
                    CommentsStatusText.Text = err ?? "评论加载失败";
                    CommentsStatusText.Visibility = Visibility.Visible;
                    BtnRetryComments.Visibility = Visibility.Visible;
                }
                return;
            }

            CommentHeader.Text = total > 0 ? $"评论 ({VideoItem.FormatCount(total)})" : "评论";
            long.TryParse(oid, out var oidNum);

            CommentItem? focused = null;
            if (reset && _notice is { } notice)
            {
                focused = await CoreSvc.Api.FindNoticeThreadAsync(oidNum, type, notice.ReplyId, notice.RootReplyId);
                if (gen != _commentGen) return;
                if (focused != null) items.Insert(0, focused);
                else
                {
                    CommentsStatusText.Text = "暂时找不到这条评论，可能已删除或不可见";
                    CommentsStatusText.Visibility = Visibility.Visible;
                }
                _notice = null;
            }
            foreach (var c in items)
            {
                if (c.Rpid > 0 && !_seenRpids.Add(c.Rpid)) continue;
                var ctrl = new CommentItemControl
                {
                    Item = c,
                    TargetOid = oidNum,
                    ReplyType = type
                };
                ctrl.ReplyRequested += target =>
                {
                    _replyRoot = c.Rpid;
                    _replyParent = target.Rpid;
                    ReplyTargetText.Text = $"正在回复 @{target.UserName}";
                    ReplyTargetBar.Visibility = Visibility.Visible;
                    ReplyBox.PlaceholderText = $"回复 @{target.UserName}…";
                    ReplyBox.Focus(FocusState.Programmatic);
                };
                ctrl.PictureClicked += (_, pic, allPics) =>
                {
                    var urls = allPics.Select(p => p.Url).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
                    if (urls.Count == 0) urls.Add(pic.Url);
                    var idx = Math.Max(0, urls.IndexOf(pic.Url));
                    ShowInlineImage(urls, idx, string.IsNullOrEmpty(c.UserName) ? "评论图片" : $"{c.UserName} 的图片");
                };
                ctrl.Deleted += deleted =>
                {
                    CommentsStack.Children.Remove(ctrl);
                    _seenRpids.Remove(deleted.Rpid);
                };
                CommentsStack.Children.Add(ctrl);
                if (ReferenceEquals(c, focused))
                {
                    ctrl.HighlightNotice();
                    DispatcherQueue.TryEnqueue(() => { if (gen == _commentGen && ctrl.IsLoaded) ctrl.StartBringIntoView(); });
                }
            }

            _page++;
            _hasMore = hasMore && items.Count > 0;
            BtnLoadMore.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;

            if (CommentsStack.Children.Count == 0)
            {
                CommentsStatusText.Text = "还没有评论，来说两句吧";
                CommentsStatusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (gen == _commentGen)
            {
                _loadingComments = false;
                LoadingRing.IsActive = false;
            }
        }
    }

    private void OnCommentsViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_loadingComments || !_hasMore) return;
        if (CommentsScroller.ScrollableHeight > 0 &&
            CommentsScroller.ScrollableHeight - CommentsScroller.VerticalOffset < Math.Max(260, CommentsScroller.ViewportHeight * 0.7))
        {
            _ = LoadCommentsAsync(reset: false);
        }
    }

    /// <summary>1:1 原版左下角原生评论图片查看区（不弹窗！）。</summary>
    public void ShowInlineImage(IReadOnlyList<string> urls, int index, string title)
    {
        if (urls.Count == 0) return;
        CloseInlineImage();

        _inlineGallery = new WinUiInlineImageGallery(showPopoutButton: true, showCloseButton: false);
        _inlineGallery.SetInline(false);
        _inlineGallery.CloseRequested += CloseInlineImage;
        InlineImageGallerySlot.Content = _inlineGallery;
        InlineImageTitle.Text = title;
        InlineImageHost.Visibility = Visibility.Visible;
        _ = _inlineGallery.OpenAsync(urls, index);

        DispatcherQueue.TryEnqueue(() =>
        {
            try { InlineImageHost.StartBringIntoView(); } catch { }
        });
    }

    private void CloseInlineImage()
    {
        if (_inlineGallery != null)
        {
            _inlineGallery.CloseRequested -= CloseInlineImage;
            _inlineGallery.Cancel();
            _inlineGallery = null;
        }
        InlineImageGallerySlot.Content = null;
        InlineImageHost.Visibility = Visibility.Collapsed;
    }

    public bool TryCloseInlineImage()
    {
        if (InlineImageHost.Visibility != Visibility.Visible) return false;
        CloseInlineImage();
        return true;
    }

    private void OnCloseInlineImageClick(object sender, RoutedEventArgs e) => CloseInlineImage();

    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && InlineImageHost.Visibility == Visibility.Visible)
        {
            CloseInlineImage();
            e.Handled = true;
        }
    }

    private void OnReloadDetailClick(object sender, RoutedEventArgs e) => _ = RefreshDetailAsync();
    private void OnRetryCommentsClick(object sender, RoutedEventArgs e) => _ = LoadCommentsAsync(reset: true);
    private void OnSortHotClick(object sender, RoutedEventArgs e) { _sortMode = 2; UpdateSortStyles(); _ = LoadCommentsAsync(true); }
    private void OnSortTimeClick(object sender, RoutedEventArgs e) { _sortMode = 0; UpdateSortStyles(); _ = LoadCommentsAsync(true); }
    private void OnLoadMoreClick(object sender, RoutedEventArgs e) => _ = LoadCommentsAsync(false);

    private void OnCancelReplyClick(object sender, RoutedEventArgs e)
    {
        _replyRoot = 0;
        _replyParent = 0;
        ReplyTargetBar.Visibility = Visibility.Collapsed;
        ReplyBox.PlaceholderText = "说点什么… (Ctrl+Enter 发送)";
    }

    private void OnEmoteClick(object sender, RoutedEventArgs e)
    {
        if (_emotePicker == null)
        {
            _emotePicker = new EmotePickerControl();
            _emotePicker.EmoteSelected += entry =>
            {
                var current = ReplyBox.Text ?? "";
                var start = Math.Clamp(ReplyBox.SelectionStart, 0, current.Length);
                var len = Math.Clamp(ReplyBox.SelectionLength, 0, current.Length - start);
                var next = current.Remove(start, len).Insert(start, entry.Text);
                if (ReplyBox.MaxLength > 0 && next.Length > ReplyBox.MaxLength) return;
                ReplyBox.Text = next;
                ReplyBox.SelectionStart = Math.Min(next.Length, start + entry.Text.Length);
                _emoteFlyout?.Hide();
                ReplyBox.Focus(FocusState.Programmatic);
            };
            _emoteFlyout = new Flyout { Content = _emotePicker };
        }
        _emoteFlyout!.ShowAt(BtnEmote);
        _ = _emotePicker.EnsureLoadedAsync();
    }

    private void OnReplyKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (ctrl || !shift)
            {
                e.Handled = true;
                _ = SendCommentAsync();
            }
        }
    }

    private void OnSendCommentClick(object sender, RoutedEventArgs e) => _ = SendCommentAsync();

    private async Task SendCommentAsync()
    {
        var txt = ReplyBox.Text.Trim();
        if (string.IsNullOrEmpty(txt)) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        var oidStr = !string.IsNullOrWhiteSpace(_item.CommentOid) ? _item.CommentOid : _item.Id;
        if (!long.TryParse(oidStr, out var oid)) { AppShell.ShowToast("无法识别评论区 ID"); return; }
        var type = _item.CommentType > 0 ? _item.CommentType : 17;

        BtnSend.IsEnabled = false;
        try
        {
            var res = await CoreSvc.Api.PostCommentDetailedAsync(oid, txt, _replyRoot, _replyParent, type);
            if (res.Ok)
            {
                ReplyBox.Text = "";
                _replyRoot = 0;
                _replyParent = 0;
                ReplyTargetBar.Visibility = Visibility.Collapsed;
                ReplyBox.PlaceholderText = "说点什么… (Ctrl+Enter 发送)";
                AppShell.ShowToast(string.IsNullOrWhiteSpace(res.SuccessToast) ? "评论已发送" : res.SuccessToast);
                await LoadCommentsAsync(reset: true);
            }
            else
            {
                if (res.NeedCaptcha && !string.IsNullOrEmpty(res.CaptchaUrl))
                    AppShell.OpenBrowser(res.CaptchaUrl, "评论人机验证");
                AppShell.ShowToast($"发送失败：{res.Err}");
            }
        }
        finally
        {
            BtnSend.IsEnabled = true;
        }
    }

    /// <summary>供自动化视觉审计展示包含小黄脸、收藏集大表情与左下原图展开区的完整动态详情。</summary>
    public void LoadAuditPreview(IReadOnlyList<CommentItem> sampleComments, string? samplePicUrl = null)
    {
        _initialized = true;
        _commentsReady = true;
        CommentsStack.Children.Clear();
        CommentHeader.Text = $"评论 ({sampleComments.Count})";
        foreach (var c in sampleComments)
        {
            var ctrl = new CommentItemControl { Item = c, TargetOid = 1, ReplyType = 17 };
            CommentsStack.Children.Add(ctrl);
        }
        if (!string.IsNullOrEmpty(samplePicUrl))
            ShowInlineImage(new[] { samplePicUrl }, 0, "评论原图预览");
    }
}
