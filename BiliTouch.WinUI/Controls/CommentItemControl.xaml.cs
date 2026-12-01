using System;
using System.Collections.Generic;
using System.Linq;
using BiliTouch.Models;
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
    public long TargetOid { get; set; }
    public int ReplyType { get; set; } = 1;
    public bool IsFocusHeaderMode { get; set; }
    public bool IsDetailReplyMode { get; set; }

    public event Action<CommentItem>? ReplyRequested;
    public event Action<CommentItem>? DetailRequested;
    public event Action<CommentItem>? ViewConversationRequested;
    public event Action<CommentItemControl, CommentPicture, IReadOnlyList<CommentPicture>>? PictureClicked;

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

    public CommentItemControl()
    {
        InitializeComponent();
        DislikePath.Data = BiliIcons.ParseGeometry(BiliIcons.LikePath);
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
        LevelBadge.Visibility = item.HasLevel ? Visibility.Visible : Visibility.Collapsed;
        LevelText.Text = item.LevelText;

        TimeText.Text = item.RcTime;
        LocationText.Text = item.Location;
        LocationText.Visibility = item.HasLocation ? Visibility.Visible : Visibility.Collapsed;
        BtnViewConversation.Visibility = (IsDetailReplyMode && item.IsReplyToSomeone)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 1:1 渲染富文本正文（@提及 + 小黄脸 + 收藏集大表情 + 动态 GIF 表情）
        ContentText.TextForeground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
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
        foreach (var rep in list.Take(_expandedAll ? 40 : 3))
        {
            var sub = rep;
            var ct = new WinUiCommentText
            {
                TextFontSize = 13,
                TextLineHeight = 20,
                TextForeground = secondary,
                IsSelectable = false
            };
            ct.RenderComment(sub, sub.ReplyPrefix, tertiary);
            if (_expandedAll)
            {
                var row = new StackPanel { Spacing = 2 };
                row.Children.Add(ct);
                var replyBtn = new Button
                {
                    Content = "回复",
                    FontSize = 11,
                    Padding = new Thickness(6, 2, 6, 2),
                    MinHeight = 24,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                };
                replyBtn.Click += (_, _) => ReplyRequested?.Invoke(sub);
                row.Children.Add(replyBtn);
                RepliesStack.Children.Add(row);
            }
            else
            {
                RepliesStack.Children.Add(ct);
            }
        }

        if (!_expandedAll && (item.HasUnshownPreviewReplies || item.ReplyCount > list.Count))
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

    private void OnUserTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item != null && Item.Mid > 0) AppShell.OpenUserSpace(Item.Mid, Item.UserName);
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        var item = Item;
        if (item == null || TargetOid <= 0 || item.LikeBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        item.LikeBusy = true;
        var next = !item.IsLiked;
        var res = await CoreSvc.Api.CommentLikeAsync(TargetOid, item.Rpid, next, ReplyType);
        item.LikeBusy = false;
        if (res.ok)
        {
            item.IsLiked = next;
            if (next) item.IsDisliked = false;
            item.LikeCount = Math.Max(0, item.LikeCount + (next ? 1 : -1));
            RefreshActionUi(item);
        }
        else
        {
            AppShell.ShowToast($"点赞失败：{res.err}");
        }
    }

    private async void OnDislikeClick(object sender, RoutedEventArgs e)
    {
        var item = Item;
        if (item == null || TargetOid <= 0 || item.LikeBusy) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        item.LikeBusy = true;
        var next = !item.IsDisliked;
        var res = await CoreSvc.Api.CommentDislikeAsync(TargetOid, item.Rpid, next, ReplyType);
        item.LikeBusy = false;
        if (res.ok)
        {
            item.IsDisliked = next;
            if (next && item.IsLiked)
            {
                item.IsLiked = false;
                item.LikeCount = Math.Max(0, item.LikeCount - 1);
            }
            RefreshActionUi(item);
        }
        else
        {
            AppShell.ShowToast($"操作失败：{res.err}");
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
        var item = Item;
        if (item == null) return;

        // 播放器评论区订阅了 DetailRequested → 1:1 进入楼中楼评论详情页
        if (DetailRequested != null)
        {
            e.Handled = true;
            DetailRequested.Invoke(item);
            return;
        }

        if (_expandedAll || TargetOid <= 0) return;
        e.Handled = true;
        ExpandRepliesText.Text = "正在加载全部回复…";
        ExpandRepliesText.Visibility = Visibility.Visible;

        var res = await CoreSvc.Api.GetReplyRepliesAsync(TargetOid, item.Rpid, 1, 20, ReplyType);
        if (res.ok && res.items.Count > 0)
        {
            item.Replies.Clear();
            foreach (var r in res.items) item.Replies.Add(r);
        }
        _expandedAll = true;
        RenderReplies(item);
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
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((FrameworkElement)sender));
    }
}
