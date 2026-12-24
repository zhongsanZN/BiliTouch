using System;
using System.Collections.Generic;
using System.Linq;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace BiliTouch.WinUI.Controls;

public sealed partial class CommentItemControl : UserControl
{
    private bool _isFocusHeaderMode;
    private bool _isDetailReplyMode;

    public long TargetOid { get; set; }
    public int ReplyType { get; set; } = 1;
    public bool IsFocusHeaderMode
    {
        get => _isFocusHeaderMode;
        set
        {
            if (_isFocusHeaderMode == value) return;
            _isFocusHeaderMode = value;
            if (Item != null) BindItem(Item);
        }
    }
    public bool IsDetailReplyMode
    {
        get => _isDetailReplyMode;
        set
        {
            if (_isDetailReplyMode == value) return;
            _isDetailReplyMode = value;
            if (Item != null) BindItem(Item);
        }
    }

    public event Action<CommentItem>? ReplyRequested;
    public event Action<CommentItem>? DetailRequested;
    public event Action<CommentItem>? ViewConversationRequested;
    public event Action<CommentItemControl, CommentPicture, IReadOnlyList<CommentPicture>>? PictureClicked;
    public event Action<double>? TimestampClicked;
    public event Action<CommentItem>? Deleted;

    public ContentControl InlinePictureSlotElement => InlinePictureSlot;
    public FrameworkElement PicturesWrapElement => PicturesWrap;

    public static readonly DependencyProperty ItemProperty =
        DependencyProperty.Register(nameof(Item), typeof(CommentItem), typeof(CommentItemControl),
            new PropertyMetadata(null, OnItemChanged));

    public CommentItem? Item
    {
        get => (CommentItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    private bool _expandedAll;
    private bool _repliesByHot;

    internal static void UpdateReplySortButtons(Button time, Button hot, bool byHot)
    {
        static void SetActive(Button button, bool selected)
        {
            button.Background = Application.Current.Resources[selected ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"] as Brush;
            button.Foreground = Application.Current.Resources[selected ? "BiliAccentTextStrongBrush" : "BiliTextSecondaryBrush"] as Brush;
            button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        }
        SetActive(time, !byHot);
        SetActive(hot, byHot);
    }

    private StackPanel CreateReplySortBar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button SortButton(string label, bool hot)
        {
            var button = new Button
            {
                Content = label, Padding = new Thickness(7, 3, 7, 3), FontSize = 12,
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0)
            };
            button.Click += (_, _) =>
            {
                if (Item == null || _repliesByHot == hot) return;
                _repliesByHot = hot;
                RenderReplies(Item);
            };
            bar.Children.Add(button);
            return button;
        }
        UpdateReplySortButtons(SortButton("按时间", false), SortButton("按热度", true), _repliesByHot);
        return bar;
    }

    internal void HighlightNotice()
    {
        RootBorder.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["BiliAccentSoftFillBrush"];
        RootBorder.CornerRadius = new CornerRadius(10);
        RootBorder.Padding = new Thickness(8,10,8,10);
    }

    public CommentItemControl()
    {
        InitializeComponent();
        DislikePath.Data = BiliIcons.ParseGeometry(BiliIcons.LikePath);
        ContentText.TimestampClicked += sec => TimestampClicked?.Invoke(sec);
        DataContextChanged += (_, args) =>
        {
            if (args.NewValue is CommentItem ci && !ReferenceEquals(Item, ci)) Item = ci;
        };
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CommentItemControl c) c.BindItem(e.NewValue as CommentItem);
    }

    public void SetInlinePictureExpanded(bool expanded)
    {
        PicturesWrap.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        InlinePictureSlot.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!expanded) InlinePictureSlot.Content = null;
    }

    public void Rebind() => BindItem(Item);

    private void BindItem(CommentItem? item)
    {
        _expandedAll = false;
        _repliesByHot = false;
        if (item == null) return;

        var avatarSize = IsFocusHeaderMode ? 40.0 : 28.0;
        AvatarCol.Width = new GridLength(avatarSize);
        AvatarBox.Width = avatarSize;
        AvatarBox.Height = avatarSize;
        AvatarBox.CornerRadius = new CornerRadius(avatarSize * 0.5);
        RootBorder.BorderThickness = IsFocusHeaderMode ? new Thickness(0) : new Thickness(0, 0, 0, 1);

        UserNameText.Text = item.UserName;
        WinUiImageCache.SetDecodeWidth(AvatarImg, IsFocusHeaderMode ? 120 : 96);
        WinUiImageCache.SetUrl(AvatarImg, item.UserFace);

        PinnedBadge.Visibility = item.IsPinned ? Visibility.Visible : Visibility.Collapsed;
        UpBadge.Visibility = item.IsUp ? Visibility.Visible : Visibility.Collapsed;
        UpLikedBadge.Visibility = item.IsUpLiked ? Visibility.Visible : Visibility.Collapsed;
        LevelBadge.Visibility = item.HasLevel ? Visibility.Visible : Visibility.Collapsed;
        LevelText.Text = item.LevelText;

        TimeText.Text = item.RcTime;
        LocationText.Text = item.Location;
        LocationText.Visibility = item.HasLocation ? Visibility.Visible : Visibility.Collapsed;
        BtnViewConversation.Visibility = (IsDetailReplyMode && item.IsReplyToSomeone)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 1:1 渲染富文本正文（@提及 + 小黄脸 + 收藏集大表情 + 动态 GIF 表情 + 视频评论时间锚点空降）
        ContentText.TextForeground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        ContentText.EnableTimestamps = ReplyType == 1;
        ContentText.RenderComment(item);

        // WrapPanel 多图缩略图（按原始比例高 140px，自动换行不截断；点击走原生展开方案！）
        PicturesWrap.Children.Clear();
        SetInlinePictureExpanded(false);
        if (item.Pictures.Count > 0)
        {
            PicturesHost.Visibility = Visibility.Visible;
            var allPics = item.Pictures.ToList();
            var urls = allPics.Select(p => p.Url).ToList();
            for (var i = 0; i < allPics.Count; i++)
            {
                var idx = i;
                var pic = allPics[i];
                var thumbW = pic.ThumbWidth > 32 ? Math.Clamp(pic.ThumbWidth * 0.88, 64, 220) : 120;
                var img = new Image { Stretch = Stretch.UniformToFill };
                WinUiImageCache.SetDecodeWidth(img, 320);
                WinUiImageCache.SetUrl(img, pic.Url);
                var b = new Border
                {
                    Width = thumbW,
                    Height = 140,
                    CornerRadius = new CornerRadius(6),
                    Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                    Child = img
                };
                ToolTipService.SetToolTip(b, "点击展开原图");
                b.Tapped += (_, e) =>
                {
                    e.Handled = true;
                    if (PictureClicked != null)
                        PictureClicked.Invoke(this, pic, allPics);
                    else
                        AppShell.OpenImagePreview(urls, idx);
                };
                PicturesWrap.Children.Add(b);
            }
        }
        else
        {
            PicturesHost.Visibility = Visibility.Collapsed;
        }

        RefreshActionUi(item);
        if (IsFocusHeaderMode || IsDetailReplyMode)
            RepliesBox.Visibility = Visibility.Collapsed;
        else
            RenderReplies(item);
    }

    private void RefreshActionUi(CommentItem item)
    {
        LikeCountText.Text = item.LikeText;
        var accent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var tertiary = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;

        LikeIcon.IsActive = item.IsLiked;
        LikeIcon.Fill = item.IsLiked ? accent : tertiary;
        LikeIcon.Refresh();
        LikeCountText.Foreground = item.IsLiked ? accent : tertiary;

        DislikePath.Fill = item.IsDisliked ? accent : tertiary;
    }

    private void RenderReplies(CommentItem item)
    {
        RepliesStack.Children.Clear();
        var list = _expandedAll ? item.Replies : (item.PreviewReplies.Count > 0 ? item.PreviewReplies : item.Replies);
        if (list.Count == 0 && item.ReplyCount == 0)
        {
            RepliesBox.Visibility = Visibility.Collapsed;
            return;
        }

        RepliesBox.Visibility = Visibility.Visible;
        var secondary = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var tertiary = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;
        var accent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        if (_expandedAll) RepliesStack.Children.Add(CreateReplySortBar());
        foreach (var rep in _expandedAll ? item.OrderedDetailReplies(_repliesByHot) : list.Take(3))
        {
            var sub = rep;
            var ct = new WinUiCommentText
            {
                TextFontSize = 13,
                TextLineHeight = 20,
                TextForeground = secondary,
                IsSelectable = false,
                EnableTimestamps = ReplyType == 1
            };
            ct.TimestampClicked += sec => TimestampClicked?.Invoke(sec);
            // 使用真实粉色 UP 图标徽章渲染楼中楼预览（绝不显示纯文本 [UP]）
            ct.RenderPreviewReply(sub, tertiary);

            // 每条预览回复右侧直接展示真实点赞数与可点赞拇指（不点进评论详情也能一眼看到热评点赞并直接点赞）
            var likePath = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = BiliIcons.ParseGeometry(BiliIcons.LikePath),
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = sub.IsLiked ? accent : tertiary
            };
            var likeTxt = new TextBlock
            {
                Text = sub.LikeCount > 0 ? VideoItem.FormatCount(sub.LikeCount) : "0",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = sub.IsLiked ? accent : tertiary
            };
            var likeStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center
            };
            likeStack.Children.Add(likePath);
            likeStack.Children.Add(likeTxt);

            var subLikeBtn = new Button
            {
                Style = Application.Current.Resources["BiliBareIconButtonStyle"] as Style,
                Width = double.NaN,
                MinWidth = 0,
                Height = 22,
                Padding = new Thickness(4, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = likeStack
            };
            ToolTipService.SetToolTip(subLikeBtn, "点赞这条回复");
            subLikeBtn.Tapped += (_, e) => e.Handled = true;
            subLikeBtn.Click += async (_, _) =>
            {
                if (TargetOid <= 0 || sub.LikeBusy) return;
                if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
                sub.LikeBusy = true;
                var next = !sub.IsLiked;
                try
                {
                    var res = await CoreSvc.Api.CommentLikeAsync(TargetOid, sub.Rpid, next, ReplyType);
                    if (res.ok)
                    {
                        sub.IsLiked = next;
                        if (next)
                        {
                            sub.IsDisliked = false;
                            ActionReaction.Show(subLikeBtn, BrandCue.Like);
                        }
                        sub.LikeCount = Math.Max(0, sub.LikeCount + (next ? 1 : -1));
                        var curAccent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
                        var curTertiary = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;
                        likePath.Fill = sub.IsLiked ? curAccent : curTertiary;
                        likeTxt.Foreground = sub.IsLiked ? curAccent : curTertiary;
                        likeTxt.Text = sub.LikeCount > 0 ? VideoItem.FormatCount(sub.LikeCount) : "0";
                    }
                    else
                    {
                        AppShell.ShowToast($"点赞失败：{res.err}");
                    }
                }
                catch (Exception ex) { CoreHost.ReportError(ex); }
                finally { sub.LikeBusy = false; }
            };

            var lineGrid = new Grid { ColumnSpacing = 8 };
            lineGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lineGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(ct, 0);
            Grid.SetColumn(subLikeBtn, 1);
            lineGrid.Children.Add(ct);
            lineGrid.Children.Add(subLikeBtn);

            if (_expandedAll)
            {
                var row = new StackPanel { Spacing = 2 };
                row.Children.Add(lineGrid);
                var replyBtn = new Button
                {
                    Content = "回复",
                    FontSize = 11,
                    Padding = new Thickness(6, 2, 6, 2),
                    MinHeight = 24,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                };
                replyBtn.Tapped += (_, e) => e.Handled = true;
                replyBtn.Click += (_, _) => ReplyRequested?.Invoke(sub);
                row.Children.Add(replyBtn);
                RepliesStack.Children.Add(row);
            }
            else
            {
                RepliesStack.Children.Add(lineGrid);
            }
        }

        if (_expandedAll && item.HasMoreReplies)
        {
            ExpandRepliesText.Text = item.IsLoadingReplies ? "正在加载回复…" : item.ReplyMoreText;
            ExpandRepliesText.Visibility = Visibility.Visible;
        }
        else if (!_expandedAll && (item.HasUnshownPreviewReplies || item.ReplyCount > list.Count))
        {
            ExpandRepliesText.Text = !string.IsNullOrEmpty(item.ReplyBoxText)
                ? item.ReplyBoxText
                : $"共 {item.ReplyCount} 条回复，点击查看详情 ›";
            ExpandRepliesText.Visibility = Visibility.Visible;
        }
        else if (!_expandedAll && DetailRequested != null && list.Count > 0)
        {
            ExpandRepliesText.Text = $"查看共 {Math.Max(item.ReplyCount, list.Count)} 条回复详情 ›";
            ExpandRepliesText.Visibility = Visibility.Visible;
        }
        else
        {
            ExpandRepliesText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnUserClick(object sender, RoutedEventArgs e)
    {
        if (BiliTouch.WinUI.Helpers.Touch.WinUiHorizontalSwipe.ShouldSuppressTap) return;
        if (Item != null && Item.Mid > 0) AppShell.OpenUserSpace(Item.Mid, Item.UserName);
    }

    private void OnUserTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (BiliTouch.WinUI.Helpers.Touch.WinUiHorizontalSwipe.ShouldSuppressTap) return;
        if (Item != null && Item.Mid > 0) AppShell.OpenUserSpace(Item.Mid, Item.UserName);
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        var item = Item;
        if (item == null || TargetOid <= 0 || item.LikeBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        item.LikeBusy = true;
        var next = !item.IsLiked;
        try
        {
            var res = await CoreSvc.Api.CommentLikeAsync(TargetOid, item.Rpid, next, ReplyType);
            if (res.ok)
            {
                item.IsLiked = next;
                if (next)
                {
                    item.IsDisliked = false;
                    if (ReferenceEquals(Item, item)) ActionReaction.Show(LikeBtn, BrandCue.Like);
                }
                item.LikeCount = Math.Max(0, item.LikeCount + (next ? 1 : -1));
                if (ReferenceEquals(Item, item)) RefreshActionUi(item);
            }
            else
            {
                AppShell.ShowToast($"点赞失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally
        {
            item.LikeBusy = false;
        }
    }

    private async void OnDislikeClick(object sender, RoutedEventArgs e)
    {
        var item = Item;
        if (item == null || TargetOid <= 0 || item.LikeBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        item.LikeBusy = true;
        var next = !item.IsDisliked;
        try
        {
            var res = await CoreSvc.Api.CommentDislikeAsync(TargetOid, item.Rpid, next, ReplyType);
            if (res.ok)
            {
                item.IsDisliked = next;
                if (next && ReferenceEquals(Item, item)) ActionReaction.Show(DislikeBtn, BrandCue.Dislike);
                if (next && item.IsLiked)
                {
                    item.IsLiked = false;
                    item.LikeCount = Math.Max(0, item.LikeCount - 1);
                }
                if (ReferenceEquals(Item, item)) RefreshActionUi(item);
            }
            else
            {
                AppShell.ShowToast($"操作失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally
        {
            item.LikeBusy = false;
        }
    }

    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if (Item != null) ReplyRequested?.Invoke(Item);
    }

    private void OnViewConversationClick(object sender, RoutedEventArgs e)
    {
        if (Item != null) ViewConversationRequested?.Invoke(Item);
    }

    private async void OnRepliesBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        if (WinUiCommentText.ShouldSuppressParentTap || BiliTouch.WinUI.Helpers.Touch.WinUiHorizontalSwipe.ShouldSuppressTap)
            return;
        var item = Item;
        if (item == null) return;

        // 播放器评论区订阅了 DetailRequested → 1:1 进入楼中楼评论详情页
        if (DetailRequested != null)
        {
            e.Handled = true;
            DetailRequested.Invoke(item);
            return;
        }

        if (TargetOid <= 0 || item.IsLoadingReplies) return;
        if (_expandedAll && (!item.HasMoreReplies || !ReferenceEquals(e.OriginalSource, ExpandRepliesText))) return;
        e.Handled = true;
        if (!item.HasMoreReplies)
        {
            _expandedAll = true;
            RenderReplies(item);
            return;
        }
        ExpandRepliesText.Text = "正在加载回复…";
        ExpandRepliesText.Visibility = Visibility.Visible;
        var account = CoreSvc.Session.CaptureAccount();
        var oid = TargetOid;
        var type = ReplyType;
        item.IsLoadingReplies = true;
        var failed = false;
        try
        {
            var res = await CoreSvc.Api.GetReplyRepliesAsync(oid, item.Rpid, item.RepliesNextPage, 20, type);
            if (!ReferenceEquals(Item, item) || oid != TargetOid || type != ReplyType || !account.IsCurrent) return;
            if (!res.ok) { failed = true; return; }
            var seen = new HashSet<long>(item.Replies.Select(r => r.Rpid));
            foreach (var r in res.items)
                if (r.Rpid > 0 && seen.Add(r.Rpid)) item.Replies.Add(r);
            item.RepliesNextPage++;
            if (res.items.Count == 0) item.ReplyCount = item.Replies.Count;
            item.SyncPreviewReplies();
            _expandedAll = true;
        }
        catch (Exception ex) { failed = true; CoreHost.ReportError(ex); }
        finally
        {
            item.IsLoadingReplies = false;
            if (ReferenceEquals(Item, item) && oid == TargetOid && type == ReplyType)
            {
                RenderReplies(item);
                if (failed)
                {
                    ExpandRepliesText.Text = "加载失败，点击重试";
                    ExpandRepliesText.Visibility = Visibility.Visible;
                }
            }
        }
    }

    private void OnCommentRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var item = Item;
        if (item == null || string.IsNullOrEmpty(item.Content)) return;
        e.Handled = true;
        var menu = new MenuFlyout();
        var miCopy = new MenuFlyoutItem { Text = "复制评论文字", Icon = new FontIcon { Glyph = "\uE8C8" } };
        miCopy.Click += (_, _) =>
        {
            var dp = new DataPackage();
            dp.SetText(item.Content);
            Clipboard.SetContent(dp);
            AppShell.ShowToast("已复制评论内容");
        };
        menu.Items.Add(miCopy);
        if (item.Mid > 0)
        {
            var miSpace = new MenuFlyoutItem { Text = $"进入 {item.UserName} 的主页", Icon = new FontIcon { Glyph = "\uE77B" } };
            miSpace.Click += (_, _) => AppShell.OpenUserSpace(item.Mid, item.UserName);
            menu.Items.Add(miSpace);
        }
        if (CoreSvc.Session.HasLogin
            && TargetOid > 0
            && item.Rpid > 0
            && long.TryParse(CoreSvc.Session.Current.DedeUserID, out var myMid)
            && myMid > 0
            && myMid == item.Mid)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var miDel = new MenuFlyoutItem { Text = "删除评论", Icon = new FontIcon { Glyph = "\uE74D" } };
            miDel.Click += async (_, _) =>
            {
                try
                {
                    if (XamlRoot != null)
                    {
                        var dlg = new ContentDialog
                        {
                            XamlRoot = XamlRoot,
                            Title = "删除评论",
                            Content = "确定要删除这条评论吗？删除后将无法恢复。",
                            PrimaryButtonText = "删除",
                            CloseButtonText = "取消",
                            DefaultButton = ContentDialogButton.Close
                        };
                        if (await WinUiDialogService.ShowAsync(dlg, XamlRoot) != ContentDialogResult.Primary) return;
                    }
                    var res = await CoreSvc.Api.DeleteCommentAsync(TargetOid, item.Rpid, ReplyType);
                    if (res.ok)
                    {
                        AppShell.ShowToast("评论已删除");
                        Deleted?.Invoke(item);
                    }
                    else
                    {
                        AppShell.ShowToast($"删除失败：{res.err}");
                    }
                }
                catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"删除失败：{ex.Message}"); }
            };
            menu.Items.Add(miDel);
        }
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }
}
