using System;
using System.Numerics;
using BiliTouch.Models;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Controls;

public sealed partial class VideoCardControl : UserControl
{
    // 两侧纵向边距、封面下间距、两行标题、操作行（含上边距）。
    internal const double NonCoverHeight = 20 + 8 + 40 + 26;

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
    private readonly Func<bool> _shouldSuppressTapAfterHold;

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
        using var loadScope = new BiliTouch.WinUI.Helpers.CardLoadScope();
        InitializeComponent();
        FullTitleTip.Attach(TitleText);
        DataContextChanged += (_, args) =>
        {
            if (args.NewValue is VideoItem vi && !ReferenceEquals(Item, vi))
                Item = vi;
        };
        _shouldSuppressTapAfterHold = VideoCardContextMenuHelper.Attach(
            RootPanel,
            () => Item,
            BuildMenuOptions,
            menuAnchor: CoverHost,
            onBeforeShow: () => { StopPreview(); ResetPress(); });
        CoverHost.PointerEntered += OnCoverEntered;
        CoverHost.PointerExited += (_, _) => StopPreview();
        Unloaded += (_, _) => StopPreview();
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
        if (Selectable) StopPreview();
        SelectBubble.Visibility = Selectable ? Visibility.Visible : Visibility.Collapsed;
        SelectCheck.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        SelectBubble.Background = IsSelected
            ? Application.Current.Resources["BiliAccentBrush"] as Brush
            : new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0, 0, 0));
    }

    private bool _recycling;

    internal void Recycle()
    {
        // 离开视口只解绑数据和图像。复用时 BindItem 会完整填充文本和重置悬停状态。
        _recycling = true;
        try { Item = null; }
        finally { _recycling = false; }
    }

    private void BindItem(VideoItem? item)
    {
        StopPreview();
        if (_recycling && item == null)
        {
            ResetPress();
            TitleText.Text = "";
            BindCover(null);
            return;
        }
        // 重置悬停态，避免虚拟化回收复用时残留缩放或透明度
        MoreBtn.Opacity = 0.72;
        ResetPress();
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

        BindCover(item?.Cover);
        if (item == null)
        {
            TitleText.Text = "";
            AuthorText.Text = "";
            ViewBadge.Visibility = Visibility.Collapsed;
            DmBadge.Visibility = Visibility.Collapsed;
            DurationBadge.Visibility = Visibility.Collapsed;
            DotText.Visibility = Visibility.Collapsed;
            DateText.Visibility = Visibility.Collapsed;
            return;
        }

        TitleText.Text = item.Title;
        AuthorText.Text = item.Author;
        ToolTipService.SetToolTip(AuthorText, item.Author);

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

        UpdateSelectVisual();
    }

#if WINDOWS
    private BiliTouch.Services.CoverDiagnostics.Load? _activeCoverLoad;
    private int _coverGeneration;
    private string? _coverUrl;
    private Button? _retryCover;

    private void BindCover(string? url)
    {
        if (url == _coverUrl && CoverImg.Source != null) return;
        _activeCoverLoad?.Dispose();
        _activeCoverLoad = null;
        _coverUrl = url;
        int request = ++_coverGeneration;
        if (CoverImg.Source != null) CoverImg.Source = null;
        if (_retryCover != null) _retryCover.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (WinUiImageCache.FindDecodedCover(url) is { } ready)
            {
                try
                {
                    CoverImg.Source = ready;
                    CoreHost.VideoCovers?.Reused(url);
                    return;
                }
                catch (Exception ex) { CoreHost.ReportError(ex); }
            }
            _ = LoadCoverAsync(url, request);
        }
        else if (Item is { } item && (!string.IsNullOrWhiteSpace(item.Bvid) || item.RoomId > 0))
        {
            using var missing = CoreHost.VideoCovers?.Begin($"missing:{item.Bvid}:{item.RoomId}");
            missing?.Note("接口未提供封面地址");
            missing?.Finish(false);
        }
    }

    private async Task LoadCoverAsync(string url, int request)
    {
        using var trace = _activeCoverLoad = CoreHost.VideoCovers?.Begin(url);
        bool Current() => request == _coverGeneration;
        try
        {
            var source = await WinUiImageCache.LoadVideoCoverAsync(url, Current, trace);
            if (!Current()) return;
            if (source != null)
            {
                if (trace != null) trace.Stage = "设置封面";
                CoverImg.Source = source;
                trace?.Finish(true);
                _activeCoverLoad = null;
                return;
            }
        }
        catch (Exception ex)
        {
            trace?.Note($"{trace.Stage} {BiliTouch.Services.CoverDiagnostics.Reason(ex)}");
            CoreHost.ReportError(ex);
        }
        if (!Current()) return;
        trace?.Finish(false);
        _activeCoverLoad = null;
        if (_retryCover == null)
        {
            _retryCover = new Button
            {
                Content = "重试封面", FontSize = 12, CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            _retryCover.Click += (_, _) => BindCover(Item?.Cover);
            _retryCover.Tapped += OnMoreTapped;
            CoverHost.Children.Add(_retryCover);
        }
        _retryCover.Visibility = Visibility.Visible;
    }
#else
    private void BindCover(string? url)
    {
        WinUiImageCache.SetDecodeWidth(CoverImg, 480);
        WinUiImageCache.SetUrl(CoverImg, url ?? "");
    }
#endif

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
        MoreBtn.Opacity = 1;
        UpdateCoverCenterPoint();
        CoverImg.Scale = new Vector3(1.04f, 1.04f, 1f);
        StatsBadge.Opacity = 0;
        DurationBadge.Opacity = 0;
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        MoreBtn.Opacity = 0.72;
        ResetPress();
        CoverImg.Scale = Vector3.One;
        StatsBadge.Opacity = 1;
        DurationBadge.Opacity = 1;
    }

    private bool _pressed;

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        StopPreview();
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

    private void OnAuthorPointerEntered(object sender, PointerRoutedEventArgs e) =>
        AuthorText.Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush;

    private void OnAuthorPointerExited(object sender, PointerRoutedEventArgs e) =>
        AuthorText.Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        StopPreview();
        if (BiliTouch.WinUI.Helpers.Touch.WinUiHorizontalSwipe.ShouldSuppressTap || _shouldSuppressTapAfterHold())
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
        if (_shouldSuppressTapAfterHold() || Item == null) return;
        if (Item.OwnerMid > 0) AppShell.OpenUserSpace(Item.OwnerMid, Item.Author);
        else AppShell.ShowToast("该条目未返回 UP 主 UID");
    }

    private void OnMoreTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        StopPreview();
        var item = Item;
        if (item == null) return;
        VideoCardContextMenuHelper.ShowAt(MoreBtn, item, options: BuildMenuOptions());
    }

    private VideoCardMenuOptions BuildMenuOptions() => new()
    {
        ExtraActionLabel = ExtraActionLabel,
        OnExtraAction = string.IsNullOrWhiteSpace(ExtraActionLabel) ? null : item => ExtraActionClicked?.Invoke(item)
    };
}
