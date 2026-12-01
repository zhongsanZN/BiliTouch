using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/PressRingAdorner.cs：
/// 围绕操作按钮外框顺时针增长的圆角进度描边（用于点赞长按一键三连红/金/蓝三环、长按收藏蓝环），
/// 零布局干扰、IsHitTestVisible=False。
/// </summary>
public sealed class WinUiPressRingOverlay : Grid
{
    private readonly Rectangle _rect;
    private double _progress;
    private double _strokeThickness = 2.2;
    private double _cornerRadius = 10.0;

    public Color StrokeColor
    {
        get => (_rect.Stroke as SolidColorBrush)?.Color ?? Color.FromArgb(255, 0xFB, 0x72, 0x99);
        set => _rect.Stroke = new SolidColorBrush(value);
    }

    public double CornerRadiusValue
    {
        get => _cornerRadius;
        set
        {
            _cornerRadius = Math.Max(0, value);
            _rect.RadiusX = _cornerRadius;
            _rect.RadiusY = _cornerRadius;
            UpdateDash();
        }
    }

    public double Progress
    {
        get => _progress;
        set
        {
            _progress = Math.Clamp(value, 0, 1);
            Visibility = _progress > 0.005 ? Visibility.Visible : Visibility.Collapsed;
            UpdateDash();
        }
    }

    public WinUiPressRingOverlay()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        _rect = new Rectangle
        {
            Fill = null,
            Stroke = new SolidColorBrush(Color.FromArgb(255, 0xFB, 0x72, 0x99)),
            StrokeThickness = _strokeThickness,
            StrokeDashCap = PenLineCap.Round,
            RadiusX = _cornerRadius,
            RadiusY = _cornerRadius,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        Children.Add(_rect);
        SizeChanged += (_, _) => UpdateDash();
    }

    private void UpdateDash()
    {
        if (_progress <= 0.005 || ActualWidth <= _strokeThickness || ActualHeight <= _strokeThickness) return;
        var w = ActualWidth - _strokeThickness;
        var h = ActualHeight - _strokeThickness;
        var r = Math.Clamp(_cornerRadius, 0, Math.Min(w, h) / 2.0);
        var perimeter = 2.0 * (w - 2.0 * r) + 2.0 * (h - 2.0 * r) + 2.0 * Math.PI * r;
        if (perimeter <= 0) return;

        var units = perimeter / _strokeThickness;
        _rect.StrokeDashArray = new DoubleCollection { _progress * units, units };
    }
}
