using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Services;
using BiliTouch.Utils;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Playback;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 1:1 复刻原版 WPF StarPartyPage：星创组 · 吉星派对同人站 (https://xteamparty.com) 全原生嵌入页。
/// 支持精选首页、自研作品、社区同人筛选、原生作品详情浮层、内置截图灯箱、WebView2 内嵌游戏试玩台、
/// libmpv 纯音频星引擎 OST 播放器（原生支持 .ogg / .mp3）以及 B 站 BV/专栏/UP 主/短链无缝原生路由。
/// </summary>
public sealed partial class StarPartyPage : Page, IEmbeddedPageLifecycle
{
    private XteamSiteData? _data;
    private XteamProjectDetail? _currentDetail;
    private string _pickFilter = "all";
    private int _activeTab;
    private bool _loadedOnce;
    private bool _syncingTabs;
    private int _detailGen;
    private int _gameLaunchGen;
    private bool _popped;
    private readonly TaskCompletionSource<bool> _initialLoadTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 原生 OST 音频播放器（基于 libmpv 纯音频管线，支持 .ogg / .mp3）
    private LibMpvAudioPlayer? _audioPlayer;
    private DispatcherTimer? _audioTimer;
    private bool _audioScrubbing;

    // 内嵌同人游戏运行台（仅在点击「开始游戏」时按需初始化）
    private bool _gameWebViewInitialized;
    private bool _gameWebViewInitializing;
    private string _currentGameUrl = "";
    private string _currentGameTitle = "";

    public StarPartyPage()
    {
        InitializeComponent();

        _syncingTabs = true;
        TabOverview.IsChecked = true;
        _syncingTabs = false;

        ScreenshotGallery.CloseRequested += () => ScreenshotGallery.Visibility = Visibility.Collapsed;
        AudioProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, pe) =>
        {
            // 仅左键按下才进入拖动状态，防止右键点击后未捕获指针导致 _audioScrubbing 永久卡死
            if (pe.GetCurrentPoint(AudioProgressSlider).Properties.IsLeftButtonPressed)
                _audioScrubbing = true;
        }), true);

        Loaded += async (_, _) =>
        {
            UpdateTabIndicator(animate: false);
            if (_loadedOnce) return;
            _loadedOnce = true;
            try
            {
                await LoadAsync(forceRefresh: false);
            }
            catch (Exception ex)
            {
                ErrorText.Text = "星创组加载失败：" + ex.Message;
                ErrorPanel.Visibility = Visibility.Visible;
                _initialLoadTcs.TrySetResult(false);
            }
        };

        Unloaded += (_, _) =>
        {
            DisposeAudioPlayer();
            // 推入内嵌页返回栈（如点开 UP 主空间）也会触发 Unloaded；只隐藏并清空页面而不 Dispose WebView2，
            // 避免返回 StarPartyPage 后再次启动内嵌游戏触发 ObjectDisposedException。
            CloseEmbeddedGame(disposeWebView: false);
        };
    }

    /// <summary>MainWindow 弹出或清空嵌入页栈时确定性释放 WebView2 与 libmpv 音频句柄，彻底杜绝进程/音频泄漏。</summary>
    public void OnEmbeddedPopped()
    {
        _popped = true;
        _gameLaunchGen++;
        DisposeAudioPlayer();
        CloseEmbeddedGame(disposeWebView: true);
    }

    public Task<bool> WaitForInitialLoadAsync(int timeoutMs = 9000) =>
        Task.WhenAny(_initialLoadTcs.Task, Task.Delay(timeoutMs))
            .ContinueWith(t => t.Result == _initialLoadTcs.Task && _initialLoadTcs.Task.Result, TaskScheduler.Default);

    public int LoadedWorksCount => _data?.Works.Count ?? 0;
    public int LoadedPicksCount => _data?.Picks.Count ?? 0;
    public int LoadedOstTrackCount => _data?.AudioPacks.Sum(p => p.Tracks.Count) ?? 0;

    public void SelectSection(int index)
    {
        RadioButton[] tabs = [TabOverview, TabWorks, TabPicks, TabOst, TabLinks];
        var clamped = Math.Clamp(index, 0, tabs.Length - 1);
        tabs[clamped].IsChecked = true;
    }

    private async Task LoadAsync(bool forceRefresh)
    {
        LoadingPanel.Visibility = Visibility.Visible;
        MainLoadingRing.IsActive = true;
        ErrorPanel.Visibility = Visibility.Collapsed;
        OverviewView.Visibility = Visibility.Collapsed;
        WorksView.Visibility = Visibility.Collapsed;
        PicksView.Visibility = Visibility.Collapsed;
        OstView.Visibility = Visibility.Collapsed;
        LinksView.Visibility = Visibility.Collapsed;
        BtnRefresh.IsEnabled = false;

        try
        {
            var (ok, err, data) = await XteamService.Instance.LoadSiteAsync(forceRefresh);
            if (!ok || data == null)
            {
                ErrorText.Text = string.IsNullOrWhiteSpace(err) ? "未能获取到星创组站点数据" : err;
                ErrorPanel.Visibility = Visibility.Visible;
                _initialLoadTcs.TrySetResult(false);
                return;
            }

            _data = data;
            BindSiteData(data);
            UpdateVisibleSection();
            _initialLoadTcs.TrySetResult(true);
        }
        catch (Exception ex)
        {
            ErrorText.Text = "未能获取到星创组站点数据：" + ex.Message;
            ErrorPanel.Visibility = Visibility.Visible;
            _initialLoadTcs.TrySetResult(false);
        }
        finally
        {
            MainLoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
        }
    }

    private void BindSiteData(XteamSiteData data)
    {
        HeroBadgeText.Text = data.HeroBadge;
        HeroTitleText.Text = data.HeroTitle;
        HeroSubText.Text = data.HeroSubtitle;

        // 统计卡片行
        StatsGrid.Children.Clear();
        StatsGrid.ColumnDefinitions.Clear();
        var stats = data.Stats;
        for (var i = 0; i < stats.Count; i++)
        {
            StatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var s = stats[i];
            var valRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            valRow.Children.Add(new TextBlock
            {
                Text = s.Value,
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = ResBrush("BiliAccentTextBrush")
            });
            if (!string.IsNullOrEmpty(s.Unit))
            {
                valRow.Children.Add(new TextBlock
                {
                    Text = s.Unit,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 2),
                    Foreground = ResBrush("BiliTextSecondaryBrush")
                });
            }

            var stPanel = new StackPanel { Spacing = 3 };
            stPanel.Children.Add(valRow);
            stPanel.Children.Add(new TextBlock
            {
                Text = s.Label,
                FontSize = 11.5,
                Foreground = ResBrush("BiliTextTertiaryBrush")
            });

            var stCard = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = ResBrush("BiliControlFillDefaultBrush"),
                BorderBrush = ResBrush("BiliCardBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = stPanel
            };
            Grid.SetColumn(stCard, i);
            StatsGrid.Children.Add(stCard);
        }

        // 首页精选
        OverviewWorksPanel.Children.Clear();
        foreach (var w in data.Works) OverviewWorksPanel.Children.Add(BuildProjectCard(w));

        OverviewPicksPanel.Children.Clear();
        foreach (var p in data.Picks.Take(6)) OverviewPicksPanel.Children.Add(BuildProjectCard(p));

        // 自研作品
        WorksPanel.Children.Clear();
        foreach (var w in data.Works) WorksPanel.Children.Add(BuildProjectCard(w));

        // 社区同人
        ApplyPicksFilter();

        // OST 原声曲库
        OstPacksPanel.Children.Clear();
        foreach (var pack in data.AudioPacks)
            OstPacksPanel.Children.Add(BuildAudioPackCard(pack));

        // 友链
        LinksPanel.Children.Clear();
        foreach (var link in data.Links)
            LinksPanel.Children.Add(BuildLinkCard(link));

        // 关于
        AboutPanel.Children.Clear();
        foreach (var sec in data.AboutSections)
            AboutPanel.Children.Add(BuildAboutCard(sec));
    }

    private void ApplyPicksFilter()
    {
        if (_data == null) return;
        IEnumerable<XteamProjectItem> items = _data.Picks;
        if (_pickFilter == "game")
            items = items.Where(i => string.Equals(i.SubCategory, "game", StringComparison.OrdinalIgnoreCase));
        else if (_pickFilter == "mod")
            items = items.Where(i => string.Equals(i.SubCategory, "mod", StringComparison.OrdinalIgnoreCase));

        PicksPanel.Children.Clear();
        foreach (var item in items) PicksPanel.Children.Add(BuildProjectCard(item));
    }

    private void UpdateVisibleSection()
    {
        if (_data == null) return;
        OverviewView.Visibility = _activeTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        WorksView.Visibility = _activeTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        PicksView.Visibility = _activeTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        OstView.Visibility = _activeTab == 3 ? Visibility.Visible : Visibility.Collapsed;
        LinksView.Visibility = _activeTab == 4 ? Visibility.Visible : Visibility.Collapsed;
        MainScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void UpdateTabIndicator(bool animate = true)
    {
        RadioButton[] tabs = [TabOverview, TabWorks, TabPicks, TabOst, TabLinks];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabIndicator(animate: false);

    private void OnSectionChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs || sender is not RadioButton rb || !int.TryParse(rb.Tag?.ToString(), out var idx))
            return;
        _activeTab = Math.Clamp(idx, 0, 4);
        UpdateTabIndicator(animate: true);
        CloseEmbeddedGame(disposeWebView: false);
        DetailOverlay.Visibility = Visibility.Collapsed;
        UpdateVisibleSection();
    }

    private void OnPickFilterChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        _pickFilter = rb.Tag?.ToString() ?? "all";
        ApplyPicksFilter();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = LoadAsync(forceRefresh: true);

    private void OnOpenOriginalSiteClick(object sender, RoutedEventArgs e) =>
        AppShell.OpenBrowser(XteamService.BaseUrl, "星创组 · 吉星派对同人站");

    private void OnJumpWorksClick(object sender, RoutedEventArgs e) => TabWorks.IsChecked = true;
    private void OnJumpPicksClick(object sender, RoutedEventArgs e) => TabPicks.IsChecked = true;
    private void OnJumpOstClick(object sender, RoutedEventArgs e) => TabOst.IsChecked = true;

    private Border BuildProjectCard(XteamProjectItem item)
    {
        var card = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = ResBrush("BiliCardBackgroundBrush"),
            BorderBrush = ResBrush("BiliCardBorderBrush")
        };

        var root = new Grid { ColumnSpacing = 14 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧封面
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        if (!string.IsNullOrEmpty(item.CoverUrl))
        {
            WinUiImageCache.SetDecodeWidth(coverImg, 240);
            WinUiImageCache.SetUrl(coverImg, item.CoverUrl);
        }
        var cover = new Border
        {
            Width = 104,
            Height = 104,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = ResBrush("BiliPlaceholderBrush"),
            Child = coverImg
        };
        Grid.SetColumn(cover, 0);
        root.Children.Add(cover);

        // 右侧信息
        var info = new StackPanel { Spacing = 4 };
        Grid.SetColumn(info, 1);

        var badges = new Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        if (item.IsPinned) badges.Children.Add(MakePill("置顶推荐", isAccent: true));
        if (!string.IsNullOrEmpty(item.StatusText)) badges.Children.Add(MakePill(item.StatusText, isAccent: !item.IsPinned));
        if (!string.IsNullOrEmpty(item.IpTag)) badges.Children.Add(MakePill(item.IpTag, isAccent: false));
        if (badges.Children.Count > 0) info.Children.Add(badges);

        info.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ResBrush("BiliTextPrimaryBrush")
        });

        if (!string.IsNullOrEmpty(item.SubTitle))
        {
            info.Children.Add(new TextBlock
            {
                Text = item.SubTitle,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("BiliTextTertiaryBrush")
            });
        }

        var summaryText = !string.IsNullOrEmpty(item.Description) ? item.Description : item.Tagline;
        if (!string.IsNullOrEmpty(summaryText))
        {
            info.Children.Add(new TextBlock
            {
                Text = summaryText,
                FontSize = 13,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = ResBrush("BiliTextSecondaryBrush")
            });
        }

        if (item.Tags.Count > 0)
        {
            var tagWrap = new Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var tag in item.Tags.Take(6))
                tagWrap.Children.Add(MakePill(tag, isAccent: false));
            info.Children.Add(tagWrap);
        }

        var actions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (item.HasPrimaryAction && !string.IsNullOrEmpty(item.PrimaryActionUrl))
        {
            var actUrl = item.PrimaryActionUrl;
            var primaryBtn = new Button
            {
                Content = string.IsNullOrEmpty(item.PrimaryActionLabel) ? "打开体验" : item.PrimaryActionLabel,
                MinHeight = 32,
                Padding = new Thickness(12, 4, 12, 4),
                Style = ResStyle("BiliAccentButtonStyle")
            };
            primaryBtn.Click += (_, _) => HandleUrlAction(actUrl, item.Title, item);
            actions.Children.Add(primaryBtn);
        }

        if (!string.IsNullOrEmpty(item.DetailUrl))
        {
            var detailUrl = item.DetailUrl;
            var detailBtn = new Button
            {
                Content = "作品详情",
                MinHeight = 32,
                Padding = new Thickness(12, 4, 12, 4),
                Style = ResStyle(item.HasPrimaryAction ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle")
            };
            detailBtn.Click += (_, _) => _ = ShowDetailAsync(detailUrl, item);
            actions.Children.Add(detailBtn);
        }

        if (item.HasAuthor)
        {
            var authorBtn = new Button
            {
                Content = item.HasBiliAuthor ? $"UP: {item.AuthorName} ↗" : $"作者: {item.AuthorName}",
                MinHeight = 32,
                Padding = new Thickness(10, 4, 10, 4),
                Style = ResStyle("BiliSubtleButtonStyle")
            };
            authorBtn.Click += (_, _) => OpenAuthor(item.AuthorUid, item.AuthorUrl, item.AuthorName);
            actions.Children.Add(authorBtn);
        }

        if (item.HasScreenshots)
        {
            var shotsBtn = new Button
            {
                Content = $"预览截图 ({item.Screenshots.Count})",
                MinHeight = 32,
                Padding = new Thickness(10, 4, 10, 4),
                Style = ResStyle("BiliSubtleButtonStyle")
            };
            shotsBtn.Click += (_, _) => OpenGallery(item.Screenshots, 0);
            actions.Children.Add(shotsBtn);
        }

        if (actions.Children.Count > 0) info.Children.Add(actions);

        root.Children.Add(info);
        card.Child = root;
        return card;
    }

    private Border BuildAudioPackCard(XteamAudioPack pack)
    {
        var wrap = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        foreach (var tr in pack.Tracks)
        {
            var track = tr;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = "▶",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ResBrush("BiliAccentTextBrush")
            });
            row.Children.Add(new TextBlock
            {
                Text = track.Title,
                FontSize = 12.5,
                Foreground = ResBrush("BiliTextPrimaryBrush")
            });
            var btn = new Button
            {
                Content = row,
                Padding = new Thickness(12, 8, 12, 8),
                MinHeight = 36,
                Style = ResStyle("BiliSubtleButtonStyle")
            };
            btn.Click += (_, _) => PlayAudioTrack(track);
            wrap.Children.Add(btn);
        }

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = pack.Name,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = ResBrush("BiliTextPrimaryBrush")
        });
        stack.Children.Add(wrap);

        return new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
            Background = ResBrush("BiliCardBackgroundBrush"),
            BorderBrush = ResBrush("BiliCardBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private Border BuildLinkCard(XteamLinkItem link)
    {
        var headRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        headRow.Children.Add(new TextBlock { Text = "★", Foreground = ResBrush("BiliAccentTextBrush") });
        headRow.Children.Add(new TextBlock
        {
            Text = link.Name,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = ResBrush("BiliTextPrimaryBrush")
        });
        if (!string.IsNullOrEmpty(link.Hint))
        {
            headRow.Children.Add(new TextBlock
            {
                Text = link.Hint,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ResBrush("BiliTextTertiaryBrush")
            });
        }

        var left = new StackPanel { Spacing = 4 };
        left.Children.Add(headRow);
        if (!string.IsNullOrEmpty(link.Description))
        {
            left.Children.Add(new TextBlock
            {
                Text = link.Description,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("BiliTextSecondaryBrush")
            });
        }

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var openHint = new TextBlock
        {
            Text = "打开 ↗",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("BiliAccentTextBrush")
        };
        Grid.SetColumn(openHint, 1);
        grid.Children.Add(openHint);

        var card = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(10),
            Background = ResBrush("BiliCardBackgroundBrush"),
            BorderBrush = ResBrush("BiliCardBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card.Tapped += (_, _) =>
        {
            if (long.TryParse(link.BiliUid, out var uid) && uid > 0)
                AppShell.OpenUserSpace(uid, link.Name);
            else if (!string.IsNullOrEmpty(link.Url))
                HandleUrlAction(link.Url, link.Name);
        };
        return card;
    }

    private static Border BuildAboutCard(XteamAboutSection sec)
    {
        var stack = new StackPanel { Spacing = 6 };
        if (!string.IsNullOrEmpty(sec.Heading))
        {
            stack.Children.Add(new TextBlock
            {
                Text = sec.Heading,
                FontSize = 14.5,
                FontWeight = FontWeights.Bold,
                Foreground = ResBrush("BiliTextPrimaryBrush")
            });
        }
        foreach (var p in sec.Paragraphs)
        {
            stack.Children.Add(new TextBlock
            {
                Text = p,
                FontSize = 13,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("BiliTextSecondaryBrush")
            });
        }
        foreach (var b in sec.Bullets)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "• " + b,
                FontSize = 12.5,
                Margin = new Thickness(4, 0, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("BiliTextSecondaryBrush")
            });
        }

        return new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
            Background = ResBrush("BiliCardBackgroundBrush"),
            BorderBrush = ResBrush("BiliCardBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private static Border MakePill(string text, bool isAccent) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(8, 2, 8, 2),
        Background = ResBrush(isAccent ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush"),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ResBrush(isAccent ? "BiliAccentTextBrush" : "BiliTextSecondaryBrush")
        }
    };

    internal static bool IsPlayableGameUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        url.StartsWith(XteamService.BaseUrl + "/play/", StringComparison.OrdinalIgnoreCase);

    internal static bool TryRouteBiliUrl(string? url, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var bvid = UrlParser.ExtractBvid(url);
        if (!string.IsNullOrEmpty(bvid))
        {
            AppShell.OpenBvid(bvid, title);
            return true;
        }
        var cvId = UrlParser.ExtractArticleId(url);
        var opusId = UrlParser.ExtractOpusId(url);
        if (!string.IsNullOrEmpty(cvId) || !string.IsNullOrEmpty(opusId))
        {
            AppShell.OpenArticle(!string.IsNullOrEmpty(cvId) ? cvId! : opusId!, title);
            return true;
        }
        var uidStr = XteamService.ExtractBiliUid(url);
        if (long.TryParse(uidStr, out var uid) && uid > 0)
        {
            AppShell.OpenUserSpace(uid, title);
            return true;
        }
        return false;
    }

    private void HandleUrlAction(string url, string title, XteamProjectItem? sourceItem = null) =>
        _ = HandleUrlActionAsync(url, title, sourceItem);

    private async Task HandleUrlActionAsync(string url, string title, XteamProjectItem? sourceItem = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        // 1. 站内作品/同人详情页 -> 原生详情遮罩
        if (url.StartsWith(XteamService.BaseUrl + "/works/", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith(XteamService.BaseUrl + "/picks/", StringComparison.OrdinalIgnoreCase))
        {
            await ShowDetailAsync(url, sourceItem);
            return;
        }

        // 2. 站内「关于/开发日志」锚点 -> 切换到友链与关于页签
        if (url.Equals(XteamService.BaseUrl + "/about", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith(XteamService.BaseUrl + "/about/", StringComparison.OrdinalIgnoreCase))
        {
            DetailOverlay.Visibility = Visibility.Collapsed;
            TabLinks.IsChecked = true;
            return;
        }

        // 3. 站内 Web 游戏 (/play/...) -> 在页面内嵌游戏运行台直接打开
        if (IsPlayableGameUrl(url))
        {
            await OpenEmbeddedGameAsync(url, sourceItem?.Title ?? title);
            return;
        }

        // 4. B 站原生链接（BV 视频 / 专栏 / Opus / UP 主空间）-> 路由到原生播放器或页面
        if (TryRouteBiliUrl(url, title))
            return;

        // 5. b23.tv 短链 -> 先解析真实重定向地址
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = await XteamService.Instance.ResolveShortLinkAsync(url);
            if (!string.IsNullOrEmpty(resolved) && TryRouteBiliUrl(resolved, title))
                return;
        }

        AppShell.OpenBrowser(url, title);
    }

    private void OpenAuthor(string uidStr, string url, string name)
    {
        if (long.TryParse(uidStr, out var uid) && uid > 0)
        {
            AppShell.OpenUserSpace(uid, name);
            return;
        }
        if (!string.IsNullOrEmpty(url))
            _ = OpenAuthorUrlAsync(url, name);
    }

    private async Task OpenAuthorUrlAsync(string url, string name)
    {
        if (TryRouteBiliUrl(url, name)) return;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = await XteamService.Instance.ResolveShortLinkAsync(url);
            if (!string.IsNullOrEmpty(resolved) && TryRouteBiliUrl(resolved, name))
                return;
        }
        AppShell.OpenBrowser(url, string.IsNullOrEmpty(name) ? "创作者主页" : name);
    }

    // ---------- 原生内嵌同人游戏运行台 ----------

    private async Task OpenEmbeddedGameAsync(string url, string title)
    {
        StopAudioPlayback();
        AudioPlayerBar.Visibility = Visibility.Collapsed;

        _currentGameUrl = url;
        _currentGameTitle = string.IsNullOrWhiteSpace(title) ? "星创组同人游戏" : title;
        GameRunnerTitleText.Text = _currentGameTitle;
        var launchGen = ++_gameLaunchGen;
        GameRunnerStatusText.Text = $"正在启动《{_currentGameTitle}》…";
        GameLoadingRing.IsActive = true;
        GameRunnerLoading.Visibility = Visibility.Visible;
        GameWebView.Visibility = Visibility.Collapsed;
        GameRunnerOverlay.Visibility = Visibility.Visible;

        try
        {
            if (!_gameWebViewInitialized)
            {
                if (_gameWebViewInitializing) return;
                _gameWebViewInitializing = true;
                try
                {
                    if (GameWebView.CoreWebView2 == null)
                        await GameWebView.EnsureCoreWebView2Async();
                    if (_popped)
                    {
                        try { GameWebView.Close(); } catch { }
                        return;
                    }
                    if (GameWebView.CoreWebView2 != null)
                    {
                        GameWebView.CoreWebView2.Profile.PreferredColorScheme =
                            WinUiThemeManager.IsDark ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
                        GameWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                        GameWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                        GameWebView.CoreWebView2.NavigationCompleted -= OnGameNavigationCompleted;
                        GameWebView.CoreWebView2.NewWindowRequested -= OnGameNewWindowRequested;
                        GameWebView.CoreWebView2.NavigationCompleted += OnGameNavigationCompleted;
                        GameWebView.CoreWebView2.NewWindowRequested += OnGameNewWindowRequested;
                    }
                    _gameWebViewInitialized = true;
                }
                finally { _gameWebViewInitializing = false; }
            }
            // 若等待 WebView2 初始化期间用户已关闭弹层/离开页面或已点开另一款游戏，改用最新目标或直接放弃，防止后台静默出声
            if (_popped || GameRunnerOverlay.Visibility != Visibility.Visible) return;
            var targetUrl = launchGen == _gameLaunchGen ? url : _currentGameUrl;
            if (!string.IsNullOrWhiteSpace(targetUrl))
                GameWebView.CoreWebView2?.Navigate(targetUrl);
        }
        catch (Exception ex)
        {
            GameLoadingRing.IsActive = false;
            GameRunnerOverlay.Visibility = Visibility.Collapsed;
            AppShell.ShowToast("内嵌游戏加载失败：" + ex.Message);
        }
    }

    private void OnGameNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (GameRunnerOverlay.Visibility != Visibility.Visible) return;
        GameLoadingRing.IsActive = false;
        GameRunnerLoading.Visibility = Visibility.Collapsed;
        GameWebView.Visibility = Visibility.Visible;
        GameWebView.Focus(FocusState.Programmatic);
    }

    private void OnGameNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrEmpty(e.Uri))
            HandleUrlAction(e.Uri, _currentGameTitle);
    }

    private void CloseEmbeddedGame(bool disposeWebView)
    {
        _gameLaunchGen++;
        GameLoadingRing.IsActive = false;
        GameRunnerOverlay.Visibility = Visibility.Collapsed;
        GameWebView.Visibility = Visibility.Collapsed;

        try
        {
            if (_gameWebViewInitialized && GameWebView.CoreWebView2 != null)
                GameWebView.CoreWebView2.Navigate("about:blank");
        }
        catch { }

        if (disposeWebView && (_gameWebViewInitialized || GameWebView.CoreWebView2 != null))
        {
            _gameWebViewInitialized = false;
            try
            {
                if (GameWebView.CoreWebView2 != null)
                {
                    GameWebView.CoreWebView2.NavigationCompleted -= OnGameNavigationCompleted;
                    GameWebView.CoreWebView2.NewWindowRequested -= OnGameNewWindowRequested;
                }
            }
            catch { }
            try { GameWebView.Close(); } catch { }
        }
    }

    public bool TryStepBack()
    {
        if (ScreenshotGallery.Visibility == Visibility.Visible)
        {
            ScreenshotGallery.Visibility = Visibility.Collapsed;
            return true;
        }
        if (GameRunnerOverlay.Visibility == Visibility.Visible)
        {
            CloseEmbeddedGame(disposeWebView: false);
            return true;
        }
        if (DetailOverlay.Visibility == Visibility.Visible)
        {
            DetailOverlay.Visibility = Visibility.Collapsed;
            return true;
        }
        return false;
    }

    private void OnCloseGameClick(object sender, RoutedEventArgs e) => CloseEmbeddedGame(disposeWebView: false);

    private void OnReloadGameClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentGameUrl))
            _ = OpenEmbeddedGameAsync(_currentGameUrl, _currentGameTitle);
    }

    private void OnPopoutGameClick(object sender, RoutedEventArgs e)
    {
        var url = _currentGameUrl;
        var title = _currentGameTitle;
        CloseEmbeddedGame(disposeWebView: false);
        if (!string.IsNullOrEmpty(url))
            AppShell.OpenBrowser(url, title);
    }

    // ---------- 原生作品详情遮罩 ----------

    private async Task ShowDetailAsync(string url, XteamProjectItem? fallbackItem)
    {
        var gen = ++_detailGen;
        DetailOverlay.Visibility = Visibility.Visible;
        DetailLoading.Visibility = Visibility.Visible;
        DetailLoading.IsActive = true;
        DetailCard.Visibility = Visibility.Collapsed;
        DetailScroll.ChangeView(null, 0, null, disableAnimation: true);
        _currentDetail = null;

        var (ok, err, detail) = await XteamService.Instance.LoadDetailAsync(url);
        if (gen != _detailGen || DetailOverlay.Visibility != Visibility.Visible) return;
        DetailLoading.IsActive = false;
        DetailLoading.Visibility = Visibility.Collapsed;

        if (!ok || detail == null)
        {
            DetailOverlay.Visibility = Visibility.Collapsed;
            AppShell.ShowToast(string.IsNullOrWhiteSpace(err) ? "详情解析失败，已改用网页打开" : err);
            AppShell.OpenBrowser(url, fallbackItem?.Title ?? "星创组详情");
            return;
        }

        _currentDetail = detail;
        DetailStatusText.Text = string.IsNullOrEmpty(detail.StatusText)
            ? (string.IsNullOrEmpty(detail.BreadcrumbCategory) ? "星创组档案" : detail.BreadcrumbCategory)
            : detail.StatusText;
        DetailDateText.Text = detail.DateText;
        DetailTitleText.Text = string.IsNullOrEmpty(detail.Title) ? (fallbackItem?.Title ?? "") : detail.Title;
        DetailSubtitleText.Text = string.IsNullOrEmpty(detail.Subtitle) ? (fallbackItem?.SubTitle ?? "") : detail.Subtitle;
        DetailSubtitleText.Visibility = string.IsNullOrEmpty(DetailSubtitleText.Text) ? Visibility.Collapsed : Visibility.Visible;

        if (!string.IsNullOrEmpty(detail.AuthorName))
        {
            BtnDetailAuthor.Visibility = Visibility.Visible;
            BtnDetailAuthor.Content = detail.HasBiliAuthor ? $"UP: {detail.AuthorName} ↗" : $"作者: {detail.AuthorName}";
        }
        else
        {
            BtnDetailAuthor.Visibility = Visibility.Collapsed;
        }

        DetailCoverImage.Source = null;
        var coverUrl = !string.IsNullOrEmpty(detail.CoverUrl) ? detail.CoverUrl : (fallbackItem?.CoverUrl ?? "");
        if (!string.IsNullOrEmpty(coverUrl))
        {
            WinUiImageCache.SetDecodeWidth(DetailCoverImage, 360);
            WinUiImageCache.SetUrl(DetailCoverImage, coverUrl);
        }

        DetailActionsPanel.Children.Clear();
        foreach (var act in detail.Actions)
        {
            var actUrl = act.Url;
            var actLabel = act.Label;
            var btn = new Button
            {
                Content = actLabel,
                MinHeight = 32,
                Padding = new Thickness(12, 4, 12, 4),
                Style = ResStyle(act.IsPrimary ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle")
            };
            btn.Click += (_, _) => HandleUrlAction(actUrl, $"{DetailTitleText.Text} - {actLabel}");
            DetailActionsPanel.Children.Add(btn);
        }

        var originBtn = new Button
        {
            Content = "网页查看 ↗",
            MinHeight = 32,
            Padding = new Thickness(12, 4, 12, 4),
            Style = ResStyle("BiliSubtleButtonStyle")
        };
        originBtn.Click += (_, _) => AppShell.OpenBrowser(detail.Url, DetailTitleText.Text);
        DetailActionsPanel.Children.Add(originBtn);

        var paragraphs = detail.Paragraphs.Count > 0
            ? detail.Paragraphs
            : (!string.IsNullOrEmpty(fallbackItem?.Description) ? new List<string> { fallbackItem.Description } : new List<string>());
        DetailParagraphsPanel.Children.Clear();
        foreach (var p in paragraphs)
        {
            DetailParagraphsPanel.Children.Add(new TextBlock
            {
                Text = p,
                FontSize = 13.5,
                LineHeight = 22,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResBrush("BiliTextPrimaryBrush")
            });
        }

        var shots = detail.Screenshots.Count > 0 ? detail.Screenshots : (fallbackItem?.Screenshots ?? new List<string>());
        DetailGalleryHeader.Visibility = shots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailScreenshotsPanel.Children.Clear();
        for (var i = 0; i < shots.Count; i++)
        {
            var shotUrl = shots[i];
            var idx = i;
            var img = new Image { Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(img, 440);
            WinUiImageCache.SetUrl(img, shotUrl);
            var thumb = new Border
            {
                Width = 220,
                Height = 124,
                CornerRadius = new CornerRadius(8),
                Background = ResBrush("BiliPlaceholderBrush"),
                Child = img
            };
            thumb.Tapped += (_, _) => OpenGallery(shots, idx);
            DetailScreenshotsPanel.Children.Add(thumb);
        }

        DetailCard.Visibility = Visibility.Visible;
    }

    private void OnCloseDetailClick(object sender, RoutedEventArgs e) => DetailOverlay.Visibility = Visibility.Collapsed;

    private void OnDetailAuthorClick(object sender, RoutedEventArgs e)
    {
        if (_currentDetail == null) return;
        OpenAuthor(_currentDetail.AuthorUid, _currentDetail.AuthorUrl, _currentDetail.AuthorName);
    }

    private void OpenGallery(IReadOnlyList<string> urls, int index)
    {
        if (urls.Count == 0) return;
        ScreenshotGallery.SetInline(false);
        ScreenshotGallery.Visibility = Visibility.Visible;
        _ = ScreenshotGallery.OpenAsync(urls, index);
    }

    // ---------- 原生 OST 音频试听（libmpv 纯音频，零解码器限制） ----------

    private void EnsureAudioPlayer()
    {
        if (_audioPlayer != null) return;
        _audioPlayer = new LibMpvAudioPlayer();
        _audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _audioTimer.Tick += (_, _) => UpdateAudioUi();
    }

    private void PlayAudioTrack(XteamAudioTrack track)
    {
        if (string.IsNullOrEmpty(track.Url)) return;
        try
        {
            EnsureAudioPlayer();
            if (_audioPlayer == null) return;

            _audioPlayer.PlayUrl(track.Url, XteamService.BaseUrl + "/");
            AudioTrackTitle.Text = track.Title;
            AudioPackName.Text = track.Pack;
            AudioTimeText.Text = "00:00 / 00:00";
            AudioProgressSlider.Value = 0;
            BtnAudioToggle.Content = "❚❚";
            AudioPlayerBar.Visibility = Visibility.Visible;
            _audioTimer?.Start();
        }
        catch (Exception ex)
        {
            AppShell.ShowToast("音频播放失败：" + ex.Message);
        }
    }

    private void OnAudioToggleClick(object sender, RoutedEventArgs e)
    {
        if (_audioPlayer == null) return;
        if (_audioPlayer.IsPlaying)
        {
            _audioPlayer.Pause();
            BtnAudioToggle.Content = "▶";
        }
        else
        {
            _audioPlayer.Resume();
            BtnAudioToggle.Content = "❚❚";
        }
    }

    private void OnAudioSeekEnd(object sender, PointerRoutedEventArgs e)
    {
        _audioScrubbing = false;
        if (_audioPlayer == null) return;
        var ratio = Math.Clamp(AudioProgressSlider.Value / 100.0, 0, 1);
        _audioPlayer.SeekRatio(ratio);
    }

    private void OnAudioStopClick(object sender, RoutedEventArgs e)
    {
        StopAudioPlayback();
        AudioPlayerBar.Visibility = Visibility.Collapsed;
    }

    private void UpdateAudioUi()
    {
        if (_audioPlayer == null || _audioScrubbing) return;
        var (pos, dur, idle, paused) = _audioPlayer.GetState();
        if (idle)
        {
            BtnAudioToggle.Content = "▶";
            if (dur > 0) AudioProgressSlider.Value = 100;
            _audioTimer?.Stop();
            return;
        }
        BtnAudioToggle.Content = paused ? "▶" : "❚❚";
        if (dur > 0)
        {
            AudioProgressSlider.Value = Math.Clamp(pos * 100.0 / dur, 0, 100);
            var curTs = TimeSpan.FromSeconds(pos);
            var lenTs = TimeSpan.FromSeconds(dur);
            AudioTimeText.Text = $"{curTs:mm\\:ss} / {lenTs:mm\\:ss}";
        }
    }

    private void StopAudioPlayback()
    {
        _audioTimer?.Stop();
        try { _audioPlayer?.Stop(); } catch { }
    }

    private void DisposeAudioPlayer()
    {
        StopAudioPlayback();
        _audioScrubbing = false;
        if (AudioPlayerBar != null) AudioPlayerBar.Visibility = Visibility.Collapsed;
        if (BtnAudioToggle != null) BtnAudioToggle.Content = "▶";
        if (_audioPlayer != null)
        {
            var player = _audioPlayer;
            _audioPlayer = null;
            try { player.DisposeInBackground(); } catch { }
        }
    }

    private static Brush? ResBrush(string key) => Application.Current.Resources[key] as Brush;
    private static Style? ResStyle(string key) => Application.Current.Resources[key] as Style;
}
