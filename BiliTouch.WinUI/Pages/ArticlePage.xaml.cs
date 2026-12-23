using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Pages;

public sealed partial class ArticlePage : Page
{
    private readonly string _id;
    private ArticleDetail? _detail;
    private bool _loadedOnce;

    private readonly HashSet<long> _seenRpids = new();
    private int _commentPage = 1;
    private int _commentSort = 2; // 2=热门, 0=最新
    private bool _commentsHasMore = true;
    private bool _loadingComments;
    private int _commentGen;
    private long _replyRoot;
    private long _replyParent;

    public ArticlePage(string id, string? initialTitle = null)
    {
        InitializeComponent();
        ActionReaction.AttachTyping(ReplyBox, TypingSlot);
        _id = id;
        TitleText.Text = initialTitle ?? "正在加载专栏…";
        Loaded += (_, _) =>
        {
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadAsync();
        };
    }

    private void UpdateActionButtons()
    {
        if (_detail == null) return;
        var likeCount = _detail.LikeCount > 0 ? $" {VideoItem.FormatCount(_detail.LikeCount)}" : "";
        var favCount = _detail.FavoriteCount > 0 ? $" {VideoItem.FormatCount(_detail.FavoriteCount)}" : "";
        BtnLike.Content = (_detail.IsLiked ? "已点赞" : "点赞") + likeCount;
        BtnLike.Style = Application.Current.Resources[_detail.IsLiked ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style;
        BtnFav.Visibility = _detail.CanFavorite ? Visibility.Visible : Visibility.Collapsed;
        BtnFav.Content = (_detail.IsFavorited ? "已收藏" : "收藏") + favCount;
        BtnFav.Style = Application.Current.Resources[_detail.IsFavorited ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style;
    }

    private void UpdateSortButtons()
    {
        var onBg = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush;
        var onFg = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var offBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        var offFg = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        SortHotBtn.Background = _commentSort == 2 ? onBg : offBg;
        SortHotBtn.Foreground = _commentSort == 2 ? onFg : offFg;
        SortTimeBtn.Background = _commentSort == 0 ? onBg : offBg;
        SortTimeBtn.Foreground = _commentSort == 0 ? onFg : offFg;
    }

    private async Task LoadAsync()
    {
        LoadingRing.IsActive = true;
        try
        {
            var isOpus = _id.Length >= 15;
            var (ok, err, detail) = await CoreSvc.Api.GetArticleDetailAsync(isOpus ? "" : _id, isOpus ? _id : "");
            if (!ok || detail == null)
            {
                TitleText.Text = err ?? "专栏加载失败";
                return;
            }

            _detail = detail;
            TitleText.Text = detail.Title;
            AuthorRow.Visibility = Visibility.Visible;
            AuthorName.Text = detail.AuthorName;
            MetaText.Text = string.Join(" · ", new[]
            {
                detail.CategoryName,
                detail.PubTimeText,
                detail.ViewCount > 0 ? $"{VideoItem.FormatCount(detail.ViewCount)} 阅读" : ""
            }.Where(s => !string.IsNullOrWhiteSpace(s)));
            WinUiImageCache.SetDecodeWidth(AuthorAvatar, 96);
            WinUiImageCache.SetUrl(AuthorAvatar, detail.AuthorFace);
            UpdateActionButtons();

            if (!string.IsNullOrWhiteSpace(detail.BannerUrl))
            {
                BannerImg.Visibility = Visibility.Visible;
                WinUiImageCache.SetDecodeWidth(BannerImg, 840);
                WinUiImageCache.SetUrl(BannerImg, detail.BannerUrl);
            }

            var allUrls = detail.AllImages.Select(i => i.Url).ToList();
            BlocksStack.Children.Clear();
            foreach (var block in detail.Blocks)
            {
                switch (block.Kind)
                {
                    case ArticleBlockKind.Heading:
                        BlocksStack.Children.Add(new TextBlock
                        {
                            Text = block.Text,
                            FontSize = block.HeadingFontSize,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 8, 0, 2)
                        });
                        break;
                    case ArticleBlockKind.Image when !string.IsNullOrWhiteSpace(block.ImageUrl):
                        var img = new Image { MaxHeight = 520, Stretch = Stretch.Uniform };
                        WinUiImageCache.SetDecodeWidth(img, 800);
                        WinUiImageCache.SetUrl(img, block.ImageUrl);
                        var url = block.ImageUrl;
                        var idx = allUrls.IndexOf(url);
                        img.Tapped += (_, _) => AppShell.OpenImagePreview(allUrls.Count > 0 ? allUrls : [url], idx >= 0 ? idx : 0);
                        BlocksStack.Children.Add(img);
                        if (block.HasImageCaption)
                        {
                            BlocksStack.Children.Add(new TextBlock
                            {
                                Text = block.ImageCaption,
                                FontSize = 12,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
                            });
                        }
                        break;
                    case ArticleBlockKind.VideoCard when block.Video != null:
                    {
                        var vid = block.Video;
                        var vRow = new Grid { ColumnSpacing = 12 };
                        vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                        vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        var vImg = new Image { Stretch = Stretch.UniformToFill };
                        WinUiImageCache.SetDecodeWidth(vImg, 320);
                        WinUiImageCache.SetUrl(vImg, vid.Cover);
                        vRow.Children.Add(new Border { Height = 90, CornerRadius = new CornerRadius(8), Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush, Child = vImg });
                        var vInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
                        vInfo.Children.Add(new TextBlock { Text = vid.Title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, MaxLines = 2, TextWrapping = TextWrapping.Wrap });
                        if (!string.IsNullOrWhiteSpace(vid.Author))
                            vInfo.Children.Add(new TextBlock { Text = $"UP: {vid.Author}", FontSize = 12, Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush });
                        Grid.SetColumn(vInfo, 1);
                        vRow.Children.Add(vInfo);
                        var vCard = new Border
                        {
                            Padding = new Thickness(12),
                            CornerRadius = new CornerRadius(10),
                            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
                            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
                            BorderThickness = new Thickness(1),
                            Child = vRow
                        };
                        var suppressVideoTap = BiliTouch.WinUI.Helpers.VideoCardContextMenuHelper.Attach(
                            vCard,
                            () => vid,
                            new BiliTouch.WinUI.Helpers.VideoCardMenuOptions
                            {
                                PlayLabel = "播放视频",
                                OnPlay = AppShell.OpenVideo
                            });
                        vCard.Tapped += (_, _) =>
                        {
                            if (suppressVideoTap()) return;
                            AppShell.OpenVideo(vid);
                        };
                        BlocksStack.Children.Add(vCard);
                        break;
                    }
                    case ArticleBlockKind.Quote:
                        BlocksStack.Children.Add(new Border
                        {
                            Padding = new Thickness(14, 10, 14, 10),
                            BorderThickness = new Thickness(3, 0, 0, 0),
                            BorderBrush = Application.Current.Resources["BiliAccentBrush"] as Brush,
                            Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush,
                            Child = new TextBlock { Text = block.Text, FontSize = 14, LineHeight = 22, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                        });
                        break;
                    case ArticleBlockKind.Code:
                        BlocksStack.Children.Add(new Border
                        {
                            Padding = new Thickness(12),
                            CornerRadius = new CornerRadius(8),
                            Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush,
                            Child = new TextBlock { Text = block.Text, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                        });
                        break;
                    case ArticleBlockKind.Divider:
                        BlocksStack.Children.Add(new Border { Height = 1, Background = Application.Current.Resources["BiliDividerBrush"] as Brush, Margin = new Thickness(0, 6, 0, 6) });
                        break;
                    default:
                        if (!string.IsNullOrWhiteSpace(block.Text))
                        {
                            BlocksStack.Children.Add(new TextBlock
                            {
                                Text = block.Kind == ArticleBlockKind.ListItem ? $"{block.ListMarker} {block.Text}" : block.Text,
                                FontSize = 14.5,
                                LineHeight = 24,
                                TextWrapping = TextWrapping.Wrap,
                                IsTextSelectionEnabled = true
                            });
                        }
                        break;
                }
            }

            // 加载专栏评论区
            CommentsDivider.Visibility = Visibility.Visible;
            CommentsSection.Visibility = Visibility.Visible;
            UpdateSortButtons();
            _ = LoadCommentsAsync(reset: true);
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private (string oid, int type) ResolveCommentTarget()
    {
        if (_detail == null) return ("", 12);
        var oid = !string.IsNullOrWhiteSpace(_detail.CommentOid)
            ? _detail.CommentOid
            : (!string.IsNullOrWhiteSpace(_detail.ArticleId) ? _detail.ArticleId : _detail.OpusId);
        var type = _detail.CommentType > 0 ? _detail.CommentType : 12;
        return (oid, type);
    }

    private async Task LoadCommentsAsync(bool reset)
    {
        if (_detail == null) return;
        if (!reset && (_loadingComments || !_commentsHasMore)) return;

        var (oid, type) = ResolveCommentTarget();
        if (string.IsNullOrWhiteSpace(oid)) return;

        var myGen = reset ? ++_commentGen : _commentGen;
        if (reset)
        {
            _commentPage = 1;
            _commentsHasMore = true;
            _seenRpids.Clear();
            CommentsStack.Children.Clear();
            BtnLoadMoreComments.Visibility = Visibility.Collapsed;
            CommentsStatusText.Visibility = Visibility.Collapsed;
        }

        _loadingComments = true;
        CommentsLoadingRing.IsActive = true;
        try
        {
            var (ok, err, items, hasMore, total) = await CoreSvc.Api.GetDynamicRepliesAsync(oid, type, _commentPage, _commentSort);
            if (myGen != _commentGen) return;

            if (!ok)
            {
                if (reset)
                {
                    CommentsStatusText.Text = err ?? "评论加载失败";
                    CommentsStatusText.Visibility = Visibility.Visible;
                }
                return;
            }

            CommentHeader.Text = total > 0 ? $"评论 ({VideoItem.FormatCount(total)})" : "评论";
            long.TryParse(oid, out var oidNum);
            foreach (var c in items)
            {
                if (c.Rpid > 0 && !_seenRpids.Add(c.Rpid)) continue;
                var comment = c;
                var ctrl = new CommentItemControl
                {
                    TargetOid = oidNum,
                    ReplyType = type,
                    Item = comment
                };
                ctrl.ReplyRequested += target =>
                {
                    _replyRoot = comment.Rpid;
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
                    AppShell.OpenImagePreview(urls, Math.Max(0, urls.IndexOf(pic.Url)));
                };
                ctrl.Deleted += deleted =>
                {
                    CommentsStack.Children.Remove(ctrl);
                    _seenRpids.Remove(deleted.Rpid);
                };
                CommentsStack.Children.Add(ctrl);
            }

            _commentPage++;
            _commentsHasMore = hasMore && items.Count > 0;
            BtnLoadMoreComments.Visibility = _commentsHasMore ? Visibility.Visible : Visibility.Collapsed;
            if (CommentsStack.Children.Count == 0)
            {
                CommentsStatusText.Text = "还没有评论，来说两句吧";
                CommentsStatusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (myGen == _commentGen)
            {
                _loadingComments = false;
                CommentsLoadingRing.IsActive = false;
            }
        }
    }

    private void OnSortHotClick(object sender, RoutedEventArgs e)
    {
        if (_commentSort == 2) return;
        _commentSort = 2;
        UpdateSortButtons();
        _ = LoadCommentsAsync(reset: true);
    }

    private void OnSortTimeClick(object sender, RoutedEventArgs e)
    {
        if (_commentSort == 0) return;
        _commentSort = 0;
        UpdateSortButtons();
        _ = LoadCommentsAsync(reset: true);
    }

    private void OnLoadMoreCommentsClick(object sender, RoutedEventArgs e) => _ = LoadCommentsAsync(reset: false);

    private void OnCancelReplyClick(object sender, RoutedEventArgs e)
    {
        _replyRoot = 0;
        _replyParent = 0;
        ReplyTargetBar.Visibility = Visibility.Collapsed;
        ReplyBox.PlaceholderText = "发表友善评论… (Ctrl+Enter 发送)";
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

        var (oidStr, type) = ResolveCommentTarget();
        if (!long.TryParse(oidStr, out var oid) || oid <= 0) { AppShell.ShowToast("无法识别评论区 ID"); return; }

        BtnSendComment.IsEnabled = false;
        try
        {
            var res = await CoreSvc.Api.PostCommentDetailedAsync(oid, txt, _replyRoot, _replyParent, type);
            if (res.Ok)
            {
                ReplyBox.Text = "";
                OnCancelReplyClick(this, new RoutedEventArgs());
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
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"发送失败：{ex.Message}"); }
        finally { BtnSendComment.IsEnabled = true; }
    }

    private void OnAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_detail != null && _detail.AuthorMid > 0)
            AppShell.OpenUserSpace(_detail.AuthorMid, _detail.AuthorName);
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detail == null || string.IsNullOrEmpty(_detail.ArticleId)) return;
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var next = !_detail.IsLiked;
            var res = await CoreSvc.Api.LikeArticleAsync(_detail.ArticleId, next);
            if (res.ok)
            {
                _detail.IsLiked = next;
                _detail.LikeCount = Math.Max(0, _detail.LikeCount + (next ? 1 : -1));
                UpdateActionButtons();
                AppShell.ShowToast(next ? "点赞成功" : "已取消点赞");
            }
            else AppShell.ShowToast($"操作失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"操作失败：{ex.Message}"); }
    }

    private async void OnFavClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detail == null || string.IsNullOrEmpty(_detail.ArticleId)) return;
            if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
            var next = !_detail.IsFavorited;
            var res = await CoreSvc.Api.FavoriteArticleAsync(_detail.ArticleId, next);
            if (res.ok)
            {
                _detail.IsFavorited = next;
                _detail.FavoriteCount = Math.Max(0, _detail.FavoriteCount + (next ? 1 : -1));
                UpdateActionButtons();
                AppShell.ShowToast(next ? "收藏成功" : "已取消收藏");
            }
            else AppShell.ShowToast($"操作失败：{res.err}");
        }
        catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"操作失败：{ex.Message}"); }
    }
}
