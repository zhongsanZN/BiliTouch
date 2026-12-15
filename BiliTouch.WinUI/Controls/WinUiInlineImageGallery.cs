using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Views/Controls/InlineImageGallery.cs：
/// 原生页内图片展开画廊，支持播放器评论原地展开 / 左列分屏展示 / 动态详情左下展示 / 独立查看大图：
/// - 4K 原图解码与 GIF 动图原生播放；
/// - 非内联态支持滚轮缩放 (1x–8x)、拖拽平移、双指捏合缩放与双击还原；
/// - 浮层按钮紧贴实际图框边缘（上一张/下一张 影之刃零皮肤适配、保存原图到系统图片库、关闭、页码胶囊）。
/// </summary>
public sealed class WinUiInlineImageGallery : UserControl
{
    private readonly Grid _viewport;
    private readonly Image _image;
    private readonly CompositeTransform _imgTransform = new();
    private readonly TextBlock _statusText;
    private readonly Border _statusPill;
    private readonly StackPanel _hintHost;
    private readonly ProgressRing _loadingRing;
    private readonly TextBlock _hintText;
    private readonly Button _btnPrev;
    private readonly Button _btnNext;
    private readonly Button _btnClose;
    private readonly Button _btnSave;
    private readonly Button _btnPopout;
    private readonly RectangleGeometry _viewportClip = new();

    private string[] _urls = Array.Empty<string>();
    private int _index;
    private int _generation;
    private bool _dragging;
    private Point _lastDragPt;
    private double _naturalWidth;
    private double _naturalHeight;

    public event Action? CloseRequested;
    public event Action? ImageReady;

    public double NaturalWidth => _naturalWidth;
    public double NaturalHeight => _naturalHeight;
    public bool IsInline { get; private set; }
    public string CurrentUrl => _urls.Length > 0 ? _urls[_index] : "";
    public double Zoom => _imgTransform.ScaleX;

    public WinUiInlineImageGallery() : this(showPopoutButton: false, showCloseButton: true) { }

    public WinUiInlineImageGallery(bool showPopoutButton, bool showCloseButton = true)
    {
        _viewport = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(20, 0, 0, 0)),
            ManipulationMode = ManipulationModes.Scale | ManipulationModes.TranslateX | ManipulationModes.TranslateY
        };

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _imgTransform
        };
        _viewport.Children.Add(_image);

        _loadingRing = new ProgressRing { Width = 24, Height = 24, IsActive = false, HorizontalAlignment = HorizontalAlignment.Center };
        _hintText = new TextBlock
        {
            Text = "正在加载图片…",
            FontSize = 12,
            Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _hintHost = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        _hintHost.Children.Add(_loadingRing);
        _hintHost.Children.Add(_hintText);
        _viewport.Children.Add(_hintHost);

        _btnPrev = CreateOverlayButton("‹", "Left", "上一张", () => Move(-1));
        _btnPrev.HorizontalAlignment = HorizontalAlignment.Left;
        _btnPrev.VerticalAlignment = VerticalAlignment.Center;

        _btnNext = CreateOverlayButton("›", "Right", "下一张", () => Move(1));
        _btnNext.HorizontalAlignment = HorizontalAlignment.Right;
        _btnNext.VerticalAlignment = VerticalAlignment.Center;

        _btnClose = CreateOverlayButton("×", null, "关闭图片", () => CloseRequested?.Invoke());
        _btnClose.HorizontalAlignment = HorizontalAlignment.Right;
        _btnClose.VerticalAlignment = VerticalAlignment.Top;
        _btnClose.Visibility = showCloseButton ? Visibility.Visible : Visibility.Collapsed;

        _btnSave = CreateOverlayButton("保存", null, "保存原图到本地图片文件夹", () => _ = SaveCurrentAsync());
        _btnSave.HorizontalAlignment = HorizontalAlignment.Right;
        _btnSave.VerticalAlignment = VerticalAlignment.Bottom;

        _btnPopout = CreateOverlayButton("独立窗口", null, "在独立窗口中放大查看", () =>
        {
            if (_urls.Length > 0) AppShell.OpenImagePreview(_urls, _index);
        });
        _btnPopout.HorizontalAlignment = HorizontalAlignment.Left;
        _btnPopout.VerticalAlignment = VerticalAlignment.Bottom;
        _btnPopout.Visibility = showPopoutButton ? Visibility.Visible : Visibility.Collapsed;

        _statusText = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _statusPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(175, 22, 22, 26)),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            IsHitTestVisible = false,
            Child = _statusText
        };

        _viewport.Children.Add(_btnPrev);
        _viewport.Children.Add(_btnNext);
        _viewport.Children.Add(_btnClose);
        _viewport.Children.Add(_btnSave);
        _viewport.Children.Add(_btnPopout);
        _viewport.Children.Add(_statusPill);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = _viewport
        };
        Content = frame;

        _viewport.SizeChanged += (_, e) =>
        {
            _viewportClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            _viewport.Clip = _viewportClip;
            ResetView();
        };
        _viewport.PointerWheelChanged += OnViewportWheelChanged;
        _viewport.PointerPressed += OnViewportPointerPressed;
        _viewport.PointerMoved += OnViewportPointerMoved;
        _viewport.PointerReleased += OnViewportPointerReleased;
        _viewport.PointerCanceled += (_, _) => _dragging = false;
        _viewport.DoubleTapped += (_, e) =>
        {
            if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
            if (IsInline) CloseRequested?.Invoke();
            else if (Zoom > 1.05) ResetView();
            else SetZoom(2.2);
            e.Handled = true;
        };
        _viewport.ManipulationDelta += (_, e) =>
        {
            if (IsInline) return;
            if (Math.Abs(e.Delta.Scale - 1.0f) > 0.001f)
                SetZoom(Zoom * e.Delta.Scale);
            if (Zoom > 1.02)
            {
                _imgTransform.TranslateX += e.Delta.Translation.X;
                _imgTransform.TranslateY += e.Delta.Translation.Y;
                ClampPan();
            }
            e.Handled = true;
        };
    }

    public void SetInline(bool inline)
    {
        IsInline = inline;
        // 内联态让父级 ScrollViewer 顺畅竖滑；分屏/独窗态开启缩放和平移
        _viewport.ManipulationMode = inline
            ? ManipulationModes.System
            : (ManipulationModes.Scale | ManipulationModes.TranslateX | ManipulationModes.TranslateY);
        ResetView();
    }

    private static Button CreateOverlayButton(string label, string? skinKind, string tooltip, Action onClick)
    {
        UIElement content;
        var textEl = new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = label.Length == 1 ? 18 : 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        if (!string.IsNullOrEmpty(skinKind))
        {
            content = new SkinGlyphControl
            {
                Kind = skinKind,
                IconSize = 20,
                Tint = new SolidColorBrush(Colors.White),
                FallbackContent = textEl
            };
        }
        else
        {
            content = textEl;
        }

        var btn = new Button
        {
            Content = content,
            MinWidth = label.Length == 1 ? 38 : 54,
            Height = 36,
            Margin = new Thickness(8),
            Padding = label.Length == 1 ? new Thickness(0) : new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(190, 24, 24, 28)),
            Foreground = new SolidColorBrush(Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            RequestedTheme = ElementTheme.Dark
        };
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public async Task OpenAsync(IEnumerable<string> urls, int index)
    {
        _urls = urls.Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => WinUiImageCache.NormalizeBiliImageUrl(u, 0))
            .Where(u => u.Length > 0)
            .ToArray();
        _index = Math.Clamp(index, 0, Math.Max(0, _urls.Length - 1));
        await LoadCurrentAsync();
    }

    public void Move(int direction)
    {
        var next = _index + direction;
        if (next < 0 || next >= _urls.Length) return;
        _index = next;
        _ = LoadCurrentAsync();
    }

    public void Cancel()
    {
        _generation++;
        _image.Source = null;
        _urls = Array.Empty<string>();
    }

    private async Task LoadCurrentAsync()
    {
        var gen = ++_generation;
        _image.Source = null;
        _naturalWidth = _naturalHeight = 0;

        var multi = _urls.Length > 1;
        _statusText.Text = $"{_index + 1} / {_urls.Length}";
        _statusPill.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        _btnPrev.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        _btnNext.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        _btnPrev.IsEnabled = _index > 0;
        _btnNext.IsEnabled = _index + 1 < _urls.Length;

        _hintHost.Visibility = Visibility.Visible;
        _loadingRing.IsActive = true;
        _hintText.Text = "正在加载原图…";
        ResetView();

        var url = CurrentUrl;
        if (string.IsNullOrEmpty(url))
        {
            _loadingRing.IsActive = false;
            _hintText.Text = "没有可显示的图片";
            return;
        }

        // 高清原图加载（decodeWidth=0 保留原尺寸和 GIF 动画；在无 WebP 扩展的系统上自动通过 BFS 转码）
        var normalized = WinUiImageCache.NormalizeBiliImageUrl(url, decodeWidth: 0);
        var payload = await WinUiImageCache.EnsureCachedPayloadAsync(normalized, decodeWidth: 0);
        if (gen != _generation) return;

        if (payload == null)
        {
            _loadingRing.IsActive = false;
            _hintText.Text = "图片加载失败";
            return;
        }

        if (string.IsNullOrEmpty(payload.LocalPath))
        {
            await BindGalleryFallbackAsync(payload.LocalPath, payload.Bytes, gen);
            return;
        }

        BindGalleryBitmap(url, payload.LocalPath, payload.Bytes, gen, allowFallback: true, ignoreImageCache: false);
    }

    private void BindGalleryBitmap(string rawUrl, string localPath, byte[]? rawBytes, int gen, bool allowFallback, bool ignoreImageCache)
    {
        try
        {
            var bmp = new BitmapImage
            {
                CreateOptions = ignoreImageCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
            };
            bmp.ImageOpened += (_, _) =>
            {
                if (gen != _generation) return;
                _naturalWidth = bmp.PixelWidth;
                _naturalHeight = bmp.PixelHeight;
                _loadingRing.IsActive = false;
                _hintHost.Visibility = Visibility.Collapsed;
                ImageReady?.Invoke();
                ResetView();
            };
            bmp.ImageFailed += async (_, _) =>
            {
                if (gen != _generation) return;
                // 先尝试内存流 / BitmapDecoder WriteableBitmap 原地解码（绕过文件 URI 或 ICC 异常）
                if (await BindGalleryFallbackAsync(localPath, rawBytes, gen))
                    return;

                if (allowFallback)
                {
                    var recovered = await WinUiImageCache.RecoverFailedLocalImageAsync(rawUrl, localPath, decodeWidth: 0);
                    if (gen != _generation) return;
                    if (!string.IsNullOrEmpty(recovered))
                    {
                        BindGalleryBitmap(rawUrl, recovered, null, gen, allowFallback: false, ignoreImageCache: true);
                        return;
                    }
                }
                _loadingRing.IsActive = false;
                _hintText.Text = "图片解码失败";
            };
            bmp.UriSource = new Uri(localPath);
            _image.Source = bmp;
        }
        catch
        {
            _loadingRing.IsActive = false;
            _hintText.Text = "图片加载异常";
        }
    }

    private async Task<bool> BindGalleryFallbackAsync(string? localPath, byte[]? rawBytes, int gen)
    {
        var (src, w, h) = await WinUiImageCache.TryCreateFallbackSourceAsync(localPath, rawBytes);
        if (gen != _generation) return true;
        if (src == null)
        {
            if (string.IsNullOrEmpty(localPath))
            {
                _loadingRing.IsActive = false;
                _hintText.Text = "图片解码失败";
            }
            return false;
        }
        _naturalWidth = w;
        _naturalHeight = h;
        _image.Source = src;
        _loadingRing.IsActive = false;
        _hintHost.Visibility = Visibility.Collapsed;
        ImageReady?.Invoke();
        ResetView();
        return true;
    }

    private async Task SaveCurrentAsync()
    {
        var (ok, path, err) = await WinUiImageCache.SaveImageToPicturesAsync(CurrentUrl, "评论图片");
        if (ok) AppShell.ShowToast($"已保存至图片库：{System.IO.Path.GetFileName(path)}");
        else AppShell.ShowToast($"保存失败：{err}");
    }

    public void ResetView()
    {
        _imgTransform.ScaleX = _imgTransform.ScaleY = 1.0;
        _imgTransform.TranslateX = _imgTransform.TranslateY = 0.0;
        if (_naturalWidth <= 0 || _naturalHeight <= 0 || _viewport.ActualWidth <= 0 || _viewport.ActualHeight <= 0) return;
        var fit = Math.Min(_viewport.ActualWidth / _naturalWidth, _viewport.ActualHeight / _naturalHeight);
        _image.Width = Math.Max(1, _naturalWidth * fit);
        _image.Height = Math.Max(1, _naturalHeight * fit);
        PositionControls();
    }

    private void SetZoom(double value)
    {
        var z = Math.Clamp(value, 1.0, 8.0);
        _imgTransform.ScaleX = _imgTransform.ScaleY = z;
        ClampPan();
        PositionControls();
    }

    private void PositionControls()
    {
        if (_viewport.ActualWidth <= 0 || _viewport.ActualHeight <= 0) return;
        var dispW = double.IsFinite(_image.Width) ? _image.Width * Zoom : _viewport.ActualWidth;
        var dispH = double.IsFinite(_image.Height) ? _image.Height * Zoom : _viewport.ActualHeight;
        var x = Math.Max(0, (_viewport.ActualWidth - dispW) / 2.0) + 8;
        var y = Math.Max(0, (_viewport.ActualHeight - dispH) / 2.0) + 8;
        _btnPrev.Margin = new Thickness(x, 8, 8, 8);
        _btnNext.Margin = new Thickness(8, 8, x, 8);
        _btnClose.Margin = new Thickness(8, y, x, 8);
        _btnSave.Margin = new Thickness(8, 8, x, y);
        _btnPopout.Margin = new Thickness(x, 8, 8, y);
        _statusPill.Margin = new Thickness(0, 0, 0, y + 6);
    }

    private void ClampPan()
    {
        var dispW = (double.IsFinite(_image.Width) ? _image.Width : _viewport.ActualWidth) * Zoom;
        var dispH = (double.IsFinite(_image.Height) ? _image.Height : _viewport.ActualHeight) * Zoom;
        var maxX = Math.Max(0, (dispW - _viewport.ActualWidth) / 2.0);
        var maxY = Math.Max(0, (dispH - _viewport.ActualHeight) / 2.0);
        _imgTransform.TranslateX = Math.Clamp(_imgTransform.TranslateX, -maxX, maxX);
        _imgTransform.TranslateY = Math.Clamp(_imgTransform.TranslateY, -maxY, maxY);
    }

    private static bool IsInsideButton(DependencyObject? node)
    {
        for (var d = node; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is Button) return true;
        return false;
    }

    private void OnViewportWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (IsInline) return; // 内联态不截留滚轮，让外层评论流顺滑滚动
        var delta = e.GetCurrentPoint(_viewport).Properties.MouseWheelDelta;
        if (delta == 0) return;
        SetZoom(Zoom * (delta > 0 ? 1.15 : 1.0 / 1.15));
        e.Handled = true;
    }

    private void OnViewportPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsInline || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || IsInsideButton(e.OriginalSource as DependencyObject))
            return;
        var pt = e.GetCurrentPoint(_viewport);
        if (!pt.Properties.IsLeftButtonPressed || Zoom <= 1.02) return;
        _dragging = true;
        _lastDragPt = pt.Position;
        _viewport.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        var now = e.GetCurrentPoint(_viewport).Position;
        _imgTransform.TranslateX += now.X - _lastDragPt.X;
        _imgTransform.TranslateY += now.Y - _lastDragPt.Y;
        _lastDragPt = now;
        ClampPan();
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        try { _viewport.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;
    }
}
