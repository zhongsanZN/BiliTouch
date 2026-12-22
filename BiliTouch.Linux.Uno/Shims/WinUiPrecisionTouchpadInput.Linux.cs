using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// Linux/Uno X11 统一触屏横滑 / 滚轮 / 侧键输入中枢（1:1 同签名替代 Win32 SetWindowSubclass 钩子）：
/// 1. 滚轮：以 handledEventsToo=true 统一接管垂直/水平滚轮，修复首页滚轮步长偏小与设置页控件吞滚轮；
/// 2. 单指触屏横滑切页：在 Uno 缺乏 DirectManipulation 链的情况下，直接驱动 MainWindow/PlayerWindow
///    传入的 resolveTarget（覆盖首页/动态/我的/搜索/设置/UP 主页全部多标签页，竖滑零干扰）；
/// 3. 鼠标侧键（XButton1/XButton2）：仅对真实 Mouse 事件生效，彻底规避 Uno X11 触摸 ID 位掩码误触发侧键。
/// </summary>
public sealed class WinUiPrecisionTouchpadInput : IDisposable
{
    public sealed record Target(Action Begin, Action<double> Preview, Action<bool> End, string Name = "");

    private const double TouchSlopDip = 14.0;
    private const double HorizontalRatio = 1.45;
    private const double CommitDistanceDip = 48.0;
    private const double CommitFlickVelocity = 260.0;

    private static int _activeTouchSwipeCount;
    private static long _suppressTapUntil;

    public static bool AnyClaimedOrSuppressing =>
        _activeTouchSwipeCount > 0 || Environment.TickCount64 < _suppressTapUntil || WinUiEdgeBackGesture.ShouldSuppressTap;
    public static long LastHorizontalWheelTick { get; private set; }

    private readonly Window _window;
    private readonly Func<Point, Target?> _resolveTarget;
    private readonly Func<int, Point, bool>? _onHorizontalWheel;
    private readonly Func<int, bool>? _onXButton;
    private readonly Func<int, Point, bool>? _onVerticalWheel;

    private readonly PointerEventHandler _wheelHandler;
    private readonly PointerEventHandler _pressedHandler;
    private readonly PointerEventHandler _movedHandler;
    private readonly PointerEventHandler _releasedHandler;
    private readonly PointerEventHandler _canceledHandler;

    private UIElement? _attachedRoot;
    private bool _disposed;

    // 单指触屏横滑追踪状态机
    private readonly HashSet<uint> _downTouches = new();
    private uint? _swipePointerId;
    private Point _swipeOrigin;
    private DependencyObject? _swipeSource;
    private double _lastDx;
    private double _velocityX;
    private long _lastMoveTicks;
    private Target? _activeTarget;
    private bool _swipeAbandoned;

    internal event Action<uint>? PointerUp;

    public bool Registered => _attachedRoot != null;
    public int HookedWindowCount => _attachedRoot != null ? 1 : 0;

    public WinUiPrecisionTouchpadInput(
        Window window,
        Func<Point, Target?> resolveTarget,
        Func<int, Point, bool>? onHorizontalWheel = null,
        Func<int, bool>? onXButton = null,
        Func<int, Point, bool>? onVerticalWheel = null)
    {
        _window = window;
        _resolveTarget = resolveTarget;
        _onHorizontalWheel = onHorizontalWheel;
        _onXButton = onXButton;
        _onVerticalWheel = onVerticalWheel;

        _wheelHandler = OnPointerWheelChanged;
        _pressedHandler = OnPointerPressed;
        _movedHandler = OnPointerMoved;
        _releasedHandler = OnPointerReleased;
        _canceledHandler = OnPointerCanceled;

        RefreshChildHooks();
    }

    public void RefreshChildHooks()
    {
        if (_disposed) return;
        if (_attachedRoot != null) return;
        if (_window.Content is UIElement root)
        {
            _attachedRoot = root;
            root.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: true);
            root.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, handledEventsToo: true);
            root.AddHandler(UIElement.PointerMovedEvent, _movedHandler, handledEventsToo: true);
            root.AddHandler(UIElement.PointerReleasedEvent, _releasedHandler, handledEventsToo: true);
            root.AddHandler(UIElement.PointerCanceledEvent, _canceledHandler, handledEventsToo: true);
            root.AddHandler(UIElement.PointerCaptureLostEvent, _canceledHandler, handledEventsToo: true);
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _attachedRoot == null) return;
        try
        {
            var pt = e.GetCurrentPoint(_attachedRoot);
            var delta = pt.Properties.MouseWheelDelta;
            if (delta == 0) return;

            if (pt.Properties.IsHorizontalMouseWheel)
            {
                if (e.Handled) return;
                LastHorizontalWheelTick = Environment.TickCount64;
                if (_onHorizontalWheel?.Invoke(delta, pt.Position) == true)
                    e.Handled = true;
                return;
            }

            if (_onVerticalWheel != null)
            {
                // 优先走 Linux 精确滚轮补齐通道（自动尊重 VideoStage Excluded / IslandHome / OpenPopup，且修复设置页吞滚轮与步长偏小）
                var handled = WinUiWheelScroll.TryHandleWheelEvent(_window, e, pt.Position, delta, isTouchpad: false);
                if (handled)
                    e.Handled = true;
            }
        }
        catch { }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _attachedRoot == null) return;
        try
        {
            var pt = e.GetCurrentPoint(_attachedRoot);
            var props = pt.Properties;

            // 鼠标侧键仅对真实鼠标生效（规避 Uno X11 将 XI_TouchBegin 的 touchId 8/9 误映射为 XButton1/2 位掩码）
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            {
                if (!e.Handled && _onXButton != null)
                {
                    if (props.IsXButton1Pressed && _onXButton.Invoke(1))
                        e.Handled = true;
                    else if (props.IsXButton2Pressed && _onXButton.Invoke(2))
                        e.Handled = true;
                }
                return;
            }

            if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch)
                return;

            _downTouches.Add(e.Pointer.PointerId);
            if (_downTouches.Count > 1)
            {
                // 多指触摸（捏合等）：立即放弃单指横滑
                CancelActiveTouchSwipe(commit: false);
                _swipeAbandoned = true;
                return;
            }

            var source = e.OriginalSource as DependencyObject;
            if (ShouldIgnoreTouchSwipeStart(source, pt.Position))
            {
                _swipePointerId = null;
                _swipeAbandoned = true;
                return;
            }

            _swipePointerId = e.Pointer.PointerId;
            _swipeOrigin = pt.Position;
            _swipeSource = source;
            _lastDx = 0;
            _velocityX = 0;
            _lastMoveTicks = Stopwatch.GetTimestamp();
            _swipeAbandoned = false;
        }
        catch { }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _attachedRoot == null) return;
        if (!_swipePointerId.HasValue || _swipePointerId.Value != e.Pointer.PointerId) return;
        if (_swipeAbandoned) return;

        try
        {
            if (WinUiEdgeBackGesture.IsAnyActive)
            {
                CancelActiveTouchSwipe(commit: false);
                _swipeAbandoned = true;
                return;
            }

            var pt = e.GetCurrentPoint(_attachedRoot);
            var dx = pt.Position.X - _swipeOrigin.X;
            var dy = pt.Position.Y - _swipeOrigin.Y;

            if (_activeTarget == null)
            {
                var adx = Math.Abs(dx);
                var ady = Math.Abs(dy);

                // 明显竖向滑动：立即退出本轮横滑判定，100% 放行竖向滚动与防误触
                if (ady >= 12.0 && ady >= adx * 1.1)
                {
                    _swipeAbandoned = true;
                    return;
                }

                if (adx < TouchSlopDip || adx <= ady * HorizontalRatio)
                    return;

                // 若起点落在可向该方向横向滚动的内层 ScrollViewer（如头像横条/标签栏），优先放行给它
                if (HasInnerHorizontalScrollViewer(_swipeSource, dx))
                {
                    _swipeAbandoned = true;
                    return;
                }

                var target = _resolveTarget(_swipeOrigin);
                if (target == null)
                {
                    _swipeAbandoned = true;
                    return;
                }

                _activeTarget = target;
                _activeTouchSwipeCount++;
                _activeTarget.Begin();
            }

            var now = Stopwatch.GetTimestamp();
            var dt = Stopwatch.GetElapsedTime(_lastMoveTicks, now).TotalSeconds;
            if (dt > 0.001)
                _velocityX = 0.65 * _velocityX + 0.35 * ((dx - _lastDx) / dt);
            _lastMoveTicks = now;
            _lastDx = dx;

            _activeTarget.Preview(dx);
            e.Handled = true;
        }
        catch
        {
            CancelActiveTouchSwipe(commit: false);
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed) return;
        _downTouches.Remove(e.Pointer.PointerId);
        try { PointerUp?.Invoke(e.Pointer.PointerId); } catch { }

        if (_swipePointerId.HasValue && _swipePointerId.Value == e.Pointer.PointerId)
        {
            if (_activeTarget != null && _attachedRoot != null)
            {
                var dx = e.GetCurrentPoint(_attachedRoot).Position.X - _swipeOrigin.X;
                if (Math.Abs(dx) < Math.Abs(_lastDx) * 0.5) dx = _lastDx;
                var commit = Math.Abs(dx) >= CommitDistanceDip
                             || (Math.Abs(_velocityX) >= CommitFlickVelocity && Math.Abs(dx) >= 18.0 && Math.Sign(_velocityX) == Math.Sign(dx));
                CancelActiveTouchSwipe(commit);
                _suppressTapUntil = Environment.TickCount64 + 320;
                e.Handled = true;
            }
            else
            {
                _swipePointerId = null;
                _swipeSource = null;
                _swipeAbandoned = false;
            }
        }
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _downTouches.Remove(e.Pointer.PointerId);
        if (_swipePointerId.HasValue && _swipePointerId.Value == e.Pointer.PointerId)
            CancelActiveTouchSwipe(commit: false);
    }

    private void CancelActiveTouchSwipe(bool commit)
    {
        var t = _activeTarget;
        _activeTarget = null;
        _swipePointerId = null;
        _swipeSource = null;
        _swipeAbandoned = false;
        _lastDx = 0;
        _velocityX = 0;

        if (t != null)
        {
            _activeTouchSwipeCount = Math.Max(0, _activeTouchSwipeCount - 1);
            try { t.End(commit); } catch { }
        }
    }

    private bool ShouldIgnoreTouchSwipeStart(DependencyObject? source, Point rootPt)
    {
        if (WinUiEdgeBackGesture.IsAnyActive) return true;
        if (_attachedRoot is FrameworkElement root && root.XamlRoot != null)
        {
            try
            {
                foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
                    if (p.IsOpen && p.Child != null && p.Child is not ToolTip) return true;
            }
            catch { }
        }

        for (var cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            // 视频舞台（VideoStage）拥有独立的触屏四向进退/音量/亮度/长按手势，绝不抢占
            if (WinUiWheelScroll.GetExcluded(cur)) return true;
            if (cur is Slider or TextBox or PasswordBox) return true;
            if (cur is FrameworkElement fe && string.Equals(fe.Name, "IslandHome", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool HasInnerHorizontalScrollViewer(DependencyObject? source, double dx)
    {
        for (var cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ScrollViewer sv && sv.HorizontalScrollMode != ScrollMode.Disabled && sv.ScrollableWidth > 2.0)
            {
                // 跳过 WinUiHorizontalSwipe 自身的 3 倍宽外层 pager（由 HorizontalScrollBarVisibility==Hidden 且名字或宽度特征区分）
                if (sv.Tag is string tag && tag.Contains("HorizontalSwipePager", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (sv.ViewportWidth > 0 && sv.ExtentWidth > sv.ViewportWidth * 2.5 && sv.VerticalScrollMode == ScrollMode.Disabled)
                    continue;
                // dx < 0 手指向左滑（期望向右滚动，Offset 增大）
                var canScroll = dx < 0
                    ? sv.HorizontalOffset < sv.ScrollableWidth - 1.0
                    : sv.HorizontalOffset > 1.0;
                if (canScroll) return true;
            }
        }
        return false;
    }

    public static bool ContainsViewportPoint(Window window, FrameworkElement element, Point screenPoint)
    {
        try
        {
            if (window.Content is not FrameworkElement root || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return false;
            var bounds = element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return bounds.Contains(screenPoint);
        }
        catch { return false; }
    }

    public void Cancel() => CancelActiveTouchSwipe(commit: false);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveTouchSwipe(commit: false);
        _downTouches.Clear();
        if (_attachedRoot != null)
        {
            try
            {
                _attachedRoot.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
                _attachedRoot.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
                _attachedRoot.RemoveHandler(UIElement.PointerMovedEvent, _movedHandler);
                _attachedRoot.RemoveHandler(UIElement.PointerReleasedEvent, _releasedHandler);
                _attachedRoot.RemoveHandler(UIElement.PointerCanceledEvent, _canceledHandler);
                _attachedRoot.RemoveHandler(UIElement.PointerCaptureLostEvent, _canceledHandler);
            }
            catch { }
            _attachedRoot = null;
        }
    }
}
