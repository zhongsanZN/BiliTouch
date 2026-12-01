using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻 WPF LayoutTransform 语义的 WinUI 3 布局级缩放宿主：
/// - 按 availableSize / ScaleFactor 测量并排版子元素，再施加原点 (0,0) 的 ScaleTransform(f, f)；
/// - 字号、间距、卡片列数、控件尺寸同步等比放大/缩小且自动重排，绝不出现 RenderTransform 导致的重叠裁切；
/// - 100%（ScaleFactor == 1.0）时自动清除 RenderTransform 为 null，零额外合成开销。
/// </summary>
public sealed class ScaleLayoutHost : Panel
{
    private double _scaleFactor = 1.0;
    private readonly ScaleTransform _transform = new() { ScaleX = 1.0, ScaleY = 1.0 };

    public double ScaleFactor
    {
        get => _scaleFactor;
        set
        {
            var clamped = Math.Clamp(value, 0.5, 2.0);
            if (Math.Abs(_scaleFactor - clamped) < 0.0001) return;
            _scaleFactor = clamped;
            InvalidateMeasure();
            InvalidateArrange();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var child = Children[0];
        var f = _scaleFactor;
        if (Math.Abs(f - 1.0) < 0.0001)
        {
            child.Measure(availableSize);
            return child.DesiredSize;
        }

        var scaledW = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(0, availableSize.Width / f);
        var scaledH = double.IsInfinity(availableSize.Height) ? double.PositiveInfinity : Math.Max(0, availableSize.Height / f);
        child.Measure(new Size(scaledW, scaledH));

        var desiredW = double.IsInfinity(availableSize.Width) ? child.DesiredSize.Width * f : availableSize.Width;
        var desiredH = double.IsInfinity(availableSize.Height) ? child.DesiredSize.Height * f : availableSize.Height;
        return new Size(desiredW, desiredH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        var child = Children[0];
        var f = _scaleFactor;
        if (Math.Abs(f - 1.0) < 0.0001)
        {
            if (child.RenderTransform != null)
                child.RenderTransform = null;
            child.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
            return finalSize;
        }

        _transform.ScaleX = f;
        _transform.ScaleY = f;
        child.RenderTransformOrigin = new Point(0, 0);
        if (!ReferenceEquals(child.RenderTransform, _transform))
            child.RenderTransform = _transform;
        child.Arrange(new Rect(0, 0, finalSize.Width / f, finalSize.Height / f));
        return finalSize;
    }
}
