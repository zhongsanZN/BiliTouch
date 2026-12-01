using System;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/MiddleClickAutoscroll.cs：
/// 全局浏览器同款「中键自动滚动」—— 在任意可滚动 ScrollViewer 上点按/按住鼠标中键，
/// 弹出半透明方向圆标锚点，按 CompositionTarget.Rendering 每帧真实 dt 亚像素平滑滚动；
/// 按住拖动松开即退出，轻点进入锁定模式（再点任意键/滚轮/Esc 退出）。
/// </summary>
public sealed class WinUiMiddleClickAutoscroll : IDisposable
{
    private const double DeadZone = 10.0;
    private const double PixelsPerSecondPerPixel = 8.0;
    private const double DragThreshold = 6.0;

    private readonly UIElement _host;
    private ScrollViewer? _activeSv;
    private Pointer? _capturedPointer;
    private Point _anchorInHost;
    private Point _currentInHost;
    private bool _movedBeyondClick;
    private bool _lockedMode;
    private double _targetV;
    private double _targetH;
    private long _lastTimestamp;
    private Popup? _glyphPopup;
    private bool _disposed;

    private readonly PointerEventHandler _pressedHandler;
    private readonly PointerEventHandler _movedHandler;
    private readonly PointerEventHandler _releasedHandler;
    private readonly PointerEventHandler _wheelHandler;
    private readonly PointerEventHandler _captureLostHandler;
    private readonly KeyEventHandler _keyDownHandler;

    private WinUiMiddleClickAutoscroll(UIElement host)
    {
        _host = host;
        _pressedHandler = OnPointerPressed;
        _movedHandler = OnPointerMoved;
        _releasedHandler = OnPointerReleased;
        _wheelHandler = OnPointerWheelChanged;
        _captureLostHandler = OnPointerCaptureLost;
        _keyDownHandler = OnKeyDown;

        _host.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, handledEventsToo: true);
        _host.AddHandler(UIElement.PointerMovedEvent, _movedHandler, handledEventsToo: true);
        _host.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, handledEventsToo: true);
        _host.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: true);
        _host.AddHandler(UIElement.PointerCaptureLostEvent, _captureLostHandler, handledEventsToo: true);
        _host.AddHandler(UIElement.KeyDownEvent, _keyDownHandler, handledEventsToo: true);
    }

    public static WinUiMiddleClickAutoscroll Install(UIElement host) => new(host);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        var props = e.GetCurrentPoint(_host).Properties;

        if (_activeSv != null)
        {
            if (props.IsMiddleButtonPressed) e.Handled = true;
            End();
            return;
        }

        if (!props.IsMiddleButtonPressed) return;
        var sv = FindScrollableAncestor(e.OriginalSource as DependencyObject);
        if (sv == null) return;

        if (!_host.CapturePointer(e.Pointer)) return;
        e.Handled = true;

        _activeSv = sv;
        _capturedPointer = e.Pointer;
        _anchorInHost = e.GetCurrentPoint(_host).Position;
        _currentInHost = _anchorInHost;
        _movedBeyondClick = false;
        _lockedMode = false;
        _targetV = sv.VerticalOffset;
        _targetH = sv.HorizontalOffset;
        _lastTimestamp = Stopwatch.GetTimestamp();

        ShowGlyph(_anchorInHost, sv.ScrollableHeight > 0.5, sv.ScrollableWidth > 0.5);
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeSv == null) return;
        _currentInHost = e.GetCurrentPoint(_host).Position;
        if (!_movedBeyondClick &&
            (Math.Abs(_currentInHost.X - _anchorInHost.X) > DragThreshold ||
             Math.Abs(_currentInHost.Y - _anchorInHost.Y) > DragThreshold))
        {
            _movedBeyondClick = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activeSv == null) return;
        var props = e.GetCurrentPoint(_host).Properties;
        if (props.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased)
        {
            if (_movedBeyondClick)
            {
                End();
            }
            else
            {
                // WinUI 3 在 PointerReleased 后会自动触发 PointerCaptureLost；标记进入单击锁定模式，由根节点 PointerMoved 持续驱动滚动
                _lockedMode = true;
                _capturedPointer = null;
            }
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_activeSv != null) End();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_activeSv != null && !_lockedMode) End();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activeSv != null && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            End();
        }
    }

    private void OnRendering(object? sender, object e)
    {
        if (_disposed || _activeSv is not { } sv || !sv.IsLoaded)
        {
            End();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;
        if (dt <= 0 || dt > 0.5) return;

        var dy = _currentInHost.Y - _anchorInHost.Y;
        var dx = _currentInHost.X - _anchorInHost.X;
        var moved = false;

        if (Math.Abs(dy) > DeadZone && sv.ScrollableHeight > 0.5)
        {
            _targetV = Math.Clamp(_targetV + (dy - DeadZone * Math.Sign(dy)) * PixelsPerSecondPerPixel * dt, 0, sv.ScrollableHeight);
            moved = true;
        }
        else
        {
            _targetV = sv.VerticalOffset;
        }

        if (Math.Abs(dx) > DeadZone && sv.ScrollableWidth > 0.5)
        {
            _targetH = Math.Clamp(_targetH + (dx - DeadZone * Math.Sign(dx)) * PixelsPerSecondPerPixel * dt, 0, sv.ScrollableWidth);
            moved = true;
        }
        else
        {
            _targetH = sv.HorizontalOffset;
        }

        if (moved)
            sv.ChangeView(_targetH, _targetV, null, disableAnimation: true);
    }

    private void ShowGlyph(Point anchorInHost, bool upDown, bool leftRight)
    {
        HideGlyph();
        if (_host.XamlRoot == null) return;

        const double size = 32;
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        canvas.Children.Add(new Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(Color.FromArgb(232, 255, 255, 255)),
            Stroke = new SolidColorBrush(Color.FromArgb(100, 0, 0, 0)),
            StrokeThickness = 1
        });
        canvas.Children.Add(new Ellipse
        {
            Width = 4,
            Height = 4,
            Fill = new SolidColorBrush(Color.FromArgb(255, 0x5F, 0x5F, 0x5F)),
            Margin = new Thickness(14, 14, 0, 0)
        });

        var arrowBrush = new SolidColorBrush(Color.FromArgb(255, 0x5F, 0x5F, 0x5F));
        if (upDown)
        {
            canvas.Children.Add(MakeTriangle(arrowBrush, new Point(16, 3), new Point(12.5, 9), new Point(19.5, 9)));
            canvas.Children.Add(MakeTriangle(arrowBrush, new Point(16, 29), new Point(12.5, 23), new Point(19.5, 23)));
        }
        if (leftRight)
        {
            canvas.Children.Add(MakeTriangle(arrowBrush, new Point(3, 16), new Point(9, 12.5), new Point(9, 19.5)));
            canvas.Children.Add(MakeTriangle(arrowBrush, new Point(29, 16), new Point(23, 12.5), new Point(23, 19.5)));
        }

        var ptRoot = _host.TransformToVisual(null).TransformPoint(anchorInHost);
        _glyphPopup = new Popup
        {
            XamlRoot = _host.XamlRoot,
            IsHitTestVisible = false,
            HorizontalOffset = ptRoot.X - size / 2.0,
            VerticalOffset = ptRoot.Y - size / 2.0,
            Child = canvas,
            IsOpen = true
        };
    }

    private static Polygon MakeTriangle(Brush fill, Point p1, Point p2, Point p3) => new()
    {
        Fill = fill,
        Points = new PointCollection { p1, p2, p3 },
        IsHitTestVisible = false
    };

    private void HideGlyph()
    {
        if (_glyphPopup != null)
        {
            _glyphPopup.IsOpen = false;
            _glyphPopup = null;
        }
    }

    private static ScrollViewer? FindScrollableAncestor(DependencyObject? d)
    {
        for (; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ScrollViewer sv && (sv.ScrollableHeight > 0.5 || sv.ScrollableWidth > 0.5))
                return sv;
        }
        return null;
    }

    private void End()
    {
        CompositionTarget.Rendering -= OnRendering;
        HideGlyph();
        if (_capturedPointer != null)
        {
            try { _host.ReleasePointerCapture(_capturedPointer); } catch { }
            _capturedPointer = null;
        }
        _activeSv = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        End();
        _host.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
        _host.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
        _host.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
        _host.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
        _host.RemoveHandler(UIElement.PointerCaptureLostEvent, _captureLostHandler);
        _host.RemoveHandler(UIElement.KeyDownEvent, _keyDownHandler);
    }
}
