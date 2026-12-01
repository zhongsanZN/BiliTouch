using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Pages;

public sealed partial class ArticlePage : Page
{
    private readonly string _id;
    private ArticleDetail? _detail;

    public ArticlePage(string id, string? initialTitle = null)
    {
        InitializeComponent();
        _id = id;
        TitleText.Text = initialTitle ?? "正在加载专栏…";
        Loaded += (_, _) => _ = LoadAsync();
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
            MetaText.Text = $"{detail.CategoryName} · {detail.PubTimeText} · {VideoItem.FormatCount(detail.ViewCount)} 阅读";
            WinUiImageCache.SetDecodeWidth(AuthorAvatar, 96);
            WinUiImageCache.SetUrl(AuthorAvatar, detail.AuthorFace);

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
                        break;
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
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if (_detail == null || string.IsNullOrEmpty(_detail.ArticleId)) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
        var next = !_detail.IsLiked;
        var res = await CoreSvc.Api.LikeArticleAsync(_detail.ArticleId, next);
        if (res.ok) { _detail.IsLiked = next; BtnLike.Content = next ? "已点赞" : "点赞"; AppShell.ShowToast(next ? "点赞成功" : "已取消点赞"); }
    }

    private async void OnFavClick(object sender, RoutedEventArgs e)
    {
        if (_detail == null || string.IsNullOrEmpty(_detail.ArticleId)) return;
        if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
        var next = !_detail.IsFavorited;
        var res = await CoreSvc.Api.FavoriteArticleAsync(_detail.ArticleId, next);
        if (res.ok) { _detail.IsFavorited = next; BtnFav.Content = next ? "已收藏" : "收藏"; AppShell.ShowToast(next ? "收藏成功" : "已取消收藏"); }
    }
}
