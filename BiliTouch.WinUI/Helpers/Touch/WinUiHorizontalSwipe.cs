using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// 全站唯一横向翻页协调器（原生 WinUI 3 DirectManipulation 横向 ScrollViewer 分页架构）：
/// 1. 彻底消除多套手势体系打架与“用几秒后失效”：
///    - 把所有子页自动装入内置的横向原生 ScrollViewer（HorizontalSnapPointsType=MandatorySingle），
///      每个子页占一个等宽固定 Grid 槽位，IScrollSnapPointsInfo 自动生成 100% 规则分页锚点；
///    - 所有内层竖向 ScrollViewer 统一开启 IsHorizontalScrollChainingEnabled=True、HorizontalScrollMode=Disabled、
///      IsVerticalScrollChainingEnabled=False、IsVerticalRailEnabled=True、ZoomMode=Disabled；
///    - 无论触屏单指横滑还是精密触控板双指横滑，在视频卡片/评论/按钮/空白任意位置均由 Windows Compositor
///      原生 DirectManipulation 在 120Hz 合成线程直接链式接管并跟手翻页，零 UI 线程卡顿、永不失效、零冲突！
/// 2. 严格视口裁剪（绝不盖过左侧侧边栏）：
///    - 原生 ScrollViewer 视口 + 宿主 RectangleGeometry Clip 双重硬裁剪，卡片滑出边界即被裁切，
///      配合 NavRail ZIndex=10，滑过的卡片严格从左侧导航栏下方通过。
/// 3. 完整支持鼠标横向倾斜滚轮（单次一页防连跳）+ 标签栏滚轮快切 + 实时 120Hz 指示条联动。
/// </summary>
public sealed class WinUiHorizontalSwipe
{
    internal static readonly object PagerTagMarker = new();
    private static long _globalSuppressTapUntil;
    private static bool _anyDragging;
    private static bool _isTabVisibilityTransitioning;
    private readonly HashSet<UIElement> _preInterceptTargets = new();

    public static bool AnyTouchHorizontalActive => _anyDragging;
    public static bool ShouldSuppressTap => _anyDragging || Environment.TickCount64 < _globalSuppressTapUntil;
    public static bool IsTabVisibilityTransitioning => _isTabVisibilityTransitioning;

    private readonly FrameworkElement _host;
    private readonly FrameworkElement? _tabBar;
    private readonly IReadOnlyList<UIElement> _views;
    private readonly Func<int> _getIndex;
    private readonly Action<int> _setIndex;
    private readonly Action<int, int, double>? _onProgress;
    private readonly RectangleGeometry _hostClip = new();

    private readonly ScrollViewer _pager;
    private readonly StackPanel _strip;
    private readonly Grid[] _slots;

    private double _pageWidth;
    private double _pageHeight;
    private bool _mounted;
    private bool _committingFromPager;
    private double _programmaticTargetX = double.NaN;
    private bool _isDragging;
    private int _lastReportedIndex = -1;

    // 传统横向倾斜滚轮单页步进防连跳
    private long _hWheelCooldownUntil;
    private int _hWheelAccum;
    private readonly DispatcherTimer _hWheelReset = new() { Interval = TimeSpan.FromMilliseconds(130) };

    // 标签栏竖向滚轮快切
    private int _tabWheelAccum;
    private bool _tabWheelConsumed;
    private readonly DispatcherTimer _tabWheelIdle = new() { Interval = TimeSpan.FromMilliseconds(90) };

    public FrameworkElement HostElement => _host;
    public bool IsInteracting => _isDragging;
    internal bool IsPaging => !double.IsNaN(_programmaticTargetX) && Math.Abs(_pager.HorizontalOffset - _programmaticTargetX) > 1;

    private WinUiHorizontalSwipe(
        FrameworkElement host,
        IReadOnlyList<UIElement> views,
        Func<int> getIndex,
        Action<int> setIndex,
        FrameworkElement? tabBar,
        Action<int, int, double>? onProgress,
        bool autoRegisterTouchpad)
    {
        _host = host;
        _tabBar = tabBar;
        _views = views;
        _getIndex = getIndex;
        _setIndex = setIndex;
        _onProgress = onProgress;

        _strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _slots = new Grid[views.Count];
        for (var i = 0; i < views.Count; i++)
        {
            var slot = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            // A child may leave a vertical wheel unhandled at an edge or on an empty page.
            // Stop it here before the outer horizontal ScrollViewer maps it to another tab.
            slot.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            slot.PointerWheelChanged += (_, e) =>
            {
                if (!e.GetCurrentPoint(slot).Properties.IsHorizontalMouseWheel &&
                    !InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
                    e.Handled = true;
            };
            _slots[i] = slot;
            _strip.Children.Add(slot);
        }

        _pager = new ScrollViewer
        {
            Tag = PagerTagMarker,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsHorizontalRailEnabled = true,
            IsVerticalRailEnabled = false,
            IsHorizontalScrollChainingEnabled = false,
            IsVerticalScrollChainingEnabled = false,
            ZoomMode = ZoomMode.Disabled,
            HorizontalSnapPointsType = SnapPointsType.MandatorySingle,
            HorizontalSnapPointsAlignment = SnapPointsAlignment.Near,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = _strip
        };

        MountIntoHost();

        _pager.ViewChanging += OnPagerViewChanging;
        _pager.ViewChanged += OnPagerViewChanged;
        _pager.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPagerPointerWheelChanged), handledEventsToo: false);

        if (tabBar != null)
            tabBar.PointerWheelChanged += OnTabBarWheelChanged;

        _tabWheelIdle.Tick += (_, _) =>
        {
            _tabWheelIdle.Stop();
            _tabWheelAccum = 0;
            _tabWheelConsumed = false;
        };
        _hWheelReset.Tick += (_, _) =>
        {
            _hWheelReset.Stop();
            _hWheelAccum = 0;
        };

        _host.Loaded += OnHostLoaded;
        _host.Unloaded += OnHostUnloaded;
        _host.SizeChanged += OnHostSizeChanged;

        UpdateHostClipAndSlots(snapImmediate: true);
        ConfigureChildScrollViewers();
        EnsureNeighborhoodVisible(Math.Clamp(_getIndex(), 0, Math.Max(0, _views.Count - 1)));
    }

    public static WinUiHorizontalSwipe Install(
        FrameworkElement host,
        IReadOnlyList<UIElement> views,
        Func<int> getIndex,
        Action<int> setIndex,
        FrameworkElement? tabBar = null,
        Action<int, int, double>? onProgress = null,
        bool autoRegisterTouchpad = true)
        => new(host, views, getIndex, setIndex, tabBar, onProgress, autoRegisterTouchpad);

    private void MountIntoHost()
    {
        if (_mounted || _views.Count <= 1 || _host is not Panel hostPanel) return;

        // 保留 hostPanel 中除翻页视图外的叠加层（如悬浮按钮、空态、下拉刷新胶囊），把翻页容器置底 (index 0)
        for (var i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            if (hostPanel.Children.Contains(view))
                hostPanel.Children.Remove(view);
            view.TranslationTransition = null;
            view.Translation = Vector3.Zero;
            _slots[i].Children.Add(view);
        }

        if (hostPanel is Grid g)
        {
            Grid.SetRow(_pager, 0);
            Grid.SetColumn(_pager, 0);
            if (g.RowDefinitions.Count > 1) Grid.SetRowSpan(_pager, g.RowDefinitions.Count);
            if (g.ColumnDefinitions.Count > 1) Grid.SetColumnSpan(_pager, g.ColumnDefinitions.Count);
        }
        hostPanel.Children.Insert(0, _pager);
        _mounted = true;
    }

    private readonly HashSet<UIElement> _configuredSubtrees = new();

    public static void ResetGlobalDragState()
    {
        _anyDragging = false;
    }

    private void OnHostLoaded(object sender, RoutedEventArgs e)
    {
        UpdateHostClipAndSlots(snapImmediate: true);
        ConfigureChildScrollViewers();
        var cur = Math.Clamp(_getIndex(), 0, Math.Max(0, _views.Count - 1));
        EnsureNeighborhoodVisible(cur);
        _host.DispatcherQueue.TryEnqueue(() => UpdateHostClipAndSlots(snapImmediate: true));
    }

    private void OnHostUnloaded(object sender, RoutedEventArgs e)
    {
        SetDragging(false);
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateHostClipAndSlots(snapImmediate: true);
    }

    private void UpdateHostClipAndSlots(bool snapImmediate)
    {
        var w = _host.ActualWidth;
        var h = _host.ActualHeight;
        if (w <= 1 || h <= 1) return;

        if (Math.Abs(_hostClip.Rect.Width - w) >= 0.5 || Math.Abs(_hostClip.Rect.Height - h) >= 0.5)
            _hostClip.Rect = new Rect(0, 0, w, h);
        if (!ReferenceEquals(_host.Clip, _hostClip))
            _host.Clip = _hostClip;

        // 只锁定槽位整数宽度，绝不硬写槽位 Height（由禁用竖滚的 ScrollViewer 原生向下透传精确高度，彻底杜绝 DPI 小数引发 LayoutCycleException）
        var slotW = Math.Floor(w);
        var widthChanged = Math.Abs(_pageWidth - slotW) >= 0.5;
        if (!widthChanged && !snapImmediate) return;

        if (widthChanged)
        {
            _pageWidth = slotW;
            _pageHeight = Math.Floor(h);
            for (var i = 0; i < _slots.Length; i++)
                _slots[i].Width = slotW;
        }
        else if (_pageWidth <= 1)
        {
            _pageWidth = slotW;
            _pageHeight = Math.Floor(h);
            for (var i = 0; i < _slots.Length; i++)
                _slots[i].Width = slotW;
        }

        if (_mounted && snapImmediate && _views.Count > 1 && _pageWidth > 1)
        {
            var cur = Math.Clamp(_getIndex(), 0, _views.Count - 1);
            var targetX = cur * _pageWidth;
            if (Math.Abs(_pager.HorizontalOffset - targetX) > 1.0)
            {
                _host.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_mounted || _pageWidth <= 1) return;
                    var idx = Math.Clamp(_getIndex(), 0, _views.Count - 1);
                    var x = idx * _pageWidth;
                    if (Math.Abs(_pager.HorizontalOffset - x) > 1.0)
                    {
                        _programmaticTargetX = x;
                        _pager.ChangeView(x, null, null, disableAnimation: true);
                    }
                });
            }
        }
    }

    /// <summary>
    /// 外部点击页签或代码切换选中页时调用：同步分页器滚动位置并保持当前页及左右紧邻页可见，
    /// 确保手指/触控板滑动第 1 像素即可直接看见相邻页面，零白块零延迟。
    /// </summary>
    public void SyncSelectedIndex(int index, bool animate = true)
    {
        if (_views.Count <= 1) return;
        var clamped = Math.Clamp(index, 0, _views.Count - 1);
        _lastReportedIndex = clamped;
        EnsureNeighborhoodVisible(clamped);

        if (_committingFromPager || !_mounted) return;
        if (_pageWidth <= 1) UpdateHostClipAndSlots(snapImmediate: false);
        if (_pageWidth <= 1) return;

        var targetX = clamped * _pageWidth;
        if (Math.Abs(_pager.HorizontalOffset - targetX) > 1.0)
        {
            var curPage = Math.Clamp((int)Math.Round(_pager.HorizontalOffset / _pageWidth), 0, _views.Count - 1);
            var isMultiHop = Math.Abs(clamped - curPage) > 1;
            // 跨多页点击（如 推荐→追番）：临时解除 MandatorySingle 步长限制（否则 WinUI 3 会把 ChangeView 强截成只滑 1 页到达热门！）
            // 落位后立即恢复 MandatorySingle，确保手指/触控板横滑依然一次严格翻 1 页。
            if (isMultiHop)
            {
                _views[curPage].Visibility = Visibility.Visible;
                _views[clamped].Visibility = Visibility.Visible;
                _pager.HorizontalSnapPointsType = SnapPointsType.None;
            }
            _programmaticTargetX = targetX;
            _pager.ChangeView(targetX, null, null, disableAnimation: !animate);
        }
    }

    /// <summary>供自动化视觉审计截帧模拟横滑中途偏移（pagePosition ∈ [0, views.Count-1]）。</summary>
    public void PreviewOffsetForAudit(double pagePosition)
    {
        if (!_mounted || _views.Count <= 1) return;
        UpdateHostClipAndSlots(snapImmediate: false);
        if (_pageWidth <= 1) return;
        var clamped = Math.Clamp(pagePosition, 0, _views.Count - 1);
        var leftIdx = (int)Math.Floor(clamped);
        var rightIdx = Math.Min(_views.Count - 1, leftIdx + 1);
        for (var i = 0; i < _views.Count; i++)
            _views[i].Visibility = (i == leftIdx || i == rightIdx) ? Visibility.Visible : Visibility.Collapsed;
        _programmaticTargetX = clamped * _pageWidth;
        _pager.ChangeView(_programmaticTargetX, null, null, disableAnimation: true);
        _onProgress?.Invoke(leftIdx, rightIdx, clamped - leftIdx);
    }

    public static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        for (var cur = node; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (ReferenceEquals(cur, ancestor)) return true;
        return false;
    }

    /// <summary>
    /// 在隐藏任意子容器（如非邻页、筛选栏）前先检查当前 XAML 焦点是否位于其中；
    /// 若在其中则先以 Programmatic 迁出到安全非输入控件（如当前页签），
    /// 彻底阻止 WinUI 3 FocusManager 沿视觉树顺延把焦点自动丢进搜索框 TextBox 并弹出搜索栏/软键盘。
    /// </summary>
    public static void EvacuateFocusFrom(DependencyObject collapsingElement, Control? fallbackTarget = null)
    {
        try
        {
            var xamlRoot = (collapsingElement as UIElement)?.XamlRoot ?? fallbackTarget?.XamlRoot;
            if (xamlRoot == null) return;
            if (FocusManager.GetFocusedElement(xamlRoot) is not DependencyObject focused) return;
            if (!IsDescendantOf(focused, collapsingElement)) return;
            if (fallbackTarget != null && fallbackTarget.Visibility == Visibility.Visible && fallbackTarget.IsEnabled)
                fallbackTarget.Focus(FocusState.Programmatic);
        }
        catch { }
    }

    private Control? FindSafeTabFocusTarget()
    {
        if (_tabBar == null) return null;
        Control? firstRadio = null;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(_tabBar);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is RadioButton rb && rb.Visibility == Visibility.Visible && rb.IsEnabled)
            {
                if (rb.IsChecked == true) return rb;
                firstRadio ??= rb;
            }
            var count = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return firstRadio;
    }

    private void EnsureNeighborhoodVisible(int centerIndex)
    {
        if (!_mounted) return;
        _isTabVisibilityTransitioning = true;
        try
        {
            for (var i = 0; i < _views.Count; i++)
            {
                var shouldShow = Math.Abs(i - centerIndex) <= 1;
                var targetVis = shouldShow ? Visibility.Visible : Visibility.Collapsed;
                if (_views[i].Visibility != targetVis)
                {
                    if (targetVis == Visibility.Collapsed)
                        EvacuateFocusFrom(_views[i], FindSafeTabFocusTarget());
                    _views[i].Visibility = targetVis;
                }
                _views[i].TranslationTransition = null;
                if (_views[i].Translation != Vector3.Zero)
                    _views[i].Translation = Vector3.Zero;
                if (shouldShow && _configuredSubtrees.Add(_views[i]))
                    ConfigureVerticalScrollViewersInSubtree(_views[i], AttachChildWheelPreIntercept);
            }
        }
        finally
        {
            _isTabVisibilityTransitioning = false;
        }
    }

    private void OnPagerViewChanging(object? sender, ScrollViewerViewChangingEventArgs e)
    {
        if (!_mounted || _pageWidth <= 1 || _views.Count <= 1) return;

        // 若用户在代码跳转动画途中用手指/触控板接管，立即解除程序化标记并恢复单页吸附
        if (!double.IsNaN(_programmaticTargetX) && Math.Abs(e.FinalView.HorizontalOffset - _programmaticTargetX) > 2.5)
        {
            _programmaticTargetX = double.NaN;
            if (_pager.HorizontalSnapPointsType != SnapPointsType.MandatorySingle)
                _pager.HorizontalSnapPointsType = SnapPointsType.MandatorySingle;
        }

        var offset = e.NextView.HorizontalOffset;
        var pos = Math.Clamp(offset / _pageWidth, 0.0, _views.Count - 1);
        var from = Math.Clamp((int)Math.Floor(pos), 0, _views.Count - 1);
        var to = Math.Clamp(from + 1, 0, _views.Count - 1);
        var frac = Math.Clamp(pos - from, 0.0, 1.0);

        if (_views[from].Visibility != Visibility.Visible) _views[from].Visibility = Visibility.Visible;
        if (_views[to].Visibility != Visibility.Visible) _views[to].Visibility = Visibility.Visible;

        var isProgrammatic = !double.IsNaN(_programmaticTargetX);
        var activeIdx = Math.Clamp(_getIndex(), 0, _views.Count - 1);
        if (!isProgrammatic && Math.Abs(offset - activeIdx * _pageWidth) > 6.0)
            SetDragging(true);

        if (!isProgrammatic)
            _onProgress?.Invoke(from, to, frac);
    }

    private void OnPagerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_mounted || _pageWidth <= 1 || _views.Count <= 1) return;

        var offset = _pager.HorizontalOffset;
        var pos = Math.Clamp(offset / _pageWidth, 0.0, _views.Count - 1);
        var from = Math.Clamp((int)Math.Floor(pos), 0, _views.Count - 1);
        var to = Math.Clamp(from + 1, 0, _views.Count - 1);
        var frac = Math.Clamp(pos - from, 0.0, 1.0);

        if (e.IsIntermediate)
        {
            if (_views[from].Visibility != Visibility.Visible) _views[from].Visibility = Visibility.Visible;
            if (_views[to].Visibility != Visibility.Visible) _views[to].Visibility = Visibility.Visible;
            if (double.IsNaN(_programmaticTargetX))
            {
                var cur = Math.Clamp(_getIndex(), 0, _views.Count - 1);
                if (Math.Abs(offset - cur * _pageWidth) > 6.0)
                    SetDragging(true);
                _onProgress?.Invoke(from, to, frac);
            }
            return;
        }

        // 最终落位完成
        var progTarget = _programmaticTargetX;
        var wasProgrammatic = !double.IsNaN(progTarget);
        _programmaticTargetX = double.NaN;
        if (_pager.HorizontalSnapPointsType != SnapPointsType.MandatorySingle)
            _pager.HorizontalSnapPointsType = SnapPointsType.MandatorySingle;
        SetDragging(false);

        if (wasProgrammatic)
        {
            // 若代码跳转因系统动画微差未精确落到目标页，先按 ScrollableWidth 钳位后再补正，绝不因越界空转把 MandatorySingle 锁死在 None
            var targetIdx = Math.Clamp((int)Math.Round(progTarget / _pageWidth), 0, _views.Count - 1);
            var exactX = Math.Min(targetIdx * _pageWidth, Math.Max(0, _pager.ScrollableWidth));
            if (Math.Abs(offset - exactX) > 1.5)
            {
                _programmaticTargetX = exactX;
                _pager.ChangeView(exactX, null, null, disableAnimation: true);
            }
            EnsureNeighborhoodVisible(Math.Clamp(_getIndex(), 0, _views.Count - 1));
            return;
        }

        var finalIdx = Math.Clamp((int)Math.Round(pos), 0, _views.Count - 1);
        var alignedX = finalIdx * _pageWidth;
        if (Math.Abs(offset - alignedX) > 1.5)
        {
            _programmaticTargetX = alignedX;
            _pager.ChangeView(alignedX, null, null, disableAnimation: false);
        }

        if (finalIdx != _getIndex())
        {
            _committingFromPager = true;
            try
            {
                _lastReportedIndex = finalIdx;
                _setIndex(finalIdx);
            }
            finally
            {
                _committingFromPager = false;
            }
        }
        else
        {
            _onProgress?.Invoke(finalIdx, finalIdx, 0);
        }
        EnsureNeighborhoodVisible(Math.Clamp(_getIndex(), 0, _views.Count - 1));
    }

    private void SetDragging(bool dragging)
    {
        if (_isDragging == dragging) return;
        _isDragging = dragging;
        _anyDragging = dragging;
        if (!dragging)
            _globalSuppressTapUntil = Environment.TickCount64 + 260;
    }

    private void AttachChildWheelPreIntercept(ScrollViewer sv)
    {
        if (sv.Content is UIElement content && _preInterceptTargets.Add(content))
        {
            content.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnChildContentPointerWheelChanged), handledEventsToo: false);
        }
    }

    private void OnChildContentPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_views.Count <= 1 || e.Handled) return;
        var props = e.GetCurrentPoint(_pager).Properties;
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!props.IsHorizontalMouseWheel && !shiftDown) return;

        // Win32 层 24ms 内已处理过同一格横向滚轮则直接吞掉，彻底阻止内层竖向 ScrollViewer 抢先竖滚！
        if (Environment.TickCount64 - WinUiPrecisionTouchpadInput.LastHorizontalWheelTick < 24)
        {
            e.Handled = true;
            return;
        }

        var hDelta = props.IsHorizontalMouseWheel ? props.MouseWheelDelta : -props.MouseWheelDelta;
        if (HandleExternalHorizontalWheel(hDelta))
            e.Handled = true;
    }

    /// <summary>
    /// 防止竖向鼠标滚轮在短页面上意外横向滚动分页器；
    /// 同时把传统鼠标横向倾斜滚轮（IsHorizontalMouseWheel）与 Shift+滚轮收敛为干净的单页步进。
    /// 精密触控板双指滑动走原生 DirectManipulation，不经过此事件，零冲突。
    /// </summary>
    private void OnPagerPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_views.Count <= 1 || e.Handled) return;
        var props = e.GetCurrentPoint(_pager).Properties;
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!props.IsHorizontalMouseWheel && !shiftDown)
        {
            // 绝不允许普通竖向滚轮触发外层横向分页器！
            e.Handled = true;
            return;
        }

        if (Environment.TickCount64 - WinUiPrecisionTouchpadInput.LastHorizontalWheelTick < 24)
        {
            e.Handled = true;
            return;
        }

        var hDelta = props.IsHorizontalMouseWheel ? props.MouseWheelDelta : -props.MouseWheelDelta;
        if (HandleExternalHorizontalWheel(hDelta))
            e.Handled = true;
    }

    /// <summary>
    /// Win32 WM_MOUSEHWHEEL / WM_POINTERHWHEEL / Shift+WM_MOUSEWHEEL 直通入口：
    /// 优先确保横滑翻页 100% 可用，不被内层竖向 ScrollViewer 或鼠标驱动劫持为竖滑；
    /// 若精密触控板正在通过 DirectManipulation 拖拽则静默吞掉尾包避免双跳。
    /// </summary>
    public bool HandleExternalHorizontalWheel(int delta)
    {
        if (_views.Count <= 1 || delta == 0) return false;
        if (_isDragging || Environment.TickCount64 < _globalSuppressTapUntil) return true;

        var now = Environment.TickCount64;
        if (now < _hWheelCooldownUntil) return true;

        if (Math.Sign(_hWheelAccum) != Math.Sign(delta)) _hWheelAccum = 0;
        _hWheelAccum += delta;
        _hWheelReset.Stop();
        _hWheelReset.Start();

        // 阈值 60 兼顾高分辨率平滑侧滚轮（30/60 delta）与标准倾斜滚轮（120 delta），单拨即切页
        if (Math.Abs(_hWheelAccum) >= 60)
        {
            var dir = _hWheelAccum > 0 ? 1 : -1;
            _hWheelAccum = 0;
            _hWheelCooldownUntil = now + 220;
            Step(dir);
        }
        return true;
    }

    /// <summary>
    /// 优先检查当前打开的弹出层/Flyout 中是否存在可横向滚动的 ScrollViewer（如表情包分组条），用侧滚轮平滑横滑。
    /// </summary>
    public static bool TryScrollOpenPopupHorizontal(Window window, int delta, Point screenPoint)
    {
        if (delta == 0 || window.Content is not FrameworkElement root || root.XamlRoot == null) return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
        {
            if (popup.Child != null && TryScrollHorizontalViewer(window, popup.Child, delta, screenPoint))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 优先命中光标下方的原生横向 ScrollViewer（排除外层分页器 _pager 自身），确保鼠标侧滚轮优先左右滚动。
    /// </summary>
    public static bool TryScrollHorizontalViewer(Window window, DependencyObject? searchRoot, int delta, Point screenPoint)
    {
        if (searchRoot == null || delta == 0) return false;

        ScrollViewer? best = null;
        double bestArea = double.MaxValue;
        var stack = new Stack<DependencyObject>();
        stack.Push(searchRoot);
        var visited = new HashSet<DependencyObject>();

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!visited.Add(node)) continue;
            if (node is UIElement ui && ui.Visibility != Visibility.Visible) continue;

            if (node is ScrollViewer sv
                && !ReferenceEquals(sv.Tag, PagerTagMarker)
                && sv.HorizontalScrollMode != ScrollMode.Disabled
                && sv.ScrollableWidth > 1.0
                && WinUiPrecisionTouchpadInput.ContainsViewportPoint(window, sv, screenPoint))
            {
                var area = sv.ActualWidth * sv.ActualHeight;
                if (area > 0 && area < bestArea)
                {
                    bestArea = area;
                    best = sv;
                }
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }

        if (best == null) return false;
        var step = (delta / 120.0) * 140.0;
        var target = Math.Clamp(best.HorizontalOffset + step, 0, best.ScrollableWidth);
        best.ChangeView(target, null, null, disableAnimation: false);
        return true;
    }

    /// <summary>
    /// 非横滑场景兜底：将鼠标侧键横向滚轮转为平滑竖向滚动（仅在调用方显式需要时使用）。
    /// </summary>
    public static bool TryScrollVerticalFallback(Window window, DependencyObject? searchRoot, int delta, Point screenPoint)
    {
        if (searchRoot == null || delta == 0) return false;

        ScrollViewer? best = null;
        double bestArea = double.MaxValue;
        var stack = new Stack<DependencyObject>();
        stack.Push(searchRoot);
        var visited = new HashSet<DependencyObject>();

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!visited.Add(node)) continue;
            if (node is UIElement ui && ui.Visibility != Visibility.Visible) continue;

            if (node is ScrollViewer sv && sv.VerticalScrollMode != ScrollMode.Disabled && sv.ScrollableHeight > 1.0 &&
                WinUiPrecisionTouchpadInput.ContainsViewportPoint(window, sv, screenPoint))
            {
                var area = sv.ActualWidth * sv.ActualHeight;
                if (area > 0 && area < bestArea)
                {
                    bestArea = area;
                    best = sv;
                }
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }

        if (best == null) return false;
        var step = (delta / 120.0) * 110.0;
        var target = Math.Clamp(best.VerticalOffset + step, 0, best.ScrollableHeight);
        best.ChangeView(null, target, null, disableAnimation: false);
        return true;
    }

    public void ConfigureChildScrollViewers()
    {
        for (var i = 0; i < _views.Count; i++)
            ConfigureVerticalScrollViewersInSubtree(_views[i], AttachChildWheelPreIntercept);
    }

    public static void ConfigureVerticalScrollViewersInSubtree(DependencyObject? root, Action<ScrollViewer>? onVerticalConfigured = null)
    {
        if (root == null) return;
        var visited = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!visited.Add(node)) continue;

            if (node is ScrollViewer sv)
            {
                var isHorizontalOnly = sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
                                       && sv.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled;
                if (!isHorizontalOnly)
                {
                    if (sv.HorizontalScrollMode != ScrollMode.Disabled)
                        sv.HorizontalScrollMode = ScrollMode.Disabled;
                    if (sv.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled)
                        sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                    if (sv.IsHorizontalRailEnabled)
                        sv.IsHorizontalRailEnabled = false;
                    if (!sv.IsVerticalRailEnabled)
                        sv.IsVerticalRailEnabled = true;
                    // 核心开关：水平手势链式透传给外层横向分页 ScrollViewer，竖向滚动绝不透传！
                    if (!sv.IsHorizontalScrollChainingEnabled)
                        sv.IsHorizontalScrollChainingEnabled = true;
                    if (sv.IsVerticalScrollChainingEnabled)
                        sv.IsVerticalScrollChainingEnabled = false;
                    if (sv.ZoomMode != ZoomMode.Disabled)
                        sv.ZoomMode = ZoomMode.Disabled;
                    onVerticalConfigured?.Invoke(sv);
                }
            }

            if (node is Panel panel)
            {
                foreach (var child in panel.Children)
                    stack.Push(child);
            }
            else if (node is ContentControl cc && cc.Content is DependencyObject ccChild)
            {
                stack.Push(ccChild);
            }
            else if (node is Border bd && bd.Child is DependencyObject bdChild)
            {
                stack.Push(bdChild);
            }
            else if (node is UserControl uc && uc.Content is DependencyObject ucChild)
            {
                stack.Push(ucChild);
            }

            var visualCount = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < visualCount; i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    public void Step(int direction)
    {
        if (_views.Count <= 1 || direction == 0) return;
        var cur = _getIndex();
        var next = Math.Clamp(cur + Math.Sign(direction), 0, _views.Count - 1);
        if (next != cur)
        {
            _setIndex(next);
            SyncSelectedIndex(next, animate: true);
        }
    }

    private void OnTabBarWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_views.Count <= 1) return;
        var props = e.GetCurrentPoint(_host).Properties;
        if (props.IsHorizontalMouseWheel) return;
        var delta = props.MouseWheelDelta;
        if (delta == 0) return;

        _tabWheelIdle.Stop();
        _tabWheelIdle.Start();
        if (Math.Sign(_tabWheelAccum) != Math.Sign(delta)) _tabWheelAccum = 0;
        _tabWheelAccum += delta;
        if (!_tabWheelConsumed && Math.Abs(_tabWheelAccum) >= 120)
        {
            _tabWheelConsumed = true;
            Step(delta < 0 ? 1 : -1);
        }
        e.Handled = true;
    }

    public void CancelImmediate()
    {
        SetDragging(false);
        _tabWheelIdle.Stop();
        _hWheelReset.Stop();
        _hWheelAccum = 0;
        if (_mounted && _pageWidth > 1 && _views.Count > 1)
        {
            var cur = Math.Clamp(_getIndex(), 0, _views.Count - 1);
            _programmaticTargetX = cur * _pageWidth;
            _pager.ChangeView(_programmaticTargetX, null, null, disableAnimation: true);
            EnsureNeighborhoodVisible(cur);
        }
    }
}
