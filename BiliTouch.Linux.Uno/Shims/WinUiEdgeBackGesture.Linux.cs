using System;
using System.Diagnostics;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// Linux/Uno X11 左边缘右滑返回手势（1:1 同签名替代依赖 WinUI Manipulation 链的原版 WinUiEdgeBackGesture）：
/// - 直接在宿主面板监听单指触屏指针，绕开 Uno 内部 ScrollViewer 吞掉 ManipulationDelta 的限制；
/// - 同时兼容「窗口最左边缘 0..48 DIP（含左侧栏边缘 x=15px）」与「内容区左边缘 0..48 DIP（如右侧二级页 x=235px）」；
/// - 跟手驱动页面平移与左侧悬浮返回胶囊，触发阈值 >= 72 DIP 或快划 >= 300 DIP/s。
/// </summary>
public sealed class WinUiEdgeBackGesture : IDisposable
{
    private const double EdgeZoneDip = 48.0;
    private const double StartSlopDip = 12.0;
    private const double CommitThresholdDip = 72.0;
    private const double FlickVelocityDipPerSec = 300.0;
    private const double MaxShiftDip = 112.0;

    internal static bool IsAnyActive { get; private set; }
    private static long _suppressTapUntil;
    internal static bool ShouldSuppressTap => IsAnyActive || Environment.TickCount64 < _suppressTapUntil;

    private readonly FrameworkElement _surface;
    private readonly Panel _pillHost;
    private readonly Action _onBack;
    private readonly TranslateTransform _surfaceTx = new();
    private readonly TranslateTransform _pillTx = new();
    private readonly Border _pill;
    private readonly TextBlock _pillIcon;

    private readonly PointerEventHandler _pressedHandler;
    private readonly PointerEventHandler _movedHandler;
    private readonly PointerEventHandler _releasedHandler;
    private readonly PointerEventHandler _canceledHandler;

    private uint? _pointerId;
    private Point _startHostPt;
    private double _lastDx;
    private long _lastMoveTicks;
    private double _velocityX;
    private bool _active;
    private bool _abandoned;
    private bool _disposed;

    private WinUiEdgeBackGesture(FrameworkElement surface, Panel pillHost, Action onBack)
    {
        _surface = surface;
        _pillHost = pillHost;
        _onBack = onBack;

        _pillIcon = new TextBlock
        {
            Text = "\uE72B",
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (WinUiThemeManager.ResolveLinuxSymbolFont() is { } sym)
            _pillIcon.FontFamily = sym;

        _pill = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(-44, 0, 0, 0),
            IsHitTestVisible = false,
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            RenderTransform = _pillTx,
            BorderThickness = new Thickness(1),
            Child = _pillIcon
        };
        _pillHost.Children.Add(_pill);

        _pressedHandler = OnPointerPressed;
        _movedHandler = OnPointerMoved;
        _releasedHandler = OnPointerReleased;
        _canceledHandler = OnPointerCanceled;

        _pillHost.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, handledEventsToo: true);
        _pillHost.AddHandler(UIElement.PointerMovedEvent, _movedHandler, handledEventsToo: true);
        _pillHost.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, handledEventsToo: true);
        _pillHost.AddHandler(UIElement.PointerCanceledEvent, _canceledHandler, handledEventsToo: true);
        _pillHost.AddHandler(UIElement.PointerCaptureLostEvent, _canceledHandler, handledEventsToo: true);
    }

    public static WinUiEdgeBackGesture Install(FrameworkElement surface, Panel pillHost, Action onBack)
        => new(surface, pillHost, onBack);

    internal static bool IsPointInActiveEdgeZone(Panel host, Point hostPt)
    {
        return hostPt.X >= 0 && hostPt.X <= EdgeZoneDip;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _surface.Visibility != Visibility.Visible || !_surface.IsLoaded) return;
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;

        // 第二根手指按下时立即取消边缘返回，放行双指手势
        if (_pointerId.HasValue && _pointerId.Value != e.Pointer.PointerId)
        {
            ResetVisual();
            return;
        }

        if (HasOpenModalPopup()) return;
        if (IsInsideSlider(e.OriginalSource as DependencyObject)) return;

        var hostPt = e.GetCurrentPoint(_pillHost).Position;
        var inWindowLeftEdge = hostPt.X >= 0 && hostPt.X <= EdgeZoneDip;
        var inSurfaceLeftEdge = false;
        try
        {
            var surfPt = e.GetCurrentPoint(_surface).Position;
            inSurfaceLeftEdge = surfPt.X >= 0 && surfPt.X <= EdgeZoneDip
                                && surfPt.Y >= 0 && surfPt.Y <= Math.Max(1, _surface.ActualHeight);
        }
        catch { }

        if (!inWindowLeftEdge && !inSurfaceLeftEdge) return;

        _pointerId = e.Pointer.PointerId;
        _startHostPt = hostPt;
        _lastDx = 0;
        _velocityX = 0;
        _lastMoveTicks = Stopwatch.GetTimestamp();
        _active = false;
        _abandoned = false;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_pointerId.HasValue || _pointerId.Value != e.Pointer.PointerId || _abandoned) return;
        if (_surface.Visibility != Visibility.Visible) { ResetVisual(); return; }

        var pt = e.GetCurrentPoint(_pillHost);
        var dx = pt.Position.X - _startHostPt.X;
        var dy = pt.Position.Y - _startHostPt.Y;

        if (!_active)
        {
            if (dx < -8 || (Math.Abs(dy) >= StartSlopDip && Math.Abs(dy) >= Math.Max(0, dx) * 1.1))
            {
                _abandoned = true;
                return;
            }
            if (dx < StartSlopDip || dx <= Math.Abs(dy) * 1.35)
                return;

            _active = true;
            IsAnyActive = true;
            EnsureSurfaceTransform();
            UpdatePillBrush(ready: false);
            _pill.Visibility = Visibility.Visible;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_lastMoveTicks, now).TotalSeconds;
        if (dt > 0.001)
            _velocityX = 0.65 * _velocityX + 0.35 * ((dx - _lastDx) / dt);
        _lastMoveTicks = now;
        _lastDx = dx;

        var clamped = Math.Clamp(dx, 0, MaxShiftDip * 2.0);
        var progress = Math.Clamp(clamped / CommitThresholdDip, 0, 1);
        _surfaceTx.X = Math.Min(MaxShiftDip, clamped * 0.42);
        _pillTx.X = 16 + Math.Min(56, clamped * 0.45);
        _pill.Opacity = Math.Clamp(progress * 1.25, 0.15, 1.0);
        UpdatePillBrush(ready: clamped >= CommitThresholdDip);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || !_pointerId.HasValue || _pointerId.Value != e.Pointer.PointerId) return;
        var wasActive = _active;
        var dx = Math.Max(_lastDx, e.GetCurrentPoint(_pillHost).Position.X - _startHostPt.X);
        var commit = wasActive && (dx >= CommitThresholdDip || (_velocityX >= FlickVelocityDipPerSec && dx >= 36));
        ResetVisual();

        if (wasActive)
        {
            _suppressTapUntil = Environment.TickCount64 + 300;
            e.Handled = true;
        }
        if (commit)
        {
            try { _onBack(); } catch { }
        }
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerId.HasValue && _pointerId.Value == e.Pointer.PointerId)
            ResetVisual();
    }

    private void EnsureSurfaceTransform()
    {
        if (ReferenceEquals(_surface.RenderTransform, _surfaceTx)) return;
        if (_surface.RenderTransform is TransformGroup tg)
        {
            if (!tg.Children.Contains(_surfaceTx)) tg.Children.Add(_surfaceTx);
        }
        else if (_surface.RenderTransform != null)
        {
            var group = new TransformGroup();
            group.Children.Add(_surface.RenderTransform);
            group.Children.Add(_surfaceTx);
            _surface.RenderTransform = group;
        }
        else
        {
            _surface.RenderTransform = _surfaceTx;
        }
    }

    private void UpdatePillBrush(bool ready)
    {
        var res = Application.Current?.Resources;
        if (res == null) return;
        _pill.Background = res[ready ? "BiliAccentBrush" : "BiliFloatingFillBrush"] as Brush;
        _pill.BorderBrush = res[ready ? "BiliAccentBrush" : "BiliFlyoutBorderBrush"] as Brush;
        _pillIcon.Foreground = res[ready ? "BiliTextOnAccentBrush" : "BiliTextPrimaryBrush"] as Brush;
    }

    private void ResetVisual()
    {
        _pointerId = null;
        if (_active) IsAnyActive = false;
        _active = false;
        _abandoned = false;
        _lastDx = 0;
        _velocityX = 0;
        _surfaceTx.X = 0;
        _pillTx.X = 0;
        _pill.Opacity = 0;
        _pill.Visibility = Visibility.Collapsed;
    }

    private bool HasOpenModalPopup()
    {
        if (_pillHost.XamlRoot == null) return false;
        try
        {
            foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(_pillHost.XamlRoot))
                if (p.IsOpen && p.Child != null && p.Child is not ToolTip) return true;
        }
        catch { }
        return false;
    }

    private static bool IsInsideSlider(DependencyObject? d)
    {
        for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is Slider) return true;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetVisual();
        try
        {
            _pillHost.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            _pillHost.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
            _pillHost.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
            _pillHost.RemoveHandler(UIElement.PointerCanceledEvent, _canceledHandler);
            _pillHost.RemoveHandler(UIElement.PointerCaptureLostEvent, _canceledHandler);
            _pillHost.Children.Remove(_pill);
        }
        catch { }
    }
}
