using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class DynamicCardControl : UserControl
{
    public static readonly DependencyProperty ItemProperty =
        DependencyProperty.Register(nameof(Item), typeof(DynamicItem), typeof(DynamicCardControl),
            new PropertyMetadata(null, OnItemChanged));

    public DynamicItem? Item
    {
        get => (DynamicItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public bool IsDetail { get; set; }
    public event Action? CommentRequested;
    public event Action<IReadOnlyList<string>, int, string>? ImageRequested;

    public DynamicCardControl()
    {
        InitializeComponent();
        ShareIconPath.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), BiliIcons.SharePath);
        BodyText.DynamicNodeActivated += OnRichNodeActivated;
        ForwardBodyText.DynamicNodeActivated += OnRichNodeActivated;
        DataContextChanged += (_, args) =>
        {
            if (args.NewValue is DynamicItem d && !ReferenceEquals(Item, d)) Item = d;
        };
    }

    public void RefreshFromItem() => BindItem(Item);

    private static void OnRichNodeActivated(DynamicRichNode node)
    {
        if (node.IsMention && long.TryParse(node.Rid, out var mid) && mid > 0)
            AppShell.OpenUserSpace(mid, node.Text.TrimStart('@'));
        else if (node.IsTopic && !string.IsNullOrWhiteSpace(node.Text))
            AppShell.OpenSearch(node.Text.Trim('#'));
        else if (node.IsLink && !string.IsNullOrWhiteSpace(node.JumpUrl))
            AppShell.OpenBrowser(node.JumpUrl, node.Text);
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DynamicCardControl c) c.BindItem(e.NewValue as DynamicItem);
    }

    private void BindItem(DynamicItem? item)
    {
        if (item == null) return;

        AuthorNameText.Text = item.AuthorName;
        TimeText.Text = item.PubTimeText;
        ActionText.Text = item.PubAction;
        WinUiImageCache.SetDecodeWidth(AvatarImg, 120);
        WinUiImageCache.SetUrl(AvatarImg, item.AuthorFace);

        ContentTitleText.Text = item.ContentTitle;
        ContentTitleText.Visibility = item.HasContentTitle ? Visibility.Visible : Visibility.Collapsed;

        var body = string.IsNullOrWhiteSpace(item.Text)
            ? string.Concat(item.RichNodes.Select(n => n.Text))
            : item.Text;
        BodyText.TextForeground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        BodyText.IsSelectable = IsDetail;
        BodyText.RenderDynamic(item.RichNodes, body);
        BodyText.Visibility = (!string.IsNullOrWhiteSpace(body) || item.RichNodes.Count > 0) ? Visibility.Visible : Visibility.Collapsed;

        // 视频附带卡
        if (item.Video != null)
        {
            VideoCardPanel.Visibility = Visibility.Visible;
            VideoTitleText.Text = item.Video.Title;
            VideoStatText.Text = item.StatText;
            VideoDurText.Text = item.DurationText;
            VideoDurBadge.Visibility = item.HasDuration ? Visibility.Visible : Visibility.Collapsed;
            WinUiImageCache.SetDecodeWidth(VideoCoverImg, 480);
            WinUiImageCache.SetUrl(VideoCoverImg, item.Video.Cover);
        }
        else
        {
            VideoCardPanel.Visibility = Visibility.Collapsed;
        }

        // 九宫格图片（单图按原图纵横比保真，多图整齐九宫格）
        PicturesPanel.Children.Clear();
        PicturesPanel.RowDefinitions.Clear();
        PicturesPanel.ColumnDefinitions.Clear();
        if (item.Pictures.Count > 0)
        {
            PicturesPanel.Visibility = Visibility.Visible;
            var urls = item.Pictures.Select(p => p.Url).ToList();
            var cols = item.Pictures.Count == 1 ? 1 : (item.Pictures.Count is 2 or 4 ? 2 : 3);
            var rows = (int)Math.Ceiling(Math.Min(9, item.Pictures.Count) / (double)cols);
            for (var c = 0; c < cols; c++)
                PicturesPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = cols == 1 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < rows; r++)
                PicturesPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            PicturesPanel.ColumnSpacing = 6;
            PicturesPanel.RowSpacing = 6;
            PicturesPanel.MaxWidth = cols == 1 ? 460 : (cols == 2 ? 420 : 540);
            PicturesPanel.HorizontalAlignment = HorizontalAlignment.Left;

            for (var i = 0; i < Math.Min(9, item.Pictures.Count); i++)
            {
                var idx = i;
                var pic = item.Pictures[i];
                var img = new Image { Stretch = cols == 1 ? Stretch.Uniform : Stretch.UniformToFill };
                WinUiImageCache.SetDecodeWidth(img, cols == 1 ? 560 : 320);
                WinUiImageCache.SetUrl(img, pic.Url);

                Border cell;
                if (cols == 1)
                {
                    var w = pic.Width > 0 && pic.Height > 0
                        ? Math.Clamp(280.0 * pic.Width / pic.Height, 160, 440)
                        : 360.0;
                    var h = pic.Width > 0 && pic.Height > 0
                        ? Math.Clamp(w * pic.Height / pic.Width, 160, 320)
                        : 240.0;
                    img.Stretch = Stretch.UniformToFill;
                    cell = new Border
                    {
                        CornerRadius = new CornerRadius(10),
                        Width = w,
                        Height = h,
                        Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                        Child = img
                    };
                }
                else
                {
                    cell = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        Height = cols == 2 ? 176 : 148,
                        Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                        Child = img
                    };
                }

                cell.Tapped += (_, e) =>
                {
                    e.Handled = true;
                    if (ImageRequested != null)
                        ImageRequested.Invoke(urls, idx, item.AuthorName);
                    else
                        AppShell.OpenImagePreview(urls, idx);
                };
                Grid.SetRow(cell, i / cols);
                Grid.SetColumn(cell, i % cols);
                PicturesPanel.Children.Add(cell);
            }
        }
        else
        {
            PicturesPanel.Visibility = Visibility.Collapsed;
        }

        // 专栏
        if (item.Kind == DynamicKind.Article || !string.IsNullOrWhiteSpace(item.ArticleId) || !string.IsNullOrWhiteSpace(item.OpusId))
        {
            ArticlePanel.Visibility = Visibility.Visible;
            ArticleTitleText.Text = !string.IsNullOrWhiteSpace(item.ArticleTitle) ? item.ArticleTitle : item.ContentTitle;
            if (!string.IsNullOrWhiteSpace(item.ArticleCover))
            {
                ArticleCoverWrap.Visibility = Visibility.Visible;
                WinUiImageCache.SetDecodeWidth(ArticleCoverImg, 520);
                WinUiImageCache.SetUrl(ArticleCoverImg, item.ArticleCover);
            }
            else ArticleCoverWrap.Visibility = Visibility.Collapsed;
        }
        else
        {
            ArticlePanel.Visibility = Visibility.Collapsed;
        }

        // 直播
        if (item.Kind == DynamicKind.Live && item.LiveRoomId > 0)
        {
            LivePanel.Visibility = Visibility.Visible;
            LiveTitleText.Text = string.IsNullOrWhiteSpace(item.ContentTitle) ? $"进入 {item.AuthorName} 的直播间" : item.ContentTitle;
        }
        else
        {
            LivePanel.Visibility = Visibility.Collapsed;
        }

        // 转发原动态
        if (item.IsForward && (item.Original != null || item.OriginalDeleted))
        {
            ForwardPanel.Visibility = Visibility.Visible;
            if (item.Original == null)
            {
                ForwardAuthorText.Text = "原动态已删除";
                ForwardBodyText.RenderDynamic(null, "");
                ForwardVideoPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                ForwardAuthorText.Text = "@" + item.Original.AuthorName;
                ForwardBodyText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
                ForwardBodyText.RenderDynamic(item.Original.RichNodes, item.Original.Text);
                if (item.Original.Video != null)
                {
                    ForwardVideoPanel.Visibility = Visibility.Visible;
                    ForwardVideoTitle.Text = item.Original.Video.Title;
                    WinUiImageCache.SetDecodeWidth(ForwardVideoCover, 320);
                    WinUiImageCache.SetUrl(ForwardVideoCover, item.Original.Video.Cover);
                }
                else ForwardVideoPanel.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            ForwardPanel.Visibility = Visibility.Collapsed;
        }

        RefreshActionCounts(item);
    }

    private void RefreshActionCounts(DynamicItem item)
    {
        LikeCountText.Text = item.LikeCount > 0 ? VideoItem.FormatCount(item.LikeCount) : "赞";
        CommentCountText.Text = item.CommentCount > 0 ? VideoItem.FormatCount(item.CommentCount) : "评论";
        ForwardCountText.Text = item.ForwardCount > 0 ? VideoItem.FormatCount(item.ForwardCount) : "分享";

        var activeBrush = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var normalBrush = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var b = item.IsLiked ? activeBrush : normalBrush;
        LikeIcon.IsActive = item.IsLiked;
        LikeIcon.Fill = b;
        LikeIcon.Refresh();
        LikeCountText.Foreground = b;
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        CardRoot.BorderBrush = Application.Current.Resources["BiliControlFillHoverBrush"] as Brush;
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        CardRoot.BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush;
        CardRoot.Scale = Vector3.One;
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsDetail && e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen)
        {
            CardRoot.CenterPoint = new Vector3((float)(CardRoot.ActualWidth * 0.5), (float)(CardRoot.ActualHeight * 0.5), 0);
            CardRoot.Scale = new Vector3(0.986f, 0.986f, 1f);
        }
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        CardRoot.Scale = Vector3.One;
    }

    private void OnCardHolding(object sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState == HoldingState.Started)
        {
            e.Handled = true;
            CardRoot.Scale = Vector3.One;
            ShowContextMenu(CardRoot, e.GetPosition(CardRoot));
        }
    }

    private void OnCardRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ShowContextMenu(CardRoot, e.GetPosition(CardRoot));
    }

    private void OnMoreMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe) ShowContextMenu(fe, null);
    }

    private void ShowContextMenu(FrameworkElement anchor, Point? pos)
    {
        var item = Item;
        if (item == null) return;
        var menu = new MenuFlyout();

        var miDetail = new MenuFlyoutItem { Text = "查看动态详情", Icon = new FontIcon { Glyph = "\uE8A7" } };
        miDetail.Click += (_, _) => AppShell.OpenDynamicDetail(item);
        menu.Items.Add(miDetail);

        if (item.Video != null)
        {
            var miPlay = new MenuFlyoutItem { Text = "播放附带视频", Icon = new FontIcon { Glyph = "\uE768" } };
            miPlay.Click += (_, _) => AppShell.OpenVideo(item.Video);
            menu.Items.Add(miPlay);
        }

        if (item.AuthorMid > 0)
        {
            var miSpace = new MenuFlyoutItem { Text = $"进入 {item.AuthorName} 的主页", Icon = new FontIcon { Glyph = "\uE77B" } };
            miSpace.Click += (_, _) => AppShell.OpenUserSpace(item.AuthorMid, item.AuthorName);
            menu.Items.Add(miSpace);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var miCopy = new MenuFlyoutItem { Text = "复制动态链接", Icon = new FontIcon { Glyph = "\uE8C8" } };
        miCopy.Click += OnCopyLinkClick;
        menu.Items.Add(miCopy);

        if (pos.HasValue) menu.ShowAt(anchor, pos.Value);
        else menu.ShowAt(anchor);
    }

    private void OnAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item != null && Item.AuthorMid > 0) AppShell.OpenUserSpace(Item.AuthorMid, Item.AuthorName);
    }

    private void OnBodyTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsDetail) return;
        if (Item != null) AppShell.OpenDynamicDetail(Item);
    }

    private void OnOpenDetailClick(object sender, RoutedEventArgs e)
    {
        if (IsDetail)
        {
            CommentRequested?.Invoke();
            return;
        }
        if (Item != null) AppShell.OpenDynamicDetail(Item);
    }

    private void OnVideoTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item?.Video != null)
        {
            if (VideoCoverImg.Parent is FrameworkElement covHost)
            {
                BiliTouch.WinUI.Helpers.WinUiSeamlessTransition.Capture(
                    covHost, Item.Video.Bvid, Item.Video.Cover, VideoCoverImg.Source, cornerRadius: 8.0,
                    videoWidth: Item.Video.VideoWidth, videoHeight: Item.Video.VideoHeight);
            }
            AppShell.OpenVideo(Item.Video);
        }
    }

    private void OnArticleTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item == null) return;
        var id = !string.IsNullOrWhiteSpace(Item.OpusId) ? Item.OpusId : Item.ArticleId;
        if (!string.IsNullOrWhiteSpace(id)) AppShell.OpenArticle(id, Item.ArticleTitle);
    }

    private void OnLiveTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item != null && Item.LiveRoomId > 0) AppShell.OpenLiveRoom(Item.LiveRoomId, Item.ContentTitle);
    }

    private void OnForwardAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item?.Original != null && Item.Original.AuthorMid > 0)
            AppShell.OpenUserSpace(Item.Original.AuthorMid, Item.Original.AuthorName);
    }

    private void OnForwardVideoTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item?.Original?.Video != null)
        {
            if (ForwardVideoCover.Parent is FrameworkElement covHost)
            {
                BiliTouch.WinUI.Helpers.WinUiSeamlessTransition.Capture(
                    covHost, Item.Original.Video.Bvid, Item.Original.Video.Cover, ForwardVideoCover.Source, cornerRadius: 6.0,
                    videoWidth: Item.Original.Video.VideoWidth, videoHeight: Item.Original.Video.VideoHeight);
            }
            AppShell.OpenVideo(Item.Original.Video);
        }
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        var item = Item;
        if (item == null || !item.CanLike || item.IsLiking) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }

        item.IsLiking = true;
        var next = !item.IsLiked;
        try
        {
            var res = await CoreSvc.Api.LikeDynamicAsync(item.Id, next);
            if (res.ok)
            {
                item.IsLiked = next;
                if (next) WinUiThemeAudio.PlayLike();
                item.LikeCount = Math.Max(0, item.LikeCount + (next ? 1 : -1));
                if (ReferenceEquals(Item, item)) RefreshActionCounts(item);
            }
            else
            {
                AppShell.ShowToast($"点赞失败：{res.err}");
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally
        {
            item.IsLiking = false;
        }
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        if (Item == null) return;
        var url = !string.IsNullOrWhiteSpace(Item.DetailUrl) ? Item.DetailUrl : $"https://t.bilibili.com/{Item.Id}";
        var dp = new DataPackage();
        dp.SetText(url);
        Clipboard.SetContent(dp);
        AppShell.ShowToast("已复制动态链接");
    }
}
