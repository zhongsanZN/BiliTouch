using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Views/Controls/EmotePickerPanel.xaml/.cs：
/// 完整拉取 B 站账号表情与已解锁/未解锁收藏集表情包，支持 全部/收藏集/小黄脸/颜文字 分类切换。
/// </summary>
public sealed partial class EmotePickerControl : UserControl
{
    private List<EmotePackage> _allPackages = new();
    private EmotePackage? _selectedPackage;
    private string _category = "all";
    private bool _loading;
    private bool _loadedOnce;
    private string _loadedAccountKey = "";

    public event Action<EmoteEntry>? EmoteSelected;

    public EmotePickerControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            CoreSvc.Session.AccountChanged -= OnAccountChanged;
            CoreSvc.Session.AccountChanged += OnAccountChanged;
        };
        Unloaded += (_, _) => CoreSvc.Session.AccountChanged -= OnAccountChanged;
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _loadedOnce = false;
            _allPackages.Clear();
            _selectedPackage = null;
            PackageStrip.Children.Clear();
            EmoteWrap.Children.Clear();
        });
    }

    public async Task EnsureLoadedAsync(bool forceRefresh = false)
    {
        var accKey = CoreSvc.Session.HasLogin ? (CoreSvc.Session.Current.DedeUserID ?? "login") : "";
        if (_loading) return;
        if (_loadedOnce && !forceRefresh && _loadedAccountKey == accKey && _allPackages.Count > 0) return;

        _loading = true;
        BtnRefresh.IsEnabled = false;
        StatusHost.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        StatusText.Text = "正在加载表情与收藏集…";
        EmoteWrap.Children.Clear();

        try
        {
            var (ok, err, packages) = await CoreSvc.Api.GetReplyEmotePanelAsync("reply", forceRefresh);
            _loadedOnce = true;
            _loadedAccountKey = accKey;
            _allPackages = packages ?? new List<EmotePackage>();
            LoadingRing.IsActive = false;

            if (!ok || _allPackages.Count == 0)
            {
                StatusHost.Visibility = Visibility.Visible;
                StatusText.Text = string.IsNullOrWhiteSpace(err) ? "暂无可用表情" : err;
                PackageStrip.Children.Clear();
                PackageTitleText.Text = "";
                FooterHint.Text = "";
                return;
            }

            RebuildPackageStrip();
        }
        finally
        {
            _loading = false;
            LoadingRing.IsActive = false;
            BtnRefresh.IsEnabled = true;
        }
    }

    private IEnumerable<EmotePackage> FilteredPackages() => _category switch
    {
        "suite" => _allPackages.Where(p => p.Type == 3),
        "basic" => _allPackages.Where(p => p.Type == 1 || p.Type == 2),
        "kaomoji" => _allPackages.Where(p => p.Type == 4),
        _ => _allPackages
    };

    private void RebuildPackageStrip()
    {
        PackageStrip.Children.Clear();
        var visible = FilteredPackages().ToList();
        if (visible.Count == 0)
        {
            EmoteWrap.Children.Clear();
            StatusHost.Visibility = Visibility.Visible;
            StatusText.Text = _category == "suite"
                ? (CoreSvc.Session.HasLogin ? "当前账号暂未解锁收藏集表情包" : "登录后可查看已购买的收藏集表情")
                : "该分类下暂无表情";
            PackageTitleText.Text = "";
            FooterHint.Text = "";
            return;
        }

        if (_selectedPackage == null || !visible.Contains(_selectedPackage))
            _selectedPackage = visible[0];

        var accentStyle = Application.Current.Resources["BiliAccentButtonStyle"] as Style;
        var subtleStyle = Application.Current.Resources["BiliSubtleButtonStyle"] as Style;

        foreach (var pkg in visible)
        {
            var isSelected = ReferenceEquals(pkg, _selectedPackage);
            var btn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                MinHeight = 32,
                Style = isSelected ? accentStyle : subtleStyle
            };
            ToolTipService.SetToolTip(btn, pkg.Text + (pkg.IsCollection ? "（收藏集）" : "") + (pkg.Unlocked ? "" : "（未解锁）"));

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(pkg.Url))
            {
                var icon = new Image { Width = 20, Height = 20, Stretch = Stretch.Uniform };
                WinUiImageCache.SetDecodeWidth(icon, 64);
                WinUiImageCache.SetUrl(icon, pkg.Url);
                row.Children.Add(icon);
            }
            row.Children.Add(new TextBlock
            {
                Text = pkg.IsCollection ? $"✦ {pkg.Text}" : pkg.Text,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 92,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            btn.Content = row;

            var captured = pkg;
            btn.Click += (_, _) =>
            {
                _selectedPackage = captured;
                RebuildPackageStrip();
            };
            PackageStrip.Children.Add(btn);
        }

        RenderSelectedPackage();
    }

    private void RenderSelectedPackage()
    {
        EmoteWrap.Children.Clear();
        var pkg = _selectedPackage;
        if (pkg == null) return;

        StatusHost.Visibility = Visibility.Collapsed;
        PackageTitleText.Text = pkg.IsCollection ? $"收藏集 · {pkg.Text}" : pkg.Text;
        FooterHint.Text = pkg.Unlocked ? $"{pkg.Emotes.Count} 个表情" : "未解锁（需拥有该装扮）";

        var subtleStyle = Application.Current.Resources["BiliSubtleButtonStyle"] as Style;
        var primaryTextBrush = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        var kaomojiFont = new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI");
        foreach (var entry in pkg.Emotes)
        {
            var isText = entry.IsTextOnly || pkg.Type == 4;
            var tile = new Button
            {
                Padding = isText ? new Thickness(10, 4, 10, 4) : new Thickness(4),
                MinWidth = isText ? 72 : (entry.Size >= 2 ? 52 : 38),
                MinHeight = isText ? 32 : (entry.Size >= 2 ? 52 : 38),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Opacity = entry.Unlocked ? 1.0 : 0.45,
                Style = subtleStyle
            };
            ToolTipService.SetToolTip(tile, entry.Text);

            if (isText)
            {
                tile.Content = new TextBlock
                {
                    Text = entry.Text,
                    FontSize = 12.5,
                    FontFamily = kaomojiFont,
                    Foreground = primaryTextBrush,
                    TextWrapping = TextWrapping.NoWrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                var dim = entry.Size >= 2 ? 42 : 28;
                var img = new Image { Width = dim, Height = dim, Stretch = Stretch.Uniform };
                var url = !string.IsNullOrEmpty(entry.GifUrl) ? entry.GifUrl : entry.Url;
                WinUiImageCache.SetDecodeWidth(img, url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? 0 : 120);
                WinUiImageCache.SetUrl(img, url);
                tile.Content = img;
            }

            var captured = entry;
            tile.Click += (_, _) =>
            {
                if (!captured.Unlocked)
                {
                    AppShell.ShowToast($"需要先在 B 站解锁收藏集「{pkg.Text}」");
                    return;
                }
                EmoteSelected?.Invoke(captured);
            };
            EmoteWrap.Children.Add(tile);
        }
    }

    public void SelectCategoryForAudit(string category)
    {
        _category = category;
        CatAll.IsChecked = category == "all";
        CatSuite.IsChecked = category == "suite";
        CatBasic.IsChecked = category == "basic";
        CatKaomoji.IsChecked = category == "kaomoji";
        RebuildPackageStrip();
    }

    private void OnCategoryChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _category = ReferenceEquals(sender, CatSuite) ? "suite"
            : ReferenceEquals(sender, CatBasic) ? "basic"
            : ReferenceEquals(sender, CatKaomoji) ? "kaomoji"
            : "all";
        RebuildPackageStrip();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = EnsureLoadedAsync(forceRefresh: true);
}
