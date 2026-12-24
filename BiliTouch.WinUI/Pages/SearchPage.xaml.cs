using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace BiliTouch.WinUI.Pages;

public sealed partial class SearchPage : Page
{
    private readonly ObservableCollection<BangumiItem> _bangumi = new();
    private string _keyword = "";
    private int _kindIdx; // 0=视频, 1=直播间, 2=番剧, 3=用户, 4=专栏
    private readonly int[] _pages = [1, 1, 1, 1, 1];
    private readonly bool[] _hasMore = [true, true, true, true, true];
    private readonly bool[] _loaded = new bool[5];
    private readonly bool[] _loading = new bool[5];
    private bool _syncingTabs;
    private string _videoOrder = "";
    private int _videoDuration;
    private bool _searchCardOpen;
    private bool _explicitSearchFocus;
    private double _bangumiCoverHeight = 266;
    private int _bangumiCols = 5;
    private CancellationTokenSource? _suggestCts;

    private WinUiHorizontalSwipe? _swipe;
    private WinUiModuleGestures? _gestures;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;

    public event Action? BackRequested;
    public FrameworkElement SearchInputElement => SearchCard;

    public SearchPage(string initialKeyword = "")
    {
        InitializeComponent();
        IslandMotion.Attach(SearchInputHost, () => App.MainWindow?.SearchTask(SearchKeywordBox.Text));
        _syncingTabs = true;
        TabVideo.IsChecked = true;
        _syncingTabs = false;

        BangumiRepeater.ItemsSource = _bangumi;
        VideoWall.LoadMoreRequested += () => _ = LoadTabAsync(0, reset: false);
        VideoWall.RetryRequested += () => _ = LoadTabAsync(0, reset: true);
        LiveWall.LoadMoreRequested += () => _ = LoadTabAsync(1, reset: false);
        LiveWall.RetryRequested += () => _ = LoadTabAsync(1, reset: true);

        _keyword = initialKeyword.Trim();
        SearchKeywordBox.Text = _keyword;
        UpdateSearchBoxControls();

        Loaded += (_, _) =>
        {
            if (_swipe == null)
            {
                _swipe = WinUiHorizontalSwipe.Install(
                    PanesHost,
                    [VideoWall, LiveWall, BangumiScroll, UserScroll, ArticleScroll],
                    () => _kindIdx,
                    SelectTab,
                    SearchKindTabs);

                _gestures = WinUiModuleGestures.Install(
                    PanesHost,
                    PanesHost,
                    GetActiveScrollViewer,
                    () => LoadTabAsync(_kindIdx, reset: true));
            }
            UpdateBangumiLayout(BangumiScroll.ActualWidth);
            if (!string.IsNullOrWhiteSpace(_keyword) && !_loaded[_kindIdx] && !_loading[_kindIdx])
                _ = LoadTabAsync(_kindIdx, reset: true);
        };
    }

    private ScrollViewer? GetActiveScrollViewer() => _kindIdx switch
    {
        0 => VideoWall.InnerScrollViewer,
        1 => LiveWall.InnerScrollViewer,
        2 => BangumiScroll,
        3 => UserScroll,
        _ => ArticleScroll
    };

    public void RunSearch(string keyword, bool resetKindToVideo = false) =>
        _ = RunSearchAsync(keyword, resetKindToVideo);

    private async Task RunSearchAsync(string keyword, bool resetKindToVideo)
    {
        var kw = keyword.Trim();
        if (string.IsNullOrEmpty(kw)) return;

        // 统一站内深链路由：支持 BV/AV/ep/ss/cv/opus/live/space/t.bilibili/b23.tv 与本地视频直开
        try
        {
            if (await BiliLinkRouter.TryOpenAsync(kw))
            {
                CoreSvc.SearchHistory.Add(kw);
                CloseSearchCard();
                return;
            }
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }

        CoreSvc.SearchHistory.Add(kw);
        _keyword = kw;
        SearchKeywordBox.Text = _keyword;
        UpdateSearchBoxControls();
        CloseSearchCard();
        // 切词时所有分类都失效，否则上个词的慢响应会把隐藏标签重新标成已加载。
        for (var i = 0; i < _tabLoadGen.Length; i++) InvalidateTab(i);
        if (resetKindToVideo && _kindIdx != 0)
            SelectTab(0);
        else
            await LoadTabAsync(_kindIdx, reset: true);
    }

    private void OnVideoFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VideoSortBox == null || VideoDurationBox == null) return;
        var nextOrder = (VideoSortBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var nextDuration = int.TryParse((VideoDurationBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var d) ? d : 0;
        if (nextOrder == _videoOrder && nextDuration == _videoDuration) return;
        _videoOrder = nextOrder;
        _videoDuration = nextDuration;
        if (!string.IsNullOrWhiteSpace(_keyword))
        {
            InvalidateTab(0);
            if (_kindIdx == 0) _ = LoadTabAsync(0, reset: true);
        }
    }

    private void SelectTab(int idx)
    {
        _kindIdx = Math.Clamp(idx, 0, 4);
        CloseSearchCard();

        _syncingTabs = true;
        RadioButton[] tabs = [TabVideo, TabLive, TabBangumi, TabUser, TabArticle];
        for (var i = 0; i < tabs.Length; i++) tabs[i].IsChecked = i == _kindIdx;
        _syncingTabs = false;

        if (_kindIdx != 0)
            WinUiHorizontalSwipe.EvacuateFocusFrom(VideoFilterBar, tabs[_kindIdx]);
        VideoFilterBar.Visibility = _kindIdx == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_kindIdx);
        }
        else
        {
            VideoWall.Visibility = _kindIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            LiveWall.Visibility = _kindIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
            BangumiScroll.Visibility = _kindIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
            UserScroll.Visibility = _kindIdx == 3 ? Visibility.Visible : Visibility.Collapsed;
            ArticleScroll.Visibility = _kindIdx == 4 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_keyword) && !_loaded[_kindIdx] && !_loading[_kindIdx])
            _ = LoadTabAsync(_kindIdx, reset: true);
    }

    private void OnKindChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SelectTab(idx);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    // ---- 居中可展开 SearchCard（与 HomePage 视觉与交互完全统一） ----

    public bool IsSearchCardOpen => _searchCardOpen;

    private void OpenSearchCard()
    {
        if (_searchCardOpen) return;
        _searchCardOpen = true;
        SearchCard.Width = Math.Min(520, Math.Max(300, ActualWidth - 48));
        SearchInputRing.Opacity = 1;
        SearchScrim.Visibility = Visibility.Visible;
        RebuildHistoryChips();
        SyncSearchDropdownMode();
        _ = FetchSuggestionsAsync(SearchKeywordBox.Text.Trim());
    }

    public void CloseSearchCard()
    {
        if (!_searchCardOpen) return;
        _searchCardOpen = false;
        SearchCard.Width = Math.Min(440, Math.Max(260, ActualWidth - 160));
        SearchInputRing.Opacity = 0;
        SearchContentBox.Opacity = 0;
        SearchContentBox.Visibility = Visibility.Collapsed;
        SearchScrim.Visibility = Visibility.Collapsed;

        RadioButton[] tabs = [TabVideo, TabLive, TabBangumi, TabUser, TabArticle];
        WinUiHorizontalSwipe.EvacuateFocusFrom(SearchCard, tabs[Math.Clamp(_kindIdx, 0, tabs.Length - 1)]);
    }

    private void SyncSearchDropdownMode()
    {
        if (!_searchCardOpen) return;
        var typing = !string.IsNullOrWhiteSpace(SearchKeywordBox.Text);
        if (typing)
        {
            HistorySection.Visibility = Visibility.Collapsed;
            EmptyDropdownHint.Visibility = Visibility.Collapsed;
            SuggestionsDivider.Visibility = Visibility.Collapsed;
            var hasSuggestions = SuggestionsList.Children.Count > 0;
            SuggestionsSection.Visibility = hasSuggestions ? Visibility.Visible : Visibility.Collapsed;
            SearchContentBox.Visibility = hasSuggestions ? Visibility.Visible : Visibility.Collapsed;
            SearchContentBox.Opacity = hasSuggestions ? 1 : 0;
        }
        else
        {
            SuggestionsSection.Visibility = Visibility.Collapsed;
            SuggestionsDivider.Visibility = Visibility.Collapsed;
            var hasHistory = CoreSvc.SearchHistory.Items.Count > 0;
            HistorySection.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            EmptyDropdownHint.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
            SearchContentBox.Visibility = Visibility.Visible;
            SearchContentBox.Opacity = 1;
        }
    }

    private void UpdateSearchBoxControls()
    {
        var hasText = !string.IsNullOrEmpty(SearchKeywordBox.Text);
        SearchPlaceholder.Opacity = hasText ? 0 : 1;
        BtnClearSearch.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildHistoryChips()
    {
        HistoryWrap.Children.Clear();
        var items = CoreSvc.SearchHistory.Items.ToList();
        HistorySection.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyDropdownHint.Visibility = items.Count == 0 && SuggestionsSection.Visibility != Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

        foreach (var word in items.Take(16))
        {
            var term = word;
            var btn = new Button
            {
                Content = term,
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush,
                Padding = new Thickness(12, 5, 12, 5),
                CornerRadius = new CornerRadius(14),
                FontSize = 12.5
            };
            btn.Click += (_, _) => RunSearch(term);
            HistoryWrap.Children.Add(btn);
        }
    }

    private async Task FetchSuggestionsAsync(string kw)
    {
        _suggestCts?.Cancel();
        if (string.IsNullOrWhiteSpace(kw))
        {
            SuggestionsSection.Visibility = Visibility.Collapsed;
            SuggestionsList.Children.Clear();
            SyncSearchDropdownMode();
            return;
        }

        SyncSearchDropdownMode();
        _suggestCts = new CancellationTokenSource();
        var ct = _suggestCts.Token;
        try
        {
            await Task.Delay(140, ct);
            var list = await CoreSvc.Api.GetSearchSuggestionsAsync(kw, ct);
            if (ct.IsCancellationRequested || !_searchCardOpen || !string.Equals(SearchKeywordBox.Text.Trim(), kw, StringComparison.Ordinal)) return;
            SuggestionsList.Children.Clear();
            foreach (var sug in list.Take(6))
            {
                var term = sug;
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                    Padding = new Thickness(8, 6, 8, 6),
                    Content = new TextBlock { Text = term, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis }
                };
                btn.Click += (_, _) => RunSearch(term);
                SuggestionsList.Children.Add(btn);
            }
            SyncSearchDropdownMode();
        }
        catch { }
    }

    private void FocusSearchBoxExplicitly()
    {
        _explicitSearchFocus = true;
        try { SearchKeywordBox.Focus(FocusState.Programmatic); }
        finally { _explicitSearchFocus = false; }
    }

    private void OnSearchInputPointerEntered(object sender, PointerRoutedEventArgs e) => SearchCardBgHover.Opacity = 1;
    private void OnSearchInputPointerExited(object sender, PointerRoutedEventArgs e) => SearchCardBgHover.Opacity = 0;

    private void OnSearchInputTapped(object sender, TappedRoutedEventArgs e)
    {
        if (WinUiHorizontalSwipe.ShouldSuppressTap) return;
        OpenSearchCard();
        FocusSearchBoxExplicitly();
    }

    private void OnSearchScrimPressed(object sender, PointerRoutedEventArgs e) => CloseSearchCard();

    private void OnSearchKeywordGettingFocus(object sender, GettingFocusEventArgs e)
    {
        if (_searchCardOpen || _explicitSearchFocus) return;

        var isDirectPointer = e.InputDevice is FocusInputDeviceKind.Mouse or FocusInputDeviceKind.Touch or FocusInputDeviceKind.Pen
            && e.Direction == FocusNavigationDirection.None;
        var isIntentionalKeyboard = e.InputDevice == FocusInputDeviceKind.Keyboard
            && !WinUiHorizontalSwipe.IsTabVisibilityTransitioning
            && !WinUiHorizontalSwipe.AnyTouchHorizontalActive;

        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive
            || WinUiHorizontalSwipe.ShouldSuppressTap
            || WinUiHorizontalSwipe.IsTabVisibilityTransitioning
            || (!isDirectPointer && !isIntentionalKeyboard))
        {
            e.TryCancel();
        }
    }

    private void OnSearchKeywordGotFocus(object sender, RoutedEventArgs e)
    {
        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive
            || WinUiHorizontalSwipe.ShouldSuppressTap
            || WinUiHorizontalSwipe.IsTabVisibilityTransitioning)
            return;
        if (SearchKeywordBox.FocusState != FocusState.Pointer && SearchKeywordBox.FocusState != FocusState.Keyboard && !_searchCardOpen && !_explicitSearchFocus)
            return;
        OpenSearchCard();
    }

    private void OnSearchKeywordLostFocus(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (XamlRoot != null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && IsInside(focused, SearchCard))
                return;
            CloseSearchCard();
        });
    }

    private static bool IsInside(DependencyObject? node, DependencyObject ancestor)
    {
        for (var cur = node; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (ReferenceEquals(cur, ancestor)) return true;
        return false;
    }

    private void OnSearchKeywordTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchBoxControls();
        if (_searchCardOpen) _ = FetchSuggestionsAsync(SearchKeywordBox.Text.Trim());
    }

    private void OnSearchKeywordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            RunSearch(SearchKeywordBox.Text);
        }
    }

    private void OnSearchCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _searchCardOpen)
        {
            e.Handled = true;
            CloseSearchCard();
        }
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchKeywordBox.Text = "";
        FocusSearchBoxExplicitly();
    }

    private void OnSearchGoClick(object sender, RoutedEventArgs e) => RunSearch(SearchKeywordBox.Text);

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        CoreSvc.SearchHistory.Clear();
        RebuildHistoryChips();
    }

    // ---- 番剧 3:4 海报墙布局 + 分页加载 ----

    private void OnBangumiSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBangumiLayout(e.NewSize.Width);

    private void UpdateBangumiLayout(double viewportWidth)
    {
        if (viewportWidth < 120) return;
        var avail = Math.Max(180.0, viewportWidth - 12.0);
        var (cols, slotW, _, coverH) = WinUiCardWall.Compute(avail, _bangumiCols, WinUiResponsive.CurrentPosture, 0.75);
        _bangumiCols = cols;
        _bangumiCoverHeight = coverH;
        BangumiGridLayout.MaximumRowsOrColumns = cols;
        BangumiGridLayout.MinItemWidth = slotW;
        BangumiGridLayout.MinItemHeight = coverH + 84;

        for (var i = 0; i < _bangumi.Count; i++)
        {
            if (BangumiRepeater.TryGetElement(i) is BangumiCardControl card)
                card.CoverHeight = _bangumiCoverHeight;
        }
    }

    private void OnBangumiElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is BangumiCardControl card)
            card.CoverHeight = _bangumiCoverHeight;
    }

    private void OnBangumiScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (BangumiScroll.ScrollableHeight > 80 && BangumiScroll.ScrollableHeight - BangumiScroll.VerticalOffset < 260)
            _ = LoadTabAsync(2, reset: false);
    }

    private void OnUserScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (UserScroll.ScrollableHeight > 80 && UserScroll.ScrollableHeight - UserScroll.VerticalOffset < 260)
            _ = LoadTabAsync(3, reset: false);
    }

    private void OnArticleScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ArticleScroll.ScrollableHeight > 80 && ArticleScroll.ScrollableHeight - ArticleScroll.VerticalOffset < 260)
            _ = LoadTabAsync(4, reset: false);
    }

    // ---- 5 类全量搜索加载（视频 / 直播间 / 番剧 / 用户 / 专栏） ----

    private readonly int[] _tabLoadGen = new int[5];

    private void InvalidateTab(int index)
    {
        ++_tabLoadGen[index];
        _loaded[index] = _loading[index] = _hasMore[index] = false;
    }

    private async Task LoadTabAsync(int tabIdx, bool reset)
    {
        var kw = _keyword;
        if (string.IsNullOrWhiteSpace(kw)) return;
        // 仅拦截同词翻页重复加载；新搜索词(reset=true)始终递增代际并覆盖旧请求，绝不吞掉快速切词
        if (!reset && (_loading[tabIdx] || !_hasMore[tabIdx])) return;

        var myGen = ++_tabLoadGen[tabIdx];
        var kind = tabIdx switch
        {
            1 => ContentKind.Live,
            2 => ContentKind.Bangumi,
            3 => ContentKind.User,
            4 => ContentKind.Article,
            _ => ContentKind.Video
        };

        var wall = tabIdx == 1 ? LiveWall : VideoWall;
        _loading[tabIdx] = true;

        if (reset)
        {
            _pages[tabIdx] = 1;
            _hasMore[tabIdx] = true;
            if (tabIdx is 0 or 1) wall.ShowLoading($"正在搜索「{kw}」…");
            if (tabIdx == 2) { _bangumi.Clear(); BangumiEmptyText.Visibility = Visibility.Collapsed; BangumiLoading.IsActive = true; BangumiLoading.Visibility = Visibility.Visible; }
            if (tabIdx == 3) { UserListStack.Children.Clear(); UserEmptyText.Visibility = Visibility.Collapsed; UserLoading.IsActive = true; UserLoading.Visibility = Visibility.Visible; }
            if (tabIdx == 4) { ArticleListStack.Children.Clear(); ArticleEmptyText.Visibility = Visibility.Collapsed; ArticleLoading.IsActive = true; ArticleLoading.Visibility = Visibility.Visible; }
        }
        else if (tabIdx is 0 or 1)
        {
            wall.SetLoadingMore(true);
        }

        try
        {
            var data = await CoreSvc.Api.SearchAsync(
                kw,
                _pages[tabIdx],
                kind,
                order: tabIdx == 0 ? _videoOrder : "",
                duration: tabIdx == 0 ? _videoDuration : 0);
            if (myGen != _tabLoadGen[tabIdx]) return;
            if (!data.Ok)
            {
                if (reset)
                {
                    _hasMore[tabIdx] = false;
                    if (tabIdx is 0 or 1) wall.ShowEmpty(data.Error ?? "搜索失败", showRetry: true);
                    else if (tabIdx == 2) { BangumiEmptyText.Text = data.Error ?? "搜索失败"; BangumiEmptyText.Visibility = Visibility.Visible; }
                    else if (tabIdx == 3) { UserEmptyText.Text = data.Error ?? "搜索失败"; UserEmptyText.Visibility = Visibility.Visible; }
                    else if (tabIdx == 4) { ArticleEmptyText.Text = data.Error ?? "搜索失败"; ArticleEmptyText.Visibility = Visibility.Visible; }
                }
                return;
            }

            _hasMore[tabIdx] = data.HasMore;
            _pages[tabIdx]++;
            _loaded[tabIdx] = true;
            if (tabIdx is 0 or 1)
            {
                if (data.Items.Count == 0 && reset) wall.ShowEmpty("未找到相关内容");
                else if (reset) wall.SetItems(data.Items);
                else wall.AppendItems(data.Items);
            }
            else if (tabIdx == 2)
            {
                foreach (var b in data.BangumiItems) _bangumi.Add(b);
                if (_bangumi.Count == 0) BangumiEmptyText.Visibility = Visibility.Visible;
                UpdateBangumiLayout(BangumiScroll.ActualWidth);
            }
            else if (tabIdx == 3)
            {
                foreach (var u in data.UserItems)
                    UserListStack.Children.Add(BuildUserCard(u));
                if (UserListStack.Children.Count == 0) UserEmptyText.Visibility = Visibility.Visible;
            }
            else if (tabIdx == 4)
            {
                foreach (var a in data.ArticleItems)
                    ArticleListStack.Children.Add(BuildArticleCard(a));
                if (ArticleListStack.Children.Count == 0) ArticleEmptyText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (myGen == _tabLoadGen[tabIdx])
            {
                _loading[tabIdx] = false;
                if (tabIdx is 0 or 1) wall.SetLoadingMore(false);
                if (tabIdx == 2) { BangumiLoading.IsActive = false; BangumiLoading.Visibility = Visibility.Collapsed; }
                if (tabIdx == 3) { UserLoading.IsActive = false; UserLoading.Visibility = Visibility.Collapsed; }
                if (tabIdx == 4) { ArticleLoading.IsActive = false; ArticleLoading.Visibility = Visibility.Collapsed; }
            }
        }
    }

    private Border BuildUserCard(UserItem user)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatarInner = new Grid();
        avatarInner.Children.Add(new FontIcon
        {
            Glyph = "\uE77B",
            FontSize = 20,
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        var img = new Image { Stretch = Stretch.UniformToFill };
        WinUiImageCache.SetDecodeWidth(img, 120);
        WinUiImageCache.SetUrl(img, user.Avatar);
        avatarInner.Children.Add(img);
        grid.Children.Add(new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
            Child = avatarInner
        });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = user.Name,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        });
        if (user.IsOfficial)
        {
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Background = Application.Current.Resources["BiliAccentBrush"] as Brush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "官方", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White) }
            });
        }
        if (user.Level > 0)
        {
            titleRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Background = Application.Current.Resources["BiliLevelBadgeBrush"] as Brush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = user.LevelText, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White) }
            });
        }
        info.Children.Add(titleRow);
        info.Children.Add(new TextBlock
        {
            Text = $"{user.FansText} · {user.Videos} 投稿" + (string.IsNullOrWhiteSpace(user.Sign) ? "" : $" · {user.Sign}"),
            FontSize = 12,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var btn = new Button
        {
            Content = "进入主页",
            Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => AppShell.OpenUserSpace(user.Mid, user.Name);
        Grid.SetColumn(btn, 2);
        grid.Children.Add(btn);

        var card = new Border
        {
            Padding = new Thickness(16, 12, 16, 12),
            CornerRadius = new CornerRadius(12),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card.Tapped += (_, _) => AppShell.OpenUserSpace(user.Mid, user.Name);
        return card;
    }

    private Border BuildArticleCard(ArticleSummary art)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (art.HasCover)
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(img, 360);
            WinUiImageCache.SetUrl(img, art.Cover);
            grid.Children.Add(new Border
            {
                Width = 140,
                Height = 88,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 14, 0),
                Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                Child = img
            });
        }

        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(new TextBlock
        {
            Text = art.Title,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        });
        if (!string.IsNullOrWhiteSpace(art.Summary))
        {
            body.Children.Add(new TextBlock
            {
                Text = art.Summary,
                FontSize = 12.5,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
            });
        }

        var metaParts = string.Join(" · ", new[] { art.AuthorName, art.CategoryName, art.PubTimeText }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var statParts = $"{art.ViewCountText} 阅读 · {art.LikeCountText} 点赞";
        body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(metaParts) ? statParts : $"{metaParts} · {statParts}",
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
        });
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        var card = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(10),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card.Tapped += (_, _) =>
        {
            var id = !string.IsNullOrWhiteSpace(art.OpusId) ? art.OpusId : art.ArticleId;
            if (!string.IsNullOrWhiteSpace(id)) AppShell.OpenArticle(id, art.Title);
        };
        return card;
    }
}
