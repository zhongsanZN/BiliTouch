using System;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// 触屏/笔左边缘右滑返回手势（协同 DirectManipulation：TranslateX | System）：
/// 仅在手指落点位于左侧 48 DIP 边缘内时开启 TranslateX，向右滑时页面实时跟手右移并浮现圆形返回箭头胶囊，
/// 即使内容区存在可滚动 ScrollViewer 也不会被 DirectManipulation 中途吞掉。
/// </summary>
public sealed class WinUiEdgeBackGesture
{
    private const double EdgeZoneDip = 32.0;
    private const double CommitMinDip = 120.0;
    private const double CommitRatio = 0.24;

    private readonly FrameworkElement _surface;
    private readonly Action _onBack;
    private readonly Border _edgePill;
    private readonly TextBlock _edgeIcon;

    private PointerDeviceType _lastPointerType = PointerDeviceType.Mouse;
    private double _lastPressX = double.MaxValue;
    private bool _tracking;
    private bool _engaged;
    private double _dx;

    private WinUiEdgeBackGesture(FrameworkElement surface, Panel pillHost, Action onBack)
    {
        _surface = surface;
        _onBack = onBack;

        _edgeIcon = new TextBlock
        {
            Text = "\uE72B",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        };

        _edgePill = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(21),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Application.Current.Resources["BiliFloatingFillBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliFlyoutBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = _edgeIcon,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Shadow = new ThemeShadow()
        };
        Canvas.SetZIndex(_edgePill, 200);
        if (pillHost is Grid g)
        {
            Grid.SetRowSpan(_edgePill, Math.Max(1, g.RowDefinitions.Count));
            Grid.SetColumnSpan(_edgePill, Math.Max(1, g.ColumnDefinitions.Count));
        }
        pillHost.Children.Add(_edgePill);

        surface.ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.System;
        surface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        surface.AddHandler(UIElement.ManipulationStartingEvent, new ManipulationStartingEventHandler(OnManipulationStarting), handledEventsToo: true);
        surface.AddHandler(UIElement.ManipulationStartedEvent, new ManipulationStartedEventHandler(OnManipulationStarted), handledEventsToo: true);
        surface.AddHandler(UIElement.ManipulationDeltaEvent, new ManipulationDeltaEventHandler(OnManipulationDelta), handledEventsToo: true);
        surface.AddHandler(UIElement.ManipulationCompletedEvent, new ManipulationCompletedEventHandler(OnManipulationCompleted), handledEventsToo: true);
    }

    public static WinUiEdgeBackGesture Install(FrameworkElement surface, Panel pillHost, Action onBack)
        => new(surface, pillHost, onBack);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _lastPointerType = e.Pointer.PointerDeviceType;
        _lastPressX = _surface.Visibility == Visibility.Visible && _lastPointerType != PointerDeviceType.Mouse
            ? e.GetCurrentPoint(_surface).Position.X
            : double.MaxValue;
    }

    private void OnManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
    {
        if (_surface.Visibility != Visibility.Visible || _lastPointerType == PointerDeviceType.Mouse || _lastPressX > EdgeZoneDip)
        {
            e.Mode = ManipulationModes.System;
            return;
        }
        e.Container = _surface;
        e.Mode = ManipulationModes.TranslateX | ManipulationModes.System;
    }

    private void OnManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        if (_surface.Visibility != Visibility.Visible || e.PointerDeviceType == PointerDeviceType.Mouse || _lastPressX > EdgeZoneDip)
            return;
        _tracking = true;
        _engaged = false;
        _dx = 0;
    }

    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (!_tracking || e.PointerDeviceType == PointerDeviceType.Mouse) return;
        if (e.IsInertial)
        {
            if (_engaged) { e.Complete(); e.Handled = true; }
            return;
        }

        var dx = e.Cumulative.Translation.X;
        var dy = e.Cumulative.Translation.Y;

        if (!_engaged)
        {
            if (Math.Abs(dy) > 12 && Math.Abs(dy) > Math.Abs(dx))
            {
                _tracking = false;
                return;
            }
            if (dx < 14 || dx < Math.Abs(dy) * 1.8) return;
            _engaged = true;
            _surface.TranslationTransition = null;
            _edgePill.Visibility = Visibility.Visible;
        }

        _dx = Math.Max(0, dx);
        var width = Math.Max(320, _surface.ActualWidth);
        var threshold = Math.Max(CommitMinDip, width * CommitRatio);
        var ready = _dx >= threshold;

        _surface.Translation = new Vector3((float)(_dx * 0.45), 0, 0);
        var pillX = (float)Math.Clamp(_dx * 0.35 - 24, -18, 28);
        _edgePill.Translation = new Vector3(pillX, 0, 24);
        _edgePill.Opacity = Math.Clamp(_dx / threshold, 0.25, 1.0);
        _edgePill.Background = Application.Current.Resources[ready ? "BiliAccentBrush" : "BiliFloatingFillBrush"] as Brush;
        _edgeIcon.Foreground = Application.Current.Resources[ready ? "BiliTextOnAccentBrush" : "BiliTextPrimaryBrush"] as Brush;
        e.Handled = true;
    }

    private void OnManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (!_tracking) return;
        var width = Math.Max(320, _surface.ActualWidth);
        var threshold = Math.Max(CommitMinDip, width * CommitRatio);
        var commit = _engaged && _dx >= threshold;
        if (_engaged) e.Handled = true;

        ResetVisuals();
        if (commit) _onBack();
    }

    private void ResetVisuals()
    {
        _tracking = false;
        _engaged = false;
        _dx = 0;
        _lastPressX = double.MaxValue;
        _surface.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(170) };
        _surface.Translation = Vector3.Zero;
        _edgePill.Visibility = Visibility.Collapsed;
        _edgePill.Translation = Vector3.Zero;
    }
}
