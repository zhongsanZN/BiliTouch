using System;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// 1:1 复刻原版 WPF ModuleGestures：
/// - 触屏/触控笔在列表顶部下拉跟手刷新（PullTriggerDistance=120, 指数橡胶阻尼, 顶部悬浮药丸提示 + LoadingRing）；
/// - 触控板/鼠标滚轮到顶继续上滚同样可平滑拉出下拉刷新（WheelTriggerThreshold=240）；
/// - Ctrl+R 快捷键刷新；
/// - 全部采用 Composition GPU Translation.Y 驱动，零布局重排、120Hz 顺滑。
/// </summary>
public sealed class WinUiModuleGestures
{
    public const double PullTriggerDistance = 120.0;
    private const double PullMaxVisualOffset = 108.0;
    private const double RefreshRestOffset = 54.0;
    private const double BaseWheelTriggerThreshold = 360.0;

    private static double WheelTriggerThreshold =>
        Math.Clamp(BaseWheelTriggerThreshold * (100.0 / Math.Clamp(CoreSvc.Settings.TouchpadFeedSensitivity, 50, 200)), 180.0, 720.0);

    private readonly FrameworkElement _page;
    private readonly Func<ScrollViewer?> _getActiveScroll;
    private readonly Func<Task> _refresh;

    private readonly Border _hintPill;
    private readonly ProgressRing _hintRing;
    private readonly TextBlock _hintText;

    private bool _pointerDown;
    private uint _pointerId;
    private Pointer? _capturedPointer;
    private Point _startPt;
    private bool _pulling;
    private bool _refreshing;
    private double _distance;
    private UIElement? _pullTarget;

    private double _wheelAccum;
    private readonly DispatcherTimer _wheelIdle = new() { Interval = TimeSpan.FromMilliseconds(220) };

    private WinUiModuleGestures(
        FrameworkElement page,
        Panel hintHost,
        Func<ScrollViewer?> getActiveScroll,
        Func<Task> refresh)
    {
        _page = page;
        _getActiveScroll = getActiveScroll;
        _refresh = refresh;

        _hintRing = new ProgressRing
        {
            Width = 18,
            Height = 18,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hintText = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(_hintRing);
        row.Children.Add(_hintText);

        _hintPill = new Border
        {
            Child = row,
            Padding = new Thickness(14, 8, 16, 8),
            CornerRadius = new CornerRadius(22),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 0, 0),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Opacity = 0,
            Shadow = new ThemeShadow(),
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) }
        };
        Canvas.SetZIndex(_hintPill, 100);
        if (hintHost is Grid g)
        {
            Grid.SetRowSpan(_hintPill, Math.Max(1, g.RowDefinitions.Count));
            Grid.SetColumnSpan(_hintPill, Math.Max(1, g.ColumnDefinitions.Count));
        }
        hintHost.Children.Add(_hintPill);

        _wheelIdle.Tick += async (_, _) => await FinishWheelAsync();

        page.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        page.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        page.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        page.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), handledEventsToo: true);
        page.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), handledEventsToo: true);
        page.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true);
        page.Unloaded += (_, _) => ResetPull(animateBack: false);
    }

    public static WinUiModuleGestures Install(
        FrameworkElement page,
        Panel hintHost,
        Func<ScrollViewer?> getActiveScroll,
        Func<Task> refresh)
        => new(page, hintHost, getActiveScroll, refresh);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_refreshing) return;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        var sv = _getActiveScroll();
        if (sv == null || sv.VerticalOffset > 0.5) return;

        _pointerDown = true;
        _pointerId = e.Pointer.PointerId;
        _startPt = e.GetCurrentPoint(_page).Position;
        _pulling = false;
        _distance = 0;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown || e.Pointer.PointerId != _pointerId || _refreshing) return;
        if (e.Handled && !_pulling) { _pointerDown=false; return; }
        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive)
        {
            ResetPull(animateBack: false);
            return;
        }

        var pt = e.GetCurrentPoint(_page).Position;
        var dx = pt.X - _startPt.X;
        var dy = pt.Y - _startPt.Y;

        if (!_pulling)
        {
            if (Math.Abs(dx) > 8 && Math.Abs(dx) > Math.Abs(dy))
            {
                _pointerDown = false;
                return;
            }
            if (dy < 4 || dy < Math.Abs(dx) * 1.4) return;

            var sv = _getActiveScroll();
            if (sv == null || sv.VerticalOffset > 0.5)
            {
                _pointerDown = false;
                return;
            }

            // 关键：在顶部下拉刷新认领瞬间打断 ScrollViewer 的 DirectManipulation 并捕获指针，防止被系统过度滚动吞掉
            try { sv.CancelDirectManipulations(); } catch { }
            if (_page.CapturePointer(e.Pointer))
                _capturedPointer = e.Pointer;

            _pulling = true;
            _wheelAccum = 0;
            _wheelIdle.Stop();
            _pullTarget = sv.Content as UIElement ?? sv;
            _pullTarget.TranslationTransition = null;
        }

        _distance = Math.Max(0, dy);
        var offset = ComputeRubberBandOffset(_distance);
        ApplyTargetOffsetImmediate(offset);
        ShowHint(_distance >= PullTriggerDistance ? "松开刷新" : "下拉刷新", showSpinner: true, offset: offset, ready: _distance >= PullTriggerDistance);
        e.Handled = true;
    }

    private async void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown || e.Pointer.PointerId != _pointerId) return;
        var trigger = _pulling && _distance >= PullTriggerDistance;
        ReleaseCapture();
        _pointerDown = false;
        _pulling = false;

        if (trigger)
        {
            await TriggerRefreshAsync();
        }
        else
        {
            ResetPull(animateBack: true);
        }
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerDown && e.Pointer.PointerId == _pointerId)
        {
            ReleaseCapture();
            ResetPull(animateBack: true);
        }
    }

    private void ReleaseCapture()
    {
        if (_capturedPointer != null)
        {
            try { _page.ReleasePointerCapture(_capturedPointer); } catch { }
            _capturedPointer = null;
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_refreshing || _pointerDown) return;
        var props = e.GetCurrentPoint(_page).Properties;
        if (props.IsHorizontalMouseWheel) return;

        var sv = _getActiveScroll();
        if (sv == null || sv.VerticalOffset > 0.5)
        {
            if (_wheelAccum > 0) ResetPull(animateBack: true);
            return;
        }

        var delta = props.MouseWheelDelta;
        if (delta <= 0)
        {
            if (_wheelAccum > 0)
            {
                _wheelAccum = Math.Max(0, _wheelAccum + delta);
                if (_wheelAccum <= 0)
                {
                    ResetPull(animateBack: true);
                }
                else
                {
                    _distance = _wheelAccum * (PullTriggerDistance / WheelTriggerThreshold);
                    var off = ComputeRubberBandOffset(_distance);
                    ApplyTargetOffsetImmediate(off);
                    ShowHint(_wheelAccum >= WheelTriggerThreshold ? "松开刷新" : "继续下拉刷新", true, off, _wheelAccum >= WheelTriggerThreshold);
                    _wheelIdle.Stop();
                    _wheelIdle.Start();
                }
                e.Handled = true;
            }
            return;
        }

        _pullTarget = sv.Content as UIElement ?? sv;
        _pullTarget.TranslationTransition = null;
        _wheelAccum = Math.Min(WheelTriggerThreshold * 2.2, _wheelAccum + delta);
        _distance = _wheelAccum * (PullTriggerDistance / WheelTriggerThreshold);
        var visualOffset = ComputeRubberBandOffset(_distance);
        ApplyTargetOffsetImmediate(visualOffset);
        ShowHint(_wheelAccum >= WheelTriggerThreshold ? "松开刷新" : "继续下拉刷新", true, visualOffset, _wheelAccum >= WheelTriggerThreshold);
        _wheelIdle.Stop();
        _wheelIdle.Start();
        e.Handled = true;
    }

    private async Task FinishWheelAsync()
    {
        _wheelIdle.Stop();
        var trigger = _wheelAccum >= WheelTriggerThreshold;
        _wheelAccum = 0;
        if (trigger) await TriggerRefreshAsync();
        else ResetPull(animateBack: true);
    }

    private async void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.R || _refreshing) return;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        e.Handled = true;
        await TriggerRefreshAsync();
    }

    public async Task TriggerRefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        _wheelIdle.Stop();
        _wheelAccum = 0;

        AnimateTargetOffset(RefreshRestOffset, 180);
        ShowHint("正在刷新…", showSpinner: true, offset: RefreshRestOffset, ready: false);

        try
        {
            await _refresh();
        }
        catch (Exception ex)
        {
            AppShell.ShowToast("刷新失败：" + ex.Message);
        }
        finally
        {
            _refreshing = false;
            AnimateTargetOffset(0, 240);
            HideHint();
        }
    }

    private void ResetPull(bool animateBack)
    {
        ReleaseCapture();
        _pointerDown = false;
        _pulling = false;
        _distance = 0;
        _wheelAccum = 0;
        _wheelIdle.Stop();

        if (!_refreshing)
        {
            if (animateBack) AnimateTargetOffset(0, 220);
            else ApplyTargetOffsetImmediate(0);
            HideHint();
        }
    }

    private static double ComputeRubberBandOffset(double dy) =>
        dy <= 0 ? 0 : PullMaxVisualOffset * (1.0 - Math.Exp(-dy / 165.0));

    private void ApplyTargetOffsetImmediate(double y)
    {
        if (_pullTarget == null) return;
        _pullTarget.TranslationTransition = null;
        _pullTarget.Translation = new Vector3(0, (float)y, 0);
    }

    private void AnimateTargetOffset(double y, int ms)
    {
        if (_pullTarget == null) return;
        _pullTarget.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(ms) };
        _pullTarget.Translation = new Vector3(0, (float)y, 0);
    }

    private void ShowHint(string text, bool showSpinner, double offset, bool ready)
    {
        _hintText.Text = text;
        _hintRing.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        _hintRing.IsActive = showSpinner;
        _hintPill.Visibility = Visibility.Visible;
        _hintPill.Opacity = _refreshing ? 1.0 : Math.Clamp(_distance / (PullTriggerDistance * 0.55), 0.4, 1.0);

        var pillY = _refreshing ? 10f : (float)Math.Clamp(offset * 0.52 - 14, -18, 42);
        _hintPill.Translation = new Vector3(0, pillY, 18);
        _hintPill.Scale = ready ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One;
    }

    private void HideHint()
    {
        _hintRing.IsActive = false;
        _hintPill.Opacity = 0;
        _hintPill.Visibility = Visibility.Collapsed;
    }

    private static bool IsInteractiveSource(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ButtonBase or TextBox or PasswordBox or Slider or ComboBox or ToggleSwitch)
                return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }
}
