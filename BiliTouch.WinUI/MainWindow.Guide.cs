using System;
using System.Threading.Tasks;
using BiliTouch.Services;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private void RefreshLibraryPins()
    {
        int pins = CoreSvc.Settings.LibraryPins;
        LibraryShortcuts.Visibility = pins == 0 ? Visibility.Collapsed : Visibility.Visible;
        PinFav.Visibility = (pins & 1) != 0 ? Visibility.Visible : Visibility.Collapsed;
        PinLater.Visibility = (pins & 2) != 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetLibraryPin(int bit, bool enabled)
    {
        var settings = CoreSvc.Settings;
        settings.LibraryPins = enabled ? settings.LibraryPins | bit : settings.LibraryPins & ~bit;
        settings.Save();
        RefreshLibraryPins();
        _settingsPage?.SyncPins();
    }

    private void OnLibraryShortcut(object sender, RoutedEventArgs e)
    {
        SelectNav(2);
        _minePage?.SelectTab(ReferenceEquals(sender, PinFav) ? 2 : 3);
    }

    private void OnDismissGuide(object sender, RoutedEventArgs e) => WelcomeCard.Visibility = Visibility.Collapsed;

    private async void OnStartGuide(object sender, RoutedEventArgs e)
    {
        try { await ShowGuideAsync(); }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private static readonly (string Section, string Icon, string Title, string Hint, string Next)[] Tour =
    [
        ("通用 · 外观", "\uE790", "先挑一个舒服的底色", "点选浅色或深色，看看整页的变化。选「跟随系统」，就能和 Windows 一起切换。", "设置侧栏"),
        ("通用 · 侧栏", "\uE734", "把常看的内容放到手边", "试着勾选「收藏」或「稍后再看」，左侧会出现对应入口。取消勾选也会立即生效。", "选择评论位置"),
        ("通用 · 视频详情", "\uE8A9", "看视频时，评论放在哪儿？", "想边看边聊，选「并排布局」。喜欢向下滚动看评论，选「网页布局」。下次打开视频就会用上。", "调整播放手势"),
        ("播放 · 手势", "\uE815", "让手势合你的习惯", "想用触控板快进、快退，就开启双指横滑。上滑时音量变小？勾选反转音量方向。", "设置续播"),
        ("播放 · 续播", "\uE823", "下次从哪里开始？", "选择「自动续播」就能接着上次看。也可以每次询问，或总是从头播放。左边还能调整每格音量。", "试试超级岛"),
        ("首页 · 超级岛", "\uE721", "把搜索留在岛上", "按住鼠标右键，把上方搜索框拖到左侧亮起的空位，松开即可。动态、收藏和其他页面标题也能这样放。", "完成设置")
    ];

    private int _guideIndex = -1, _guideOrigin, _guideEpoch;
    private (int Tab, double General, double Playback) _guideSaved;
    private FrameworkElement? _guideTarget;
    private ScrollViewer? _guideScroll;
    private bool _guideAdded;
    private bool _guideReady;
    private bool _guideMoving;

    public async Task ShowGuideAsync()
    {
        if (_guideIndex >= 0) return;
        WelcomeCard.Visibility = Visibility.Collapsed;
        _guideOrigin = _activeNav;
        if (_guideOrigin != 3) SelectNav(3);
        _guideSaved = _settingsPage!.GuidePosition;
        await ShowGuideStepAsync(0);
    }

    private async void OnGuideNavigate(object sender, RoutedEventArgs args)
    {
        if (_guideMoving || _guideIndex < 0) return;
        int next = _guideIndex + (ReferenceEquals(sender, GuidePrev) ? -1 : 1);
        if (next >= Tour.Length) { EndGuide(); return; }
        try { await ShowGuideStepAsync(next); }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void OnGuideExit(object sender, RoutedEventArgs args) => EndGuide();

    private void EndGuide()
    {
        if (_guideIndex < 0) return;
        ++_guideEpoch;
        _guideIndex = -1;
        _guideReady = _guideMoving = false;
        GuideDemo.Visibility = Visibility.Collapsed;
        GuideOverlay.Visibility = Visibility.Collapsed;
        DetachGuideTarget();
        _settingsPage?.RestoreGuidePosition(_guideSaved);
        if (_activeNav != _guideOrigin) SelectNav(_guideOrigin);
    }

    private void DetachGuideTarget()
    {
        if (_guideScroll != null)
        {
            _guideScroll.ViewChanged -= OnGuideScroll;
            _settingsPage!.GuideViewport.SizeChanged -= OnGuideResize;
        }
        if (_guideTarget != null) _guideTarget.SizeChanged -= OnGuideResize;
        _guideTarget = null;
        _guideScroll = null;
    }

    private async Task ShowGuideStepAsync(int index)
    {
        var epoch = ++_guideEpoch;
        bool backward = index < _guideIndex;
        _guideIndex = index;
        _guideAdded = false;
        _guideMoving = true;
        _guideReady = false;
        DetachGuideTarget();
        try
        {
            var step = Tour[index];
            bool search = index == Tour.Length - 1;
            GuideOverlay.Visibility = Visibility.Visible;
            GuideDemo.Visibility = Visibility.Collapsed;
            GuideCard.Opacity = 0;
            GuideRing.Visibility = GuideDock.Visibility = Visibility.Collapsed;
            GuideShade.Data = new RectangleGeometry { Rect = new Rect(0,0, RootGrid.ActualWidth, RootGrid.ActualHeight) };
            if (_activeNav != (search ? 0 : 3)) SelectNav(search ? 0 : 3);
            if (search) _guideTarget = _homePage.SearchInputElement;
            else (_guideTarget, _guideScroll) = _settingsPage!.GuideTarget(index);

            GuideKicker.Text = $"{index + 1:D2} / {Tour.Length:D2}     {step.Section}";
            GuideProgress.Maximum = Tour.Length;
            GuideProgress.Value = index + 1;
            GuideIcon.Glyph = step.Icon;
            GuideHeadline.Text = step.Title;
            GuideHint.Text = search && Array.IndexOf(QuickSlots(), null) < 0
                ? "三个位置都已占用。完成后可在岛上选择要移除的任务，腾出空位再用鼠标右键拖入搜索框。"
                : step.Hint;
            if (IsTabletPortrait && index == 1)
                GuideHint.Text = "横屏时，勾选的入口会显示在左侧。竖屏时可以从底部「我的」打开这些页面。";
            if (IsTabletPortrait && search)
            {
                GuideHeadline.Text = "想找什么，就从这里开始";
                GuideHint.Text = "点击上方搜索框就能输入。切换到横屏后，还可以按住鼠标右键把搜索框拖到左侧超级岛。";
            }
            GuidePrev.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
            GuideNext.Content = step.Next;
            RootGrid.UpdateLayout();
            // Wait for the swipe host to attach its live pane before measuring.
            await Task.Yield();
            if (epoch != _guideEpoch) return;
            RootGrid.UpdateLayout();
            bool animate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
            if (_guideScroll != null)
            {
                // The compositor and VerticalOffset don't advance on the same frame.
                // Measure in unscrolled content space and issue only one animated scroll.
                var scroll = _guideScroll;
                double DesiredOffset()
                {
                    var y = _guideTarget.TransformToVisual((UIElement)scroll.Content).TransformPoint(default).Y;
                    return Math.Clamp(y - 24, 0, scroll.ScrollableHeight);
                }
                var offset = DesiredOffset();
                scroll.ChangeView(null, offset, null, !animate);
                for (int n = 0; n < 36 && (Math.Abs(scroll.VerticalOffset - offset) > 1 ||
                    _settingsPage!.GuidePaging); ++n)
                {
                    await Task.Delay(16);
                    if (epoch != _guideEpoch) return;
                }
                scroll.UpdateLayout();
                // A newly realized page or a resize can change content height in flight.
                offset = DesiredOffset();
                if (Math.Abs(scroll.VerticalOffset - offset) > 1)
                {
                    scroll.ChangeView(null, offset, null, true);
                    await Task.Yield();
                    if (epoch != _guideEpoch) return;
                    scroll.UpdateLayout();
                }
                _guideScroll.ViewChanged += OnGuideScroll;
                _settingsPage!.GuideViewport.SizeChanged += OnGuideResize;
            }
            _guideTarget.SizeChanged += OnGuideResize;
            _guideReady = true;
            PositionGuide();
            GuideCard.Opacity = 1;
            if (animate)
            {
                var visual = ElementCompositionPreview.GetElementVisual(GuideCard);
                var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
                fade.Duration = TimeSpan.FromMilliseconds(200);
                fade.InsertKeyFrame(0, 0);
                fade.InsertKeyFrame(1, 1);
                visual.StartAnimation("Opacity", fade);
                var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
                slide.Duration = TimeSpan.FromMilliseconds(265);
                slide.InsertKeyFrame(0, new(backward ? -18 : 18, 0, 0));
                slide.InsertKeyFrame(1, new(0,0,0), visual.Compositor.CreateCubicBezierEasingFunction(new(.18f,.8f), new(.2f,1)));
                ElementCompositionPreview.SetIsTranslationEnabled(GuideCard, true);
                visual.StartAnimation("Translation", slide);
            }
            GuideNext.Focus(FocusState.Programmatic);
        }
        catch
        {
            if (epoch == _guideEpoch) EndGuide();
            throw;
        }
        finally { if (epoch == _guideEpoch) _guideMoving = false; }
    }

    private void OnGuideResize(object sender, SizeChangedEventArgs args) => PositionGuide();
    private void OnGuideScroll(object? sender, ScrollViewerViewChangedEventArgs args) => PositionGuide();

    private void PositionGuide()
    {
        if (!_guideReady || _guideTarget == null || !_guideTarget.IsLoaded) return;
        double w = GuideOverlay.ActualWidth, h = GuideOverlay.ActualHeight;
        if (w < 50 || h < 50) return;
        GuideDemo.Visibility = Visibility.Collapsed;
        var frame = new Rect(0,0,w,h);
        var mask = new PathGeometry { FillRule = FillRule.EvenOdd };
        void Outline(Rect r, double radius)
        {
            var path = new PathFigure { StartPoint = new Point(r.X + radius,r.Y), IsClosed = true };
            void Edge(double x, double y) => path.Segments.Add(new LineSegment { Point = new Point(x, y) });
            void Corner(double x, double y, double toX, double toY) => path.Segments.Add(new QuadraticBezierSegment
                { Point1 = new Point(x,y), Point2 = new Point(toX,toY) });
            Edge(r.Right-radius,r.Top);
            Corner(r.Right,r.Top,r.Right,r.Top+radius);
            Edge(r.Right,r.Bottom-radius);
            Corner(r.Right,r.Bottom,r.Right-radius,r.Bottom);
            Edge(r.Left+radius,r.Bottom);
            Corner(r.Left,r.Bottom,r.Left,r.Bottom-radius);
            Edge(r.Left,r.Top+radius);
            Corner(r.Left,r.Top,r.Left+radius,r.Top);
            mask.Figures.Add(path);
        }
        Outline(frame, 0);
        Rect Highlight(FrameworkElement target, Border ring, int pad)
        {
            var local = new Rect(0,0,target.ActualWidth,target.ActualHeight);
            Rect box;
            if (target == _guideTarget && _guideScroll != null)
            {
                var content = target.TransformToVisual((UIElement)_guideScroll.Content).TransformBounds(local);
                content.Y -= _guideScroll.VerticalOffset;
                box = _settingsPage!.GuideViewport.TransformToVisual(GuideOverlay).TransformBounds(content);
            }
            else box = target.TransformToVisual(GuideOverlay).TransformBounds(local);
            box = new Rect(box.X-pad, box.Y-pad, box.Width+2*pad, box.Height+2*pad);
            if (target == _guideTarget && _guideScroll != null)
            {
                var viewport = _settingsPage!.GuideViewport;
                box.Intersect(viewport.TransformToVisual(GuideOverlay).TransformBounds(
                    new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight)));
            }
            box.Intersect(frame);
            if (box.IsEmpty) { ring.Visibility = Visibility.Collapsed; return box; }
            Outline(box, Math.Min(14,Math.Min(box.Width,box.Height)/2));
            ring.Visibility = Visibility.Visible;
            ring.Width = box.Width;
            ring.Height = box.Height;
            Canvas.SetLeft(ring,box.Left);
            Canvas.SetTop(ring,box.Top);
            return box;
        }
        var focus = Highlight(_guideTarget, GuideRing, 10);
        if (_guideIndex == Tour.Length - 1 && NavRail.Visibility == Visibility.Visible)
        {
            var dock = Highlight(IslandLane, GuideDock, 0);
            GuideDock.Child = null;
            var slots = QuickSlots();
            int index = Array.IndexOf(slots, null);
            if (index >= 0 && _drag == null && dock.Width > 24 && !_guideAdded)
            {
                var y = IslandRail.TransformToVisual(IslandLane).TransformPoint(new Point(0,
                    IslandRail.Padding.Top + index * (_height + IslandRail.Spacing))).Y;
                if (focus.Left - dock.Right > 120 && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
                    ShowDragDemo(new Point(focus.Left-18, focus.Bottom+5),
                        IslandLane.TransformToVisual(GuideOverlay).TransformPoint(new Point(IslandLane.ActualWidth + 14, y + _height/2)));
                GuideDock.Child = new Border
                {
                    Margin = new Thickness(4, Math.Max(0,y-2),4,0),
                    Height = _height, CornerRadius = new CornerRadius(_height/2),
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = IslandMotion.Ink("BiliAccentSoftFillBrush"),
                    Child = new FontIcon { Glyph = "\uE710", FontSize = 15, Foreground = IslandMotion.Ink("BiliAccentTextBrush") },
                };
            }
        }
        else GuideDock.Visibility = Visibility.Collapsed;
        GuideShade.Data = mask;
        GuideCard.Width = Math.Min(420, w - 28);
        GuideCard.Measure(new Size(GuideCard.Width, double.PositiveInfinity));
        double height = GuideCard.DesiredSize.Height;
        double top = focus.Bottom + 16;
        if (focus.IsEmpty) top = (h - height) / 2;
        else if (top + height > h - 10 && focus.Top > h - focus.Bottom) top = focus.Top - height - 16;
        Canvas.SetLeft(GuideCard, Math.Clamp(focus.IsEmpty ? 14 : focus.Right - GuideCard.Width, 14, w - GuideCard.Width - 14));
        Canvas.SetTop(GuideCard, Math.Clamp(top, 8, Math.Max(8, h - height - 8)));
    }

    private void ShowDragDemo(Point start, Point end)
    {
        var via = new Point((start.X+end.X)/2, end.Y+40);
        var curve = new PathGeometry();
        var path = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        path.Segments.Add(new QuadraticBezierSegment { Point1 = via, Point2 = end });
        curve.Figures.Add(path);
        GuideRoute.Data = curve;
        GuideDemo.Visibility = Visibility.Visible;
        ElementCompositionPreview.SetIsTranslationEnabled(GuideCursor, true);
        var visual = ElementCompositionPreview.GetElementVisual(GuideCursor);
        var motion = visual.Compositor.CreateVector3KeyFrameAnimation();
        var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
        motion.Duration = opacity.Duration = TimeSpan.FromSeconds(2.4);
        motion.IterationBehavior = opacity.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Count;
        motion.IterationCount = opacity.IterationCount = 3;
        opacity.InsertKeyFrame(0,0);
        opacity.InsertKeyFrame(.15f,1);
        opacity.InsertKeyFrame(.76f,1);
        opacity.InsertKeyFrame(.92f,0);
        opacity.InsertKeyFrame(1,0);
        var linear = visual.Compositor.CreateLinearEasingFunction();
        for (int j=0; j<=30; ++j)
        {
            double t = j/30.0, q = t*t*(3-2*t), u = 1-q;
            float Axis(double a, double b, double c) => (float)(u*u*a+2*q*u*b+q*q*c);
            motion.InsertKeyFrame((float)t*.75f, new(Axis(start.X,via.X,end.X)-24,Axis(start.Y,via.Y,end.Y)-15,0),linear);
        }
        motion.InsertKeyFrame(1, new((float)end.X-24,(float)end.Y-15,0));
        visual.StartAnimation("Translation", motion);
        visual.StartAnimation("Opacity", opacity);
    }

    private void OnGuideTaskAdded(IslandTask task)
    {
        if (_guideIndex != Tour.Length - 1) return;
        GuideDemo.Visibility = Visibility.Collapsed;
        _guideAdded = true;
        GuideDock.Child = null;
        GuideIcon.Glyph = "\uE73E";
        GuideHeadline.Text = "已经放好了";
        GuideHint.Text = $"「{task.Title}」已加入超级岛。完成引导后点它就能回来，想长期保留可以打开岛上的锁。";
        PositionGuide();
    }
}
