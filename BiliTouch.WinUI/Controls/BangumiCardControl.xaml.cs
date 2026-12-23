using System;
using System.IO;
using System.Numerics;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class BangumiCardControl : UserControl
{
    public static readonly DependencyProperty ItemProperty =
        DependencyProperty.Register(nameof(Item), typeof(BangumiItem), typeof(BangumiCardControl),
            new PropertyMetadata(null, OnItemChanged));

    private double _explicitCoverHeight;
    private readonly Func<bool> _suppressTapAfterHold;

    public BangumiItem? Item
    {
        get => (BangumiItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public double CoverHeight
    {
        get => _explicitCoverHeight > 0 ? _explicitCoverHeight : PosterHost.Height;
        set
        {
            _explicitCoverHeight = value;
            if (value > 40 && Math.Abs(PosterHost.Height - value) > 0.5)
            {
                PosterHost.Height = value;
                UpdatePosterCenterPoint();
            }
        }
    }

    public BangumiCardControl()
    {
        using var loadScope = new BiliTouch.WinUI.Helpers.CardLoadScope();
        InitializeComponent();
        DataContextChanged += (_, args) =>
        {
            if (args.NewValue is BangumiItem bi && !ReferenceEquals(Item, bi))
                Item = bi;
        };
        _suppressTapAfterHold = VideoCardContextMenuHelper.AttachGesture(
            RootPanel,
            ShowContextMenu,
            onBeforeShow: ResetPress);
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BangumiCardControl c) c.BindItem(e.NewValue as BangumiItem);
    }

    private void BindItem(BangumiItem? item)
    {
        ResetPress();
        PosterImg.Scale = Vector3.One;
        BadgeBorder.Opacity = 1;
        TypeBadge.Opacity = 1;
        SubBadge.Opacity = 1;
        TitleText.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;

        if (item == null)
        {
            TitleText.Text = "";
            SubText.Text = "";
            WinUiImageCache.SetUrl(PosterImg, "");
            PosterImg.Source = null;
            return;
        }

        TitleText.Text = item.Title;
        ToolTipService.SetToolTip(TitleText, item.Title);

        TypeText.Text = item.SeasonTypeText;

        SubBadgeText.Text = item.CardSubText;
        SubBadge.Visibility = !string.IsNullOrEmpty(item.CardSubText) ? Visibility.Visible : Visibility.Collapsed;

        var subLine = !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle : item.CardSubText;
        SubText.Text = subLine;
        SubText.Visibility = !string.IsNullOrEmpty(subLine) ? Visibility.Visible : Visibility.Collapsed;

        WinUiImageCache.SetDecodeWidth(PosterImg, 360);
        WinUiImageCache.SetUrl(PosterImg, item.Cover);

        if (!string.IsNullOrWhiteSpace(item.Badge))
        {
            BadgeText.Text = item.Badge;
            if (WinUiThemeManager.TryParseHex(item.BadgeColor, out var c))
                BadgeBorder.Background = new SolidColorBrush(c);
            else
                BadgeBorder.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFB, 0x72, 0x99));
            BadgeBorder.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPosterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 32)
        {
            if (_explicitCoverHeight <= 0)
            {
                var h = Math.Round(e.NewSize.Width / 0.75);
                if (Math.Abs(PosterHost.Height - h) > 0.5) PosterHost.Height = h;
            }
            UpdatePosterCenterPoint();
        }
    }

    private void UpdatePosterCenterPoint()
    {
        var w = PosterHost.ActualWidth;
        var h = double.IsFinite(PosterHost.Height) && PosterHost.Height > 0 ? PosterHost.Height : PosterHost.ActualHeight;
        if (w > 0 && h > 0)
            PosterImg.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.5), 0f);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
        UpdatePosterCenterPoint();
        PosterImg.Scale = new Vector3(1.04f, 1.04f, 1f);
        BadgeBorder.Opacity = 0;
        TypeBadge.Opacity = 0;
        SubBadge.Opacity = 0;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ResetPress();
        PosterImg.Scale = Vector3.One;
        BadgeBorder.Opacity = 1;
        TypeBadge.Opacity = 1;
        SubBadge.Opacity = 1;
    }

    private bool _pressed;

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) return;
        _pressed = true;
        SpringMotion.CardScale(RootPanel, pressed: true);
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        SpringMotion.CardScale(RootPanel);
    }

    private void OnCardPointerCanceled(object sender, PointerRoutedEventArgs e) => ResetPress();

    private void ResetPress()
    {
        if (!_pressed) return;
        _pressed = false;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootPanel).Scale = Vector3.One;
    }

    private void OnTitlePointerEntered(object sender, PointerRoutedEventArgs e) =>
        TitleText.Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush;

    private void OnTitlePointerExited(object sender, PointerRoutedEventArgs e) =>
        TitleText.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (WinUiHorizontalSwipe.ShouldSuppressTap || _suppressTapAfterHold())
        {
            e.Handled = true;
            return;
        }
        if (Item != null && Item.SeasonId > 0)
            AppShell.OpenBangumi(Item.SeasonId);
    }

    private void ShowContextMenu(FrameworkElement anchor, Point? position)
    {
        var item = Item;
        if (item == null || anchor.XamlRoot == null) return;

        var flyout = new MenuFlyout();

        var miPreview = new MenuFlyoutItem { Text = "预览封面", Icon = new FontIcon { Glyph = "\uE8B9" } };
        miPreview.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(item.Cover)) AppShell.OpenImagePreview(item.Cover);
        };
        flyout.Items.Add(miPreview);

        var miDownload = new MenuFlyoutItem { Text = "下载封面到本地", Icon = new FontIcon { Glyph = "\uE896" } };
        miDownload.Click += async (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(item.Cover)) return;
                var cached = await WinUiImageCache.EnsureCachedAsync(WinUiImageCache.NormalizeBiliImageUrl(item.Cover, 0));
                if (cached == null) { AppShell.ShowToast("封面下载失败"); return; }
                var destDir = AppPaths.DownloadDir;
                Directory.CreateDirectory(destDir);
                var ext = Path.GetExtension(cached);
                var file = Path.Combine(destDir, $"bangumi_{item.SeasonId}_{DateTime.Now:yyyyMMddHHmmss}{ext}");
                File.Copy(cached, file, overwrite: true);
                AppShell.ShowToast($"封面已保存至 {Path.GetFileName(file)}");
            }
            catch (Exception ex)
            {
                CoreHost.ReportError(ex);
                AppShell.ShowToast($"封面保存失败：{ex.Message}");
            }
        };
        flyout.Items.Add(miDownload);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var miOpenBrowser = new MenuFlyoutItem { Text = "在浏览器中打开", Icon = new FontIcon { Glyph = "\uE8A7" } };
        miOpenBrowser.Click += (_, _) =>
        {
            var url = !string.IsNullOrWhiteSpace(item.Url)
                ? item.Url
                : $"https://www.bilibili.com/bangumi/play/ss{item.SeasonId}";
            if (!LinkLauncher.OpenInSystemBrowser(url))
                AppShell.ShowToast("无法打开浏览器：链接无效或协议不受支持");
        };
        flyout.Items.Add(miOpenBrowser);

        if (position.HasValue && double.IsFinite(position.Value.X) && double.IsFinite(position.Value.Y))
            flyout.ShowAt(anchor, new FlyoutShowOptions { Position = position.Value });
        else
            flyout.ShowAt(PosterHost);
    }
}
