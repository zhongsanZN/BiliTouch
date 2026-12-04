using System.Threading.Tasks;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Pages;

public sealed partial class UserRelationsPage : Page
{
    private readonly long _mid;
    private readonly bool _followers;
    private readonly System.Collections.Generic.HashSet<long> _seenMids = new();
    private int _page = 1;
    private bool _hasMore = true;
    private bool _loading;
    private bool _loadedOnce;
    private Button? _loadMoreBtn;

    public UserRelationsPage(long mid, bool showFollowers)
    {
        InitializeComponent();
        _mid = mid;
        _followers = showFollowers;
        Loaded += (_, _) =>
        {
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadAsync(reset: true);
        };
    }

    private async Task LoadAsync(bool reset)
    {
        if (_loading || (!reset && !_hasMore)) return;
        _loading = true;
        if (reset)
        {
            _page = 1;
            _hasMore = true;
            _seenMids.Clear();
            UsersStack.Children.Clear();
            _loadMoreBtn = null;
        }
        else if (_loadMoreBtn != null)
        {
            _loadMoreBtn.IsEnabled = false;
            _loadMoreBtn.Content = "加载中…";
        }
        LoadingRing.IsActive = reset;
        try
        {
            var res = _followers
                ? await CoreSvc.Api.GetFollowersAsync(_mid, _page, 50)
                : await CoreSvc.Api.GetFollowingsAsync(_mid, _page, 50);

            if (_loadMoreBtn != null)
            {
                UsersStack.Children.Remove(_loadMoreBtn);
                _loadMoreBtn = null;
            }

            if (!res.ok || res.list == null || res.list.Count == 0)
            {
                _hasMore = false;
                if (reset)
                    UsersStack.Children.Add(new TextBlock { Text = res.err ?? "暂无数据", HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7 });
                return;
            }

            var added = 0;
            foreach (var u in res.list)
            {
                if (u.Mid > 0 && !_seenMids.Add(u.Mid)) continue;
                added++;
                var user = u;
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var img = new Image { Stretch = Stretch.UniformToFill };
                WinUiImageCache.SetDecodeWidth(img, 96);
                WinUiImageCache.SetUrl(img, user.Face);
                row.Children.Add(new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), Child = img });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                info.Children.Add(new TextBlock { Text = user.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                info.Children.Add(new TextBlock { Text = user.Sign, FontSize = 12, Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var card = new Border
                {
                    Padding = new Thickness(14, 10, 14, 10),
                    CornerRadius = new CornerRadius(10),
                    Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
                    BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
                    BorderThickness = new Thickness(1),
                    Child = row
                };
                card.Tapped += (_, _) => AppShell.OpenUserSpace(user.Mid, user.Name);
                UsersStack.Children.Add(card);
            }

            _page++;
            _hasMore = res.list.Count >= 50 && added > 0;
            if (_hasMore)
            {
                _loadMoreBtn = new Button
                {
                    Content = "加载更多",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 8, 0, 16),
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                };
                _loadMoreBtn.Click += (_, _) => _ = LoadAsync(reset: false);
                UsersStack.Children.Add(_loadMoreBtn);
            }
        }
        finally
        {
            LoadingRing.IsActive = false;
            _loading = false;
        }
    }
}
