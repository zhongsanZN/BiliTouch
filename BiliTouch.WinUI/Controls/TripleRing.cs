using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

// Popup 不参与卡片测量。三个图标共用一条圆角矩形进度线，从上边中点顺时针推进。
internal sealed class TripleRing : Grid
{
    internal const double RingWidth = 148, RingHeight = 66;
    private const double Stroke = 3, Radius = 15, Inset = Stroke / 2, Top = 5 + Inset;
    private const double WidthInside = RingWidth - Stroke, HeightInside = RingHeight - 2 * Top;
    private const double DashLength = (2 * (WidthInside + HeightInside - 4 * Radius) + 2 * Math.PI * Radius) / Stroke;
    private readonly Microsoft.UI.Xaml.Shapes.Path _progress;
    private readonly SkinActionIconControl[] _actions = new SkinActionIconControl[3];
    private int _lit;
    private readonly WinUiThemeReactionHost _reaction = new();
    internal WinUiThemeReactionHost Reaction => _reaction;

    private static PathGeometry Outline()
    {
        const double l = Inset, r = RingWidth - Inset, t = Top, b = RingHeight - Top;
        var figure = new PathFigure { StartPoint = new Point(RingWidth / 2, t), IsClosed = true };
        void Line(double x, double y) => figure.Segments.Add(new LineSegment { Point = new Point(x, y) });
        void Corner(double x, double y) => figure.Segments.Add(new ArcSegment
        {
            Point = new Point(x, y), Size = new Size(Radius, Radius), SweepDirection = SweepDirection.Clockwise
        });
        Line(r - Radius, t);
        Corner(r, t + Radius);
        Line(r, b - Radius);
        Corner(r - Radius, b);
        Line(l + Radius, b);
        Corner(l, b - Radius);
        Line(l, t + Radius);
        Corner(l + Radius, t);
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    internal TripleRing()
    {
        Width = RingWidth;
        Height = RingHeight;
        IsHitTestVisible = false;
        var ink = new SolidColorBrush(Microsoft.UI.Colors.White);
        var accent = new SolidColorBrush(Color.FromArgb(255, 255, 112, 158));
        Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = Outline(), Fill = new SolidColorBrush(Color.FromArgb(248, 35, 32, 42)),
            Stroke = new SolidColorBrush(Color.FromArgb(255, 90, 83, 98)), StrokeThickness = Stroke
        });
        _progress = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = Outline(), StrokeThickness = Stroke, Stroke = accent,
            StrokeDashArray = new DoubleCollection { DashLength, DashLength },
            StrokeDashOffset = DashLength, StrokeDashCap = PenLineCap.Round
        };
        Children.Add(_progress);
        var icons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 13,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        string[] kinds = ["Like", "Coin", "Favorite"];
        for (int i = 0; i < kinds.Length; ++i)
        {
            _actions[i] = new SkinActionIconControl { OnDarkSurface = true, Kind = kinds[i], Width = 27, Height = 27, Fill = ink, Opacity = .65 };
            icons.Children.Add(_actions[i]);
        }
        Children.Add(icons);
        Children.Add(_reaction);
    }

    internal void Update(double progress)
    {
        _progress.StrokeDashOffset = DashLength * (1 - Math.Clamp(progress, 0, 1));
        while (_lit < 3 && progress >= (_lit + 1) / 3d)
        {
            var icon = _actions[_lit++];
            icon.Opacity = 1;
            icon.IsActive = true;
            if (icon.Kind == "Coin") icon.Count = 1;
            icon.Fill = new SolidColorBrush(_lit switch
            {
                1 => Color.FromArgb(255, 255, 121, 158),
                2 => Color.FromArgb(255, 255, 204, 96),
                _ => Color.FromArgb(255, 119, 205, 255)
            });
            SpringMotion.Confirm(icon);
        }
    }

    internal int Complete(bool changed)
    {
        if (!changed) return 250;
        // 进度环完成即让位给主题动画。不再叠一层成功面板。
        if (!_reaction.ShowTriple(_reaction)) return 0;
        foreach (var child in Children)
            if (child != _reaction) child.Visibility = Visibility.Collapsed;
        return WinUiThemeManager.IsSkinEnabled ? 820 : 2220;
    }
}
