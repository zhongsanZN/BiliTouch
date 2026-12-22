using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF ColorPalette（饱和度×明度二维色块 + 色相竖条，支持鼠标与触屏跟手取色）。
/// 内部保留 HSV 独立状态，彻底避免纯黑/纯白时色相退化跳回红色。
/// </summary>
public sealed partial class WinUiColorPaletteControl : UserControl
{
    private double _h = 343;
    private double _s = 0.54;
    private double _v = 0.98;
    private bool _dragSv;
    private bool _dragHue;
    private uint _dragPointerId;
    private bool _suppressEvent;

    public Color SelectedColor => HsvToRgb(_h, _s, _v);

    public event Action<Color>? ColorChanged;
    public event Action<Color>? ColorCommitted;

    public WinUiColorPaletteControl()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncMarkers();
        IsEnabledChanged += (_, _) => Root.Opacity = IsEnabled ? 1.0 : 0.4;
    }

    public void SetColor(Color color)
    {
        _suppressEvent = true;
        try
        {
            RgbToHsv(color, out _h, out _s, out _v);
            UpdateHueBase();
            SyncMarkers();
        }
        finally
        {
            _suppressEvent = false;
        }
    }

    private void OnPaletteSizeChanged(object sender, SizeChangedEventArgs e) => SyncMarkers();

    private void UpdateHueBase() => HueBase.Color = HsvToRgb(_h, 1, 1);

    private void SyncMarkers()
    {
        var w = SvHost.ActualWidth;
        var h = SvHost.ActualHeight;
        if (w > 0 && h > 0)
        {
            Canvas.SetLeft(SvMarker, Math.Clamp(_s * w - SvMarker.Width * 0.5, -SvMarker.Width * 0.5, w - SvMarker.Width * 0.5));
            Canvas.SetTop(SvMarker, Math.Clamp((1 - _v) * h - SvMarker.Height * 0.5, -SvMarker.Height * 0.5, h - SvMarker.Height * 0.5));
        }

        var hh = HueHost.ActualHeight;
        if (hh > 0)
            Canvas.SetTop(HueMarker, Math.Clamp(_h / 360.0 * hh - HueMarker.Height * 0.5, -HueMarker.Height * 0.5, hh - HueMarker.Height * 0.5));
    }

    private void OnSvPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        try { SvHost.CancelDirectManipulations(); } catch { }
        _dragSv = true;
        _dragPointerId = e.Pointer.PointerId;
        SvHost.CapturePointer(e.Pointer);
        ApplySv(e.GetCurrentPoint(SvHost).Position);
        e.Handled = true;
    }

    private void OnSvPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragSv || e.Pointer.PointerId != _dragPointerId) return;
        ApplySv(e.GetCurrentPoint(SvHost).Position);
        e.Handled = true;
    }

    private void OnSvPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragSv || e.Pointer.PointerId != _dragPointerId) return;
        _dragSv = false;
        try { SvHost.ReleasePointerCapture(e.Pointer); } catch { }
        ColorCommitted?.Invoke(SelectedColor);
        e.Handled = true;
    }

    private void OnHuePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        try { HueHost.CancelDirectManipulations(); } catch { }
        _dragHue = true;
        _dragPointerId = e.Pointer.PointerId;
        HueHost.CapturePointer(e.Pointer);
        ApplyHue(e.GetCurrentPoint(HueHost).Position);
        e.Handled = true;
    }

    private void OnHuePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragHue || e.Pointer.PointerId != _dragPointerId) return;
        ApplyHue(e.GetCurrentPoint(HueHost).Position);
        e.Handled = true;
    }

    private void OnHuePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragHue || e.Pointer.PointerId != _dragPointerId) return;
        _dragHue = false;
        try { HueHost.ReleasePointerCapture(e.Pointer); } catch { }
        ColorCommitted?.Invoke(SelectedColor);
        e.Handled = true;
    }

    private void OnHostCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        var was = _dragSv || _dragHue;
        _dragSv = false;
        _dragHue = false;
        if (was) ColorCommitted?.Invoke(SelectedColor);
    }

    private void ApplySv(Point p)
    {
        var w = SvHost.ActualWidth;
        var h = SvHost.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _s = Math.Clamp(p.X / w, 0, 1);
        _v = Math.Clamp(1 - p.Y / h, 0, 1);
        Push();
    }

    private void ApplyHue(Point p)
    {
        var h = HueHost.ActualHeight;
        if (h <= 0) return;
        _h = Math.Clamp(p.Y / h, 0, 1) * 360.0;
        if (_h >= 360) _h = 359.99;
        UpdateHueBase();
        Push();
    }

    private void Push()
    {
        SyncMarkers();
        if (!_suppressEvent) ColorChanged?.Invoke(SelectedColor);
    }

    public static Color HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);

        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60.0 % 2 - 1));
        var m = v - c;
        double r, g, b;
        switch ((int)(h / 60))
        {
            case 0: r = c; g = x; b = 0; break;
            case 1: r = x; g = c; b = 0; break;
            case 2: r = 0; g = c; b = x; break;
            case 3: r = 0; g = x; b = c; break;
            case 4: r = x; g = 0; b = c; break;
            default: r = c; g = 0; b = x; break;
        }
        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    public static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        v = max;
        s = max <= 0 ? 0 : d / max;
        if (d <= 0) { h = 0; return; }
        if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }
}
