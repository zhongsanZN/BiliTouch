using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 轻量 WPF 风格自动换行 WrapPanel（用于搜索历史词条胶囊、标签墙等流式排布）。
/// </summary>
public sealed class WrapPanel : Panel
{
    public double HorizontalSpacing { get; set; }
    public double VerticalSpacing { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double lineW = 0, lineH = 0, totalW = 0, totalH = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(availableSize.Width, availableSize.Height));
            var sz = child.DesiredSize;

            if (lineW > 0 && lineW + HorizontalSpacing + sz.Width > maxWidth)
            {
                totalW = Math.Max(totalW, lineW);
                totalH += lineH + VerticalSpacing;
                lineW = sz.Width;
                lineH = sz.Height;
            }
            else
            {
                if (lineW > 0) lineW += HorizontalSpacing;
                lineW += sz.Width;
                lineH = Math.Max(lineH, sz.Height);
            }
        }

        totalW = Math.Max(totalW, lineW);
        totalH += lineH;
        return new Size(totalW, totalH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineH = 0;
        var maxWidth = finalSize.Width;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var sz = child.DesiredSize;

            if (x > 0 && x + HorizontalSpacing + sz.Width > maxWidth)
            {
                x = 0;
                y += lineH + VerticalSpacing;
                lineH = 0;
            }
            else if (x > 0)
            {
                x += HorizontalSpacing;
            }

            child.Arrange(new Rect(x, y, sz.Width, sz.Height));
            x += sz.Width;
            lineH = Math.Max(lineH, sz.Height);
        }

        return finalSize;
    }
}
