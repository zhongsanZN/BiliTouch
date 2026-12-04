using System;
using System.IO;
using System.Numerics;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace BiliTouch.WinUI.Controls;

public sealed partial class VideoCardControl : UserControl
{
    public static readonly DependencyProperty ItemProperty =
        DependencyProperty.Register(nameof(Item), typeof(VideoItem), typeof(VideoCardControl),
            new PropertyMetadata(null, OnItemChanged));

    public static readonly DependencyProperty ExtraActionLabelProperty =
        DependencyProperty.Register(nameof(ExtraActionLabel), typeof(string), typeof(VideoCardControl), new PropertyMetadata(""));

    public static readonly DependencyProperty SelectableProperty =
        DependencyProperty.Register(nameof(Selectable), typeof(bool), typeof(VideoCardControl),
            new PropertyMetadata(false, OnSelectStateChanged));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(nameof(IsSelected), typeof(bool), typeof(VideoCardControl),
            new PropertyMetadata(false, OnSelectStateChanged));

    private double _explicitCoverHeight;

    public VideoItem? Item
    {
        get => (VideoItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public string ExtraActionLabel
    {
        get => (string)GetValue(ExtraActionLabelProperty);
        set => SetValue(ExtraActionLabelProperty, value);
    }

    public bool Selectable
    {
        get => (bool)GetValue(SelectableProperty);
        set => SetValue(SelectableProperty, value);
    }

    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public double CoverHeight
    {
        get => _explicitCoverHeight > 0 ? _explicitCoverHeight : CoverHost.Height;
        set
        {
            _explicitCoverHeight = value;
            if (value > 20 && Math.Abs(CoverHost.Height - value) > 0.5)
            {
                CoverHost.Height = value;
                UpdateCoverCenterPoint();
            }
        }
    }

    public event Action<VideoItem>? ExtraActionClicked;
    public event Action<VideoItem>? SelectionToggled;

    public VideoCardControl()
    {
        InitializeComponent();
        DataContextChanged += (_, args) =>
        {
            if (args.NewValue is VideoItem vi && !ReferenceEquals(Item, vi))
                Item = vi;
        };
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VideoCardControl card) card.BindItem(e.NewValue as VideoItem);
    }

    private static void OnSelectStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VideoCardControl card) card.UpdateSelectVisual();
    }

    private void UpdateSelectVisual()
    {
        SelectBubble.Visibility = Selectable ? Visibility.Visible : Visibility.Collapsed;
        SelectCheck.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        SelectBubble.Background = IsSelected
            ? Application.Current.Resources["BiliAccentBrush"] as Brush
            : new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0, 0, 0));
    }

    private void BindItem(VideoItem? item)
    {
        // 重置悬停态，避免虚拟化回收复用时残留缩放或透明度
        CoverImg.Scale = Vector3.One;
        StatsBadge.Opacity = 1;
        DurationBadge.Opacity = 1;
        TitleText.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        AuthorText.Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        if (!ReferenceEquals(FontFamily, WinUiThemeManager.CurrentFontFamily))
        {
            FontFamily = WinUiThemeManager.CurrentFontFamily;
            TitleText.FontFamily = WinUiThemeManager.CurrentFontFamily;
            AuthorText.FontFamily = WinUiThemeManager.CurrentFontFamily;
            ViewText.FontFamily = WinUiThemeManager.CurrentFontFamily;
            DmText.FontFamily = WinUiThemeManager.CurrentFontFamily;
            DurationText.FontFamily = WinUiThemeManager.CurrentFontFamily;
            DateText.FontFamily = WinUiThemeManager.CurrentFontFamily;
        }

        if (item == null)
        {
            TitleText.Text = "";
            AuthorText.Text = "";
            CoverImg.Source = null;
            ViewBadge.Visibility = Visibility.Collapsed;
            DmBadge.Visibility = Visibility.Collapsed;
            DurationBadge.Visibility = Visibility.Collapsed;
            DotText.Visibility = Visibility.Collapsed;
            DateText.Visibility = Visibility.Collapsed;
            return;
        }

        TitleText.Text = item.Title;
        ToolTipService.SetToolTip(TitleText, item.Title);
        AuthorText.Text = item.Author;
        ToolTipService.SetToolTip(AuthorText, item.OwnerMid > 0 ? $"{item.Author}" : item.Author);

        WinUiImageCache.SetDecodeWidth(CoverImg, 480);
        WinUiImageCache.SetUrl(CoverImg, item.Cover);

        var viewText = item.ViewCountText;
        ViewText.Text = viewText;
        ViewBadge.Visibility = !string.IsNullOrEmpty(viewText) ? Visibility.Visible : Visibility.Collapsed;

        var dmText = item.DanmakuCountText;
        DmText.Text = dmText;
        DmBadge.Visibility = !string.IsNullOrEmpty(dmText) ? Visibility.Visible : Visibility.Collapsed;

        var dur = item.Duration;
        DurationText.Text = dur;
        DurationBadge.Visibility = !string.IsNullOrEmpty(dur) ? Visibility.Visible : Visibility.Collapsed;

        var date = item.PubDateShort;
        DateText.Text = date;
        var hasDate = !string.IsNullOrEmpty(date);
        DotText.Visibility = hasDate ? Visibility.Visible : Visibility.Collapsed;
        DateText.Visibility = hasDate ? Visibility.Visible : Visibility.Collapsed;

        PlayIcon.Refresh();
        UpdateSelectVisual();
    }

    private void OnCoverSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 32)
        {
            if (_explicitCoverHeight <= 0)
            {
                var targetH = Math.Round(e.NewSize.Width * 9.0 / 16.0);
                if (Math.Abs(CoverHost.Height - targetH) > 0.5)
                    CoverHost.Height = targetH;
            }
            UpdateCoverCenterPoint();
        }
    }

    private void UpdateCoverCenterPoint()
    {
        var w = CoverHost.ActualWidth;
        var h = double.IsFinite(CoverHost.Height) && CoverHost.Height > 0 ? CoverHost.Height : CoverHost.ActualHeight;
        if (w > 0 && h > 0)
            CoverImg.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.5), 0f);
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
        UpdateCoverCenterPoint();
        CoverImg.Scale = new Vector3(1.04f, 1.04f, 1f);
        StatsBadge.Opacity = 0;
        DurationBadge.Opacity = 0;
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        RootPanel.Scale = Vector3.One;
        CoverImg.Scale = Vector3.One;
        StatsBadge.Opacity = 1;
        DurationBadge.Opacity = 1;
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) return;
        if (RootPanel.ActualWidth > 0 && RootPanel.ActualHeight > 0)
            RootPanel.CenterPoint = new Vector3((float)(RootPanel.ActualWidth * 0.5), (float)(RootPanel.ActualHeight * 0.5), 0f);
        RootPanel.Scale = new Vector3(0.972f, 0.972f, 1f);
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e) =>
        RootPanel.Scale = Vector3.One;

    private void OnCardHolding(object sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != Microsoft.UI.Input.HoldingState.Started) return;
        e.Handled = true;
        RootPanel.Scale = Vector3.One;
        ShowContextMenu(CoverHost);
    }

    private void OnTitlePointerEntered(object sender, PointerRoutedEventArgs e) =>
        TitleText.Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush;

    private void OnTitlePointerExited(object sender, PointerRoutedEventArgs e) =>
        TitleText.Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;

    private void OnAuthorPointerEntered(object sender, PointerRoutedEventArgs e) =>
        AuthorText.Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush;

    private void OnAuthorPointerExited(object sender, PointerRoutedEventArgs e) =>
        AuthorText.Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (BiliTouch.WinUI.Helpers.Touch.WinUiHorizontalSwipe.ShouldSuppressTap)
        {
            e.Handled = true;
            return;
        }
        if (Item == null) return;
        if (Selectable)
        {
            IsSelected = !IsSelected;
            SelectionToggled?.Invoke(Item);
            return;
        }
        if (!Item.IsLive && !string.IsNullOrWhiteSpace(Item.Bvid))
        {
            // 仅当接口明确携带视频宽高、或封面本身确为竖图时才预先传入尺寸；
            // 绝不把 B 站 16:9 横向裁剪封面尺寸冒充为视频尺寸，避免竖屏视频先按横屏起飞再来回重排！
            int vw = Item.VideoWidth;
            int vh = Item.VideoHeight;
            if ((vw <= 0 || vh <= 0) && CoverImg.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bs &&
                bs.PixelWidth > 0 && bs.PixelHeight > bs.PixelWidth * 1.05)
            {
                vw = bs.PixelWidth;
                vh = bs.PixelHeight;
            }
            BiliTouch.WinUI.Helpers.WinUiSeamlessTransition.Capture(
                CoverHost, Item.Bvid, Item.Cover, CoverImg.Source, cornerRadius: 8.0, videoWidth: vw, videoHeight: vh);
        }
        AppShell.OpenVideo(Item);
    }

    private void OnAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Item == null) return;
        if (Item.OwnerMid > 0) AppShell.OpenUserSpace(Item.OwnerMid, Item.Author);
        else AppShell.ShowToast("该条目未返回 UP 主 UID");
    }

    private void OnMoreTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void OnMoreClick(object sender, RoutedEventArgs e) => ShowContextMenu(MoreBtn);

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ShowContextMenu(CoverHost);
    }

    private void ShowContextMenu(FrameworkElement target)
    {
        var item = Item;
        if (item == null) return;

        var flyout = new MenuFlyout();

        var miPreview = new MenuFlyoutItem { Text = "预览封面", Icon = new FontIcon { Glyph = "\uE8B9" } };
        miPreview.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(item.Cover)) AppShell.OpenImagePreview(item.Cover);
        };
        flyout.Items.Add(miPreview);

        var miDownloadCover = new MenuFlyoutItem { Text = "下载封面到本地", Icon = new FontIcon { Glyph = "\uE896" } };
        miDownloadCover.Click += async (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(item.Cover)) return;
                var cached = await WinUiImageCache.EnsureCachedAsync(WinUiImageCache.NormalizeBiliImageUrl(item.Cover, 0));
                if (cached == null) { AppShell.ShowToast("封面下载失败"); return; }
                var destDir = AppPaths.DownloadDir;
                Directory.CreateDirectory(destDir);
                var ext = Path.GetExtension(cached);
                var file = Path.Combine(destDir, $"cover_{item.Bvid}_{DateTime.Now:yyyyMMddHHmmss}{ext}");
                File.Copy(cached, file, overwrite: true);
                AppShell.ShowToast($"封面已保存至 {Path.GetFileName(file)}");
            }
            catch (Exception ex)
            {
                CoreHost.ReportError(ex);
                AppShell.ShowToast($"封面保存失败：{ex.Message}");
            }
        };
        flyout.Items.Add(miDownloadCover);

        if (!item.IsLive && !string.IsNullOrWhiteSpace(item.Bvid))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());

            var miCache = new MenuFlyoutItem { Text = "缓存视频", Icon = new FontIcon { Glyph = "\uE896" } };
            miCache.Click += async (_, _) =>
            {
                try
                {
                    var (ok, err, detail) = await CoreSvc.Api.GetVideoAsync(item.Bvid);
                    if (!ok || detail == null || detail.Cid <= 0)
                    {
                        AppShell.ShowToast($"缓存失败：{err ?? "无法解析分 P"}");
                        return;
                    }
                    CoreOfflineDownloadService.Instance.Enqueue(
                        item.Bvid, detail.Cid, detail.Title, detail.Owner, detail.Pic, CoreSvc.Settings.PreferredQualityQn);
                    AppShell.ShowToast($"已加入离线缓存：{detail.Title}");
                }
                catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"缓存失败：{ex.Message}"); }
            };
            flyout.Items.Add(miCache);

            flyout.Items.Add(new MenuFlyoutSeparator());

            var miLater = new MenuFlyoutItem { Text = "加入稍后再看", Icon = new FontIcon { Glyph = "\uE7C1" } };
            miLater.Click += async (_, _) =>
            {
                try
                {
                    if (!CoreSvc.Session.HasLogin) { AppShell.ShowToast("请先登录账号"); return; }
                    var aid = item.Aid;
                    if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
                    {
                        var det = await CoreSvc.Api.GetVideoAsync(item.Bvid);
                        if (det.ok && det.data != null) aid = det.data.Aid;
                    }
                    if (aid <= 0) { AppShell.ShowToast("无法获取稿件 avid"); return; }
                    var res = await CoreSvc.Api.AddWatchLaterAsync(aid);
                    if (res.ok) UserStateBus.Instance.PublishWatchLater(aid, item.Bvid, added: true);
                    AppShell.ShowToast(res.ok ? "已加入稍后再看" : $"操作失败：{res.err}");
                }
                catch (Exception ex) { CoreHost.ReportError(ex); AppShell.ShowToast($"操作失败：{ex.Message}"); }
            };
            flyout.Items.Add(miLater);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var miBlockUp = new MenuFlyoutItem { Text = "屏蔽此 UP 主", Icon = new FontIcon { Glyph = "\uE77B" } };
        miBlockUp.Click += (_, _) =>
        {
            CoreFilterService.Instance.BlockUp(item.Author, item.OwnerMid);
            AppShell.ShowToast($"已屏蔽 UP 主：{item.Author}");
        };
        flyout.Items.Add(miBlockUp);

        var miBlockTitle = new MenuFlyoutItem { Text = "屏蔽此标题", Icon = new FontIcon { Glyph = "\uE7BA" } };
        miBlockTitle.Click += (_, _) =>
        {
            CoreFilterService.Instance.BlockTitle(item.Title);
            AppShell.ShowToast("已屏蔽此视频标题");
        };
        flyout.Items.Add(miBlockTitle);

        var miOpenBrowser = new MenuFlyoutItem { Text = "在浏览器中打开", Icon = new FontIcon { Glyph = "\uE8A7" } };
        miOpenBrowser.Click += (_, _) =>
        {
            var url = item.IsLive
                ? $"https://live.bilibili.com/{item.RoomId}"
                : $"https://www.bilibili.com/video/{item.Bvid}";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                CoreHost.ReportError(ex);
                AppShell.ShowToast($"无法打开浏览器：{ex.Message}");
            }
        };
        flyout.Items.Add(miOpenBrowser);

        var miCopy = new MenuFlyoutItem { Text = "复制链接", Icon = new FontIcon { Glyph = "\uE8C8" } };
        miCopy.Click += (_, _) =>
        {
            var url = item.IsLive
                ? $"https://live.bilibili.com/{item.RoomId}"
                : $"https://www.bilibili.com/video/{item.Bvid}";
            var dp = new DataPackage();
            dp.SetText(url);
            Clipboard.SetContent(dp);
            AppShell.ShowToast("已复制链接到剪贴板");
        };
        flyout.Items.Add(miCopy);

        if (!string.IsNullOrWhiteSpace(ExtraActionLabel))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var miExtra = new MenuFlyoutItem { Text = ExtraActionLabel, Icon = new FontIcon { Glyph = "\uE74D" } };
            miExtra.Click += (_, _) => ExtraActionClicked?.Invoke(item);
            flyout.Items.Add(miExtra);
        }

        flyout.ShowAt(target);
    }
}
