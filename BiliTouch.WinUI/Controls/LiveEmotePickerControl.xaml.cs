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
/// 直播间完整表情选择器（对齐评论区 EmotePickerControl 品质）：
/// 接入 /xlive/web-ucenter/v2/emoticon/GetEmoticons，支持：
/// - 通用文字小表情（点击插入输入框 [花]/[dog] 与文字混排发送）
/// - 通用大表情 / 房间专属 / 粉丝团 / 大航海 / 收藏集装扮大表情（点击直接以 dm_type=1 发送贴纸弹幕）
/// - 未解锁表情灰度提示与原因说明
/// </summary>
public sealed partial class LiveEmotePickerControl : UserControl
{
    private List<LiveEmotePackage> _allPackages = new();
    private LiveEmotePackage? _selectedPackage;
    private string _category = "all";
    private bool _loading;
    private bool _loadedOnce;
    private long _loadedRoomId;
    private string _loadedAccountKey = "";

    public event Action<LiveEmoteItem>? InlineEmoteSelected;
    public event Action<LiveEmoteItem>? StickerEmoteSelected;

    public LiveEmotePickerControl()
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

    public async Task EnsureLoadedAsync(long roomId, bool forceRefresh = false)
    {
        if (roomId <= 0) return;
        var accKey = CoreSvc.Session.HasLogin ? (CoreSvc.Session.Current.DedeUserID ?? "login") : "";
        if (_loading) return;
        if (_loadedOnce && !forceRefresh && _loadedRoomId == roomId && _loadedAccountKey == accKey && _allPackages.Count > 0)
            return;

        _loading = true;
        _loadedRoomId = roomId;
        BtnRefresh.IsEnabled = false;
        StatusHost.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        StatusText.Text = "正在加载直播表情与收藏集…";
        EmoteWrap.Children.Clear();

        try
        {
            var (ok, err, packages) = await CoreSvc.Api.GetLiveEmoticonsAsync(roomId, forceRefresh);
            _loadedOnce = true;
            _loadedAccountKey = accKey;
            _allPackages = packages ?? new List<LiveEmotePackage>();
            LoadingRing.IsActive = false;

            if (!ok || _allPackages.Count == 0)
            {
                StatusHost.Visibility = Visibility.Visible;
                StatusText.Text = string.IsNullOrWhiteSpace(err) ? "暂无可用直播表情" : err;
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

    private IEnumerable<LiveEmotePackage> FilteredPackages() => _category switch
    {
        "room" => _allPackages.Where(p => p.IsRoomExclusive),
        "suite" => _allPackages.Where(p => p.IsCollection),
        "official" => _allPackages.Where(p => p.PkgType == 1 && !p.IsCollection),
        "inline" => _allPackages.Where(p => p.IsInlinePackage),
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
            StatusText.Text = _category switch
            {
                "room" => "当前直播间暂无房间专属表情",
                "suite" => CoreSvc.Session.HasLogin ? "当前账号暂未解锁可用的直播收藏集 / 装扮表情" : "登录后可查看已购买的收藏集直播表情",
                _ => "该分类下暂无表情"
            };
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
                Opacity = pkg.Unlocked ? 1.0 : 0.72,
                Style = isSelected ? accentStyle : subtleStyle
            };
            var tagText = pkg.IsRoomExclusive ? "（房间专属）"
                : pkg.IsCollection ? "（收藏集/装扮）"
                : pkg.IsInlinePackage ? "（文字小表情）" : "";
            ToolTipService.SetToolTip(btn, pkg.PkgName + tagText + (pkg.Unlocked ? "" : "（部分/暂未解锁）"));

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(pkg.CoverUrl))
            {
                var icon = new Image { Width = 20, Height = 20, Stretch = Stretch.Uniform };
                WinUiImageCache.SetDecodeWidth(icon, 64);
                WinUiImageCache.SetUrl(icon, pkg.CoverUrl);
                row.Children.Add(icon);
            }
            var prefix = pkg.IsCollection ? "✦ " : pkg.IsRoomExclusive ? "★ " : "";
            row.Children.Add(new TextBlock
            {
                Text = prefix + pkg.PkgName,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 96,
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
        PackageTitleText.Text = pkg.IsCollection
            ? $"收藏集 · {pkg.PkgName}"
            : pkg.IsRoomExclusive
                ? $"房间专属 · {pkg.PkgName}"
                : pkg.PkgName;
        FooterHint.Text = pkg.IsInlinePackage
            ? $"点击插入输入框 · {pkg.Emotes.Count} 个"
            : $"点击直接发送 · {pkg.Emotes.Count} 个";

        var subtleStyle = Application.Current.Resources["BiliSubtleButtonStyle"] as Style;
        foreach (var item in pkg.Emotes)
        {
            var isInline = item.IsInlineText;
            var tileW = isInline ? 40 : 64;
            var tileH = isInline ? 40 : 64;
            var imgSide = isInline ? 28 : 48;

            var tile = new Button
            {
                Padding = new Thickness(4),
                MinWidth = tileW,
                MinHeight = tileH,
                Width = tileW,
                Height = tileH,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Opacity = item.Unlocked ? 1.0 : 0.42,
                Style = subtleStyle
            };

            var tip = item.DisplayLabel;
            if (!item.Unlocked)
                tip += string.IsNullOrWhiteSpace(item.UnlockShowText) ? "（未解锁）" : $"（{item.UnlockShowText}）";
            else
                tip += isInline ? " · 点击插入输入框" : " · 点击直接发送";
            ToolTipService.SetToolTip(tile, tip);

            if (!string.IsNullOrEmpty(item.Url))
            {
                var img = new Image { Width = imgSide, Height = imgSide, Stretch = Stretch.Uniform };
                var isGif = item.IsDynamic || item.Url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
                WinUiImageCache.SetDecodeWidth(img, isGif ? 0 : 128);
                WinUiImageCache.SetUrl(img, item.Url);
                tile.Content = img;
            }
            else
            {
                tile.Content = new TextBlock { Text = item.Emoji, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            }

            var captured = item;
            tile.Click += (_, _) =>
            {
                if (!captured.Unlocked)
                {
                    var reason = string.IsNullOrWhiteSpace(captured.UnlockShowText)
                        ? $"暂未解锁表情「{captured.DisplayLabel}」"
                        : captured.UnlockShowText;
                    AppShell.ShowToast(reason);
                    return;
                }
                if (captured.IsInlineText)
                    InlineEmoteSelected?.Invoke(captured);
                else
                    StickerEmoteSelected?.Invoke(captured);
            };
            EmoteWrap.Children.Add(tile);
        }
    }

    private void OnCategoryChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _category = ReferenceEquals(sender, CatRoom) ? "room"
            : ReferenceEquals(sender, CatSuite) ? "suite"
            : ReferenceEquals(sender, CatOfficial) ? "official"
            : ReferenceEquals(sender, CatInline) ? "inline"
            : "all";
        RebuildPackageStrip();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_loadedRoomId > 0) _ = EnsureLoadedAsync(_loadedRoomId, forceRefresh: true);
    }
}
