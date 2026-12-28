using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BiliTouch.Services;
using BiliTouch.WinUI.Playback;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;
using WinRT.Interop;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 100% 独立 GPU DirectComposition 合成线程驱动的澎湃 OS 4「一镜到底」引擎：
/// - 全部位移动画（Translation）、缩放（Scale）、等比封面补偿（ArtScale）、真矢量圆角裁剪（CompositionRoundedRectangleGeometry）
///   与不透明度均通过单次原子 CompositionScopedBatch 提交给 DWM 120Hz 独立合成线程；
/// - 动画运行期间 0 次 UI 线程 CompositionTarget.Rendering、0 次 XAML Layout/CornerRadius 重排，
///   即便后台同步构造新窗口或唤醒主窗口焦点，合成帧率依然稳锁满帧 120Hz 绝不掉帧卡顿；
/// - 配合预渲染窗口的零闪屏原子交接（holdOverlay -> BringToFrontAtomic -> dismissOverlay）彻底消除进入闪屏与退出卡顿。
/// </summary>
public static class WinUiSeamlessTransition
{
    public const long AnchorTtlMs = 2600;

    public sealed class SeamlessAnchor
    {
        public required string Bvid { get; init; }
        public string? CoverUrl { get; init; }
        public ImageSource? CoverImage { get; init; }
        public ImageSource? SourceWindowBackdrop { get; set; }
        public required Rect ScreenPixelRect { get; init; }
        public required double CornerRadius { get; init; }
        public int VideoWidth { get; init; }
        public int VideoHeight { get; init; }
        public WeakReference<Window>? SourceWindow { get; init; }
        public WeakReference<FrameworkElement>? SourceElement { get; init; }
        internal WeakReference<Models.VideoItem>? SourceItem { get; init; }

        internal bool Matches(FrameworkElement element) => SourceItem == null ||
            (SourceItem.TryGetTarget(out var item) && ReferenceEquals(element.DataContext, item));

        public required long CapturedAtTick { get; init; }
    }

    private static Window? _mainWindow;
    private static SeamlessAnchor? _pending;
    private static SeamlessAnchor? _lastActive;

    // 主窗口入场 GPU 覆层状态
    private static Grid? _entryOverlay;
    private static Panel? _entryHost;
    private static int _entryGen;
    private static Action<Rect>? _entryRetargetAction;

    // 主窗口退场 GPU 覆层状态
    private static Grid? _returnOverlay;
    private static Panel? _returnHost;
    private static int _returnGen;
    private static Action? _returnPendingComplete;

    public static void RegisterMainWindow(Window window) => _mainWindow = window;
    public static Window? MainWindow => _mainWindow;

    public static bool HasPendingAnchor =>
        _pending != null && Environment.TickCount64 - _pending.CapturedAtTick <= AnchorTtlMs;

    public static bool IsEntryMorphRunning => _entryOverlay != null;
    public static bool IsReturnMorphRunning => _returnOverlay != null;

    public static SeamlessAnchor? CurrentAnchor => _pending ?? _lastActive;

    /// <summary>从被点击的视频封面元素捕获精确屏幕物理像素锚点（兼容任意软件缩放与 DPI）与已解码封面位图。</summary>
    public static SeamlessAnchor? Capture(
        FrameworkElement? coverVisual,
        string? bvid,
        string? coverUrl = null,
        ImageSource? coverImage = null,
        double cornerRadius = 8.0,
        Window? sourceWindow = null,
        int videoWidth = 0,
        int videoHeight = 0,
        bool remember = true)
    {
        if (coverVisual == null || string.IsNullOrWhiteSpace(bvid)) return null;
        if (coverVisual.ActualWidth < 4 || coverVisual.ActualHeight < 4) return null;

        var win = sourceWindow ?? ResolveOwningWindow(coverVisual);
        if (win == null || !TryGetScreenPixelRect(win, coverVisual, out var screenRect)) return null;

        var anchor = new SeamlessAnchor
        {
            Bvid = bvid,
            CoverUrl = coverUrl,
            CoverImage = coverImage,
            ScreenPixelRect = screenRect,
            CornerRadius = Math.Max(0, cornerRadius),
            VideoWidth = videoWidth,
            VideoHeight = videoHeight,
            SourceWindow = new WeakReference<Window>(win),
            SourceElement = new WeakReference<FrameworkElement>(coverVisual),
            SourceItem = coverVisual.DataContext is Models.VideoItem item ? new(item) : null,
            CapturedAtTick = Environment.TickCount64
        };
        if (remember) _pending = _lastActive = anchor;
        return anchor;
    }

    /// <summary>
    /// 按与 PlayerView 完全一致的四态场景算法，预先计算目标播放器窗口内的视频舞台精确矩形（单位：目标窗口自身 DIP）。
    /// </summary>
    public static Rect ComputeTargetVideoStageDip(
        double hostDipW,
        double hostDipH,
        bool isTabletPortrait,
        int videoWidth,
        int videoHeight,
        ImageSource? coverImage = null)
    {
        var w = hostDipW > 100 ? hostDipW : 1280;
        var h = hostDipH > 100 ? hostDipH : 760;
        const double topH = Controls.PlayerView.CaptionHeightDip;
        var bodyH = Math.Max(200, h - topH);

        if (isTabletPortrait || (w > 100 && w < 820))
        {
            var th = Math.Clamp(w * 9.0 / 16.0, 220, Math.Max(260, h * 0.52));
            return new Rect(0, topH, w, th);
        }

        const double sideColW = 400.0;
        var leftW = Math.Max(320, w - sideColW);

        var effW = videoWidth;
        var effH = videoHeight;
        if ((effW <= 0 || effH <= 0) && coverImage is BitmapSource bs && bs.PixelWidth > 0 && bs.PixelHeight > 0)
        {
            if (bs.PixelHeight > bs.PixelWidth * 1.05)
            {
                effW = bs.PixelWidth;
                effH = bs.PixelHeight;
            }
        }

        var isPortraitVideo = effW > 0 && effH > 0 && effH > effW * 1.05;
        if (CoreSvc.Settings.PortraitVideoOptimization && isPortraitVideo)
        {
            var aspect = (double)effW / effH;
            var portraitW = Math.Round(Math.Clamp(bodyH * aspect, 260, Math.Max(280, leftW * 0.56)));
            return new Rect(0, topH, portraitW, bodyH);
        }

        if (CoreSvc.Settings.UseWebPlayerLayout)
        {
            var inlineH = Math.Round(Math.Clamp(leftW * 9.0 / 16.0, 260, Math.Max(300, bodyH - 88)));
            return new Rect(0, topH, leftW, inlineH);
        }

        return new Rect(0, topH, leftW, bodyH);
    }

    public static bool TryGetScreenPixelRect(Window window, FrameworkElement element, out Rect screenRect)
    {
        screenRect = default;
        if (window.Content is not FrameworkElement winRoot || !element.IsLoaded || element.ActualWidth < 4 || element.ActualHeight < 4)
            return false;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero) return false;
            var scale = Math.Max(0.25, WindowChromeHelper.GetDpiScale(window));
            var bounds = ReferenceEquals(element, winRoot)
                ? new Rect(0, 0, winRoot.ActualWidth, winRoot.ActualHeight)
                : element.TransformToVisual(winRoot).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            var pt = new NativePoint
            {
                X = (int)Math.Round(bounds.X * scale),
                Y = (int)Math.Round(bounds.Y * scale)
            };
            if (!ClientToScreen(hwnd, ref pt)) return false;
            screenRect = new Rect(
                pt.X,
                pt.Y,
                Math.Max(8, bounds.Width * scale),
                Math.Max(8, bounds.Height * scale));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static SeamlessAnchor? PeekPending(string? bvid)
    {
        var candidate = _pending;
        if (candidate == null) return null;
        if (!string.IsNullOrWhiteSpace(bvid) && !string.Equals(candidate.Bvid, bvid, StringComparison.OrdinalIgnoreCase))
            return null;
        if (Environment.TickCount64 - candidate.CapturedAtTick > AnchorTtlMs)
            return null;
        return candidate;
    }

    public static bool TryConsume(
        string? bvid,
        Window? targetWindow,
        FrameworkElement targetRoot,
        out SeamlessAnchor anchor,
        out Rect startLocalDipRect)
    {
        anchor = null!;
        startLocalDipRect = default;

        var candidate = _pending;
        _pending = null;
        if (candidate == null) return false;
        if (!string.IsNullOrWhiteSpace(bvid) && !string.Equals(candidate.Bvid, bvid, StringComparison.OrdinalIgnoreCase))
            return false;
        if (Environment.TickCount64 - candidate.CapturedAtTick > AnchorTtlMs)
            return false;

        var win = targetWindow ?? _mainWindow;
        if (win == null) return false;

        if (!TryProjectToLocalDip(candidate.ScreenPixelRect, win, targetRoot, out startLocalDipRect))
            return false;

        anchor = candidate;
        _lastActive = candidate;
        return true;
    }

    public static bool TryProjectToLocalDip(Rect screenPixelRect, Window targetWindow, FrameworkElement targetRoot, out Rect localDip)
    {
        localDip = default;
        try
        {
            var hwnd = WindowNative.GetWindowHandle(targetWindow);
            if (hwnd == IntPtr.Zero || targetWindow.Content is not FrameworkElement winRoot) return false;

            var pt = new NativePoint
            {
                X = (int)Math.Round(screenPixelRect.X),
                Y = (int)Math.Round(screenPixelRect.Y)
            };
            if (!ScreenToClient(hwnd, ref pt)) return false;

            var scale = Math.Max(0.25, WindowChromeHelper.GetDpiScale(targetWindow));
            var winLocalX = pt.X / scale;
            var winLocalY = pt.Y / scale;
            var winLocalW = Math.Max(16, screenPixelRect.Width / scale);
            var winLocalH = Math.Max(16, screenPixelRect.Height / scale);

            if (ReferenceEquals(targetRoot, winRoot))
            {
                localDip = new Rect(winLocalX, winLocalY, winLocalW, winLocalH);
            }
            else
            {
                var gt = winRoot.TransformToVisual(targetRoot);
                localDip = gt.TransformBounds(new Rect(winLocalX, winLocalY, winLocalW, winLocalH));
            }

            var stageW = targetRoot.ActualWidth > 64 ? targetRoot.ActualWidth : 1280;
            var stageH = targetRoot.ActualHeight > 64 ? targetRoot.ActualHeight : 760;
            if (localDip.X < -stageW * 1.5 || localDip.X > stageW * 2.5 || localDip.Y < -stageH * 1.5 || localDip.Y > stageH * 2.5)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 采样临界阻尼澎湃 OS 4 弹簧曲线（ζ=1.0），生成精确归一化的 (t, p) 关键帧，
    /// 供 DWM 120Hz GPU Compositor 线程平滑插值，零 UI 线程回调。
    /// </summary>
    private static readonly (float t, double p)[] EntryCurve = BuildCurve(SpringMotion.HyperOmegaContainer, .28, 20);
    internal const double ReturnSeconds = .34;
    private static readonly (float t, double p)[] ReturnCurve = BuildCurve(17, ReturnSeconds, 40);

    // Normalize the finite spring and cancel its residual velocity at the destination.
    // t²(t-1) and its first derivative are both zero at the origin.
    private static (float t, double p)[] BuildCurve(double omega, double seconds, int steps)
    {
        var samples = new (float t, double p)[steps + 1];
        var k = omega * seconds;
        var extent = 1 - (1+k)*Math.Exp(-k);
        var slope = k*k*Math.Exp(-k);
        for (int i=1; i<=steps; ++i)
        {
            double t = (double)i / steps;
            var kt = k*t;
            var p = (1 - (1+kt)*Math.Exp(-kt) + slope*t*t*(1-t)) / extent;
            samples[i] = ((float)t, Math.Clamp(p,0,1));
        }
        return samples;
    }

    // Sample the same piecewise linear segments as the compositor, including after a second retarget.
    private static double SampleAt((float t,double p)[] curve,double t)
    {
        var x = Math.Clamp(t,0,1)*(curve.Length-1);
        int i = Math.Min((int)x,curve.Length-2);
        return curve[i].p + (curve[i+1].p-curve[i].p)*(x-i);
    }

    /// <summary>
    /// 构建高连续感播放器容器壳体（1:1 匹配真实播放器 顶栏 + 400px 右栏分隔线、主题皮肤底图，
    /// 以及并排 / 网页 / 竖屏三列三种舞台布局骨架），让「一镜到底」展开/收拢全程与真实播放器严丝合缝。
    /// </summary>
    private static (Border shell, Grid? chromeLayer, Border? stageBacking) BuildContinuousPlayerShell(
        double shellW,
        double shellH,
        Rect stageRectInShell,
        string? title,
        bool isTabletPortrait)
    {
        var shellColor = (Application.Current.Resources["BiliAppBackgroundBrush"] as SolidColorBrush)?.Color
            ?? Color.FromArgb(255, 0x18, 0x19, 0x1C);
        var shellOpaque = Color.FromArgb(255, shellColor.R, shellColor.G, shellColor.B);
        var dividerBrush = Application.Current.Resources["BiliDividerBrush"] as Brush
            ?? new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        var fillSoft = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush
            ?? new SolidColorBrush(Color.FromArgb(20, 128, 128, 128));
        var primaryText = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
            ?? new SolidColorBrush(Microsoft.UI.Colors.White);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Controls.PlayerView.CaptionHeightDip) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 顶部 真实播放器顶栏框架（使用轻量缓存 Image 而非临时 Win2D SkinSurfaceControl，杜绝每次开关视频泄漏 GPU 纹理与 CanvasControl）
        var topBarGrid = new Grid();
        if (BiliTouch.WinUI.Services.WinUiThemeManager.IsSkinEnabled)
            AddLightweightSkinBackdrop(topBarGrid, isHeader: true);
        topBarGrid.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "BiliTouch 播放器" : title,
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = primaryText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 260, 0)
        });
        var topBar = new Border
        {
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = topBarGrid
        };
        Grid.SetRow(topBar, 0);

        var chromeLayer = new Grid();
        chromeLayer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Controls.PlayerView.CaptionHeightDip) });
        chromeLayer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        chromeLayer.Children.Add(topBar);

        // 主体区域：左侧黑底视频舞台衬底 + 竖屏中列/网页下方评论底图 + 右侧 400px 信息栏连贯骨架
        var body = new Grid();
        Grid.SetRow(body, 1);
        Border? stageBacking = null;

        if (!isTabletPortrait && shellW >= 720)
        {
            var sideW = Math.Min(400.0, Math.Max(260.0, shellW * 0.32));
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(sideW) });

            var leftArea = new Grid();
            if (BiliTouch.WinUI.Services.WinUiThemeManager.IsPhantomBlade)
                AddLightweightSkinBackdrop(leftArea, isHeader: false);

            stageBacking = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Width = Math.Max(32, stageRectInShell.Width),
                Height = Math.Max(32, stageRectInShell.Height)
            };
            leftArea.Children.Add(stageBacking);
            Grid.SetColumn(leftArea, 0);
            body.Children.Add(leftArea);

            var sideContainer = new Grid();
            if (BiliTouch.WinUI.Services.WinUiThemeManager.IsPhantomBlade)
                AddLightweightSkinBackdrop(sideContainer, isHeader: false);

            var sideStack = new StackPanel { Spacing = 12, Margin = new Thickness(18, 16, 18, 16) };
            // 作者条占位
            var authorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            authorRow.Children.Add(new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), Background = fillSoft });
            var authorMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
            authorMeta.Children.Add(new Border { Width = 110, Height = 12, CornerRadius = new CornerRadius(6), Background = fillSoft, HorizontalAlignment = HorizontalAlignment.Left });
            authorMeta.Children.Add(new Border { Width = 72, Height = 9, CornerRadius = new CornerRadius(4), Background = fillSoft, HorizontalAlignment = HorizontalAlignment.Left });
            authorRow.Children.Add(authorMeta);
            sideStack.Children.Add(authorRow);

            // 标题 + 三连操作卡片骨架
            sideStack.Children.Add(new Border { Height = 18, CornerRadius = new CornerRadius(6), Background = fillSoft });
            sideStack.Children.Add(new Border { Width = 220, Height = 14, CornerRadius = new CornerRadius(5), Background = fillSoft, HorizontalAlignment = HorizontalAlignment.Left });
            var actGrid = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            actGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var c = 0; c < 3; c++)
            {
                var card = new Border { Height = 64, CornerRadius = new CornerRadius(10), Background = fillSoft };
                Grid.SetColumn(card, c);
                actGrid.Children.Add(card);
            }
            sideStack.Children.Add(actGrid);
            sideStack.Children.Add(new Border { Height = 1, Background = dividerBrush, Margin = new Thickness(0, 6, 0, 0) });

            sideContainer.Children.Add(sideStack);
            var sidePanel = new Border
            {
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Child = sideContainer
            };
            Grid.SetColumn(sidePanel, 1);
            body.Children.Add(sidePanel);
        }
        else
        {
            if (BiliTouch.WinUI.Services.WinUiThemeManager.IsPhantomBlade)
                AddLightweightSkinBackdrop(body, isHeader: false);
            stageBacking = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
                VerticalAlignment = VerticalAlignment.Top,
                Height = Math.Max(180, stageRectInShell.Height)
            };
            body.Children.Add(stageBacking);
        }

        chromeLayer.Children.Add(body);
        root.Children.Add(chromeLayer);
        Grid.SetRowSpan(chromeLayer, 2);

        var shell = new Border
        {
            Width = shellW,
            Height = shellH,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(shellOpaque),
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(1),
            Child = root
        };
        return (shell, chromeLayer, stageBacking);
    }

    /// <summary>
    /// 100% GPU DirectComposition 合成线程驱动的入场「一镜到底」：
    /// - 0 次截图、0 次 UI 线程逐帧回调、0 次 CornerRadius 重排；
    /// - 携带真实播放器 顶栏 + 右侧栏连贯壳体，展开全程平滑渐现，彻底消除落位跳出感；
    /// - 配合 DWMWA_CLOAK 后台预渲染 + 原子解除隐身，彻底根治进入闪屏与卡顿。
    /// </summary>
    public static bool PlayEntryMorph(
        Window mainWindow,
        Panel rootPanel,
        SeamlessAnchor anchor,
        Rect targetShellDipRect,
        Rect targetStageDipRect,
        double targetStageRadius = 0.0,
        string? videoTitle = null,
        bool isTabletPortrait = false,
        Action? onBatchStarted = null,
        Action<Action>? onSettled = null)
    {
        if (rootPanel.ActualWidth < 64 || rootPanel.ActualHeight < 64) return false;
        if (targetStageDipRect.Width < 32 || targetStageDipRect.Height < 32) return false;
        StopEntryMorph();
        StopReturnMorph(invokeComplete: true);

        try
        {
            Rect startRect = default;
            if (anchor.SourceElement != null && anchor.SourceElement.TryGetTarget(out var srcEl) &&
                srcEl.IsLoaded && srcEl.Visibility == Visibility.Visible && srcEl.ActualWidth >= 8 && srcEl.ActualHeight >= 8)
            {
                try
                {
                    startRect = srcEl.TransformToVisual(rootPanel).TransformBounds(new Rect(0, 0, srcEl.ActualWidth, srcEl.ActualHeight));
                }
                catch { }
            }
            if (startRect.Width < 8 || startRect.Height < 8)
            {
                if (!TryProjectToLocalDip(anchor.ScreenPixelRect, mainWindow, rootPanel, out startRect))
                    return false;
            }

            var shellStartRect = startRect;
            var shellEndRect = targetShellDipRect.Width >= 64 && targetShellDipRect.Height >= 64
                ? targetShellDipRect
                : new Rect(0, 0, rootPanel.ActualWidth, rootPanel.ActualHeight);

            var startRadius = Math.Max(6.0, anchor.CornerRadius);
            var endRadius = Math.Max(0.0, targetStageRadius);
            var endRect = targetStageDipRect;

            var baseW = Math.Max(16.0, Math.Max(startRect.Width, endRect.Width));
            var baseH = Math.Max(16.0, Math.Max(startRect.Height, endRect.Height));
            var shellW = Math.Max(64.0, shellEndRect.Width);
            var shellH = Math.Max(64.0, shellEndRect.Height);

            var stageInShell = new Rect(
                Math.Max(0, endRect.X - shellEndRect.X),
                Math.Max(0, endRect.Y - shellEndRect.Y),
                endRect.Width,
                endRect.Height);
            var (shell, chromeLayer, stageBacking) = BuildContinuousPlayerShell(shellW, shellH, stageInShell, videoTitle, isTabletPortrait);

            var heroImg = new Image
            {
                Width = baseW,
                Height = baseH,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (anchor.CoverImage != null) heroImg.Source = anchor.CoverImage;
            else if (!string.IsNullOrWhiteSpace(anchor.CoverUrl))
            {
                BiliTouch.WinUI.Services.WinUiImageCache.SetDecodeWidth(heroImg, 640);
                BiliTouch.WinUI.Services.WinUiImageCache.SetUrl(heroImg, anchor.CoverUrl);
            }

            var heroCard = new Grid
            {
                Width = baseW,
                Height = baseH,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black)
            };
            heroCard.Children.Add(heroImg);

            var backdrop = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 6, 8, 12))
            };

            var overlay = new Grid { IsHitTestVisible = true };
            Canvas.SetZIndex(overlay, 125);
            if (rootPanel is Grid rg)
            {
                Grid.SetRowSpan(overlay, Math.Max(1, rg.RowDefinitions.Count));
                Grid.SetColumnSpan(overlay, Math.Max(1, rg.ColumnDefinitions.Count));
            }
            overlay.Children.Add(backdrop);
            overlay.Children.Add(shell);
            overlay.Children.Add(heroCard);
            rootPanel.Children.Add(overlay);
            // Geometry is explicit. Let XAML arrange this layer in the next composition pass.

            var gen = ++_entryGen;
            _entryOverlay = overlay;
            _entryHost = rootPanel;

            ElementCompositionPreview.SetIsTranslationEnabled(shell, true);
            ElementCompositionPreview.SetIsTranslationEnabled(heroCard, true);

            var backdropVisual = ElementCompositionPreview.GetElementVisual(backdrop);
            var shellVisual = ElementCompositionPreview.GetElementVisual(shell);
            var chromeVisual = chromeLayer != null ? ElementCompositionPreview.GetElementVisual(chromeLayer) : null;
            var heroVisual = ElementCompositionPreview.GetElementVisual(heroCard);
            var heroImgVisual = ElementCompositionPreview.GetElementVisual(heroImg);
            var compositor = heroVisual.Compositor;

            shellVisual.CenterPoint = Vector3.Zero;
            heroVisual.CenterPoint = Vector3.Zero;
            heroImgVisual.CenterPoint = new Vector3((float)(baseW * 0.5), (float)(baseH * 0.5), 0f);

            var clipGeom = compositor.CreateRoundedRectangleGeometry();
            clipGeom.Size = new Vector2((float)baseW, (float)baseH);
            heroVisual.Clip = compositor.CreateGeometricClip(clipGeom);

            var startedTicks = Stopwatch.GetTimestamp();
            const double entryDurSec = 0.28;
            var segmentDuration = entryDurSec;
            var segmentCurve = EntryCurve;
            double shellFrom = 0, chromeFrom = 0, dimFrom = 0;
            bool settled = false;

            void LaunchGpuBatch(Rect fromRect, Rect toRect, Rect fromShell, double fromR, double toR, double durSec, double omega)
            {
                var linear = compositor.CreateLinearEasingFunction();
                var duration = TimeSpan.FromSeconds(durSec);
                var samples = omega == SpringMotion.HyperOmegaContainer ? EntryCurve : BuildCurve(omega,durSec,20);
                segmentCurve = samples;
                segmentDuration = durSec;

                var heroPosAnim = compositor.CreateVector3KeyFrameAnimation();
                var heroScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var artScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
                var shellPosAnim = compositor.CreateVector3KeyFrameAnimation();
                var shellScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var shellOpacityAnim = compositor.CreateScalarKeyFrameAnimation();
                var chromeOpacityAnim = compositor.CreateScalarKeyFrameAnimation();
                var backdropOpacityAnim = compositor.CreateScalarKeyFrameAnimation();

                heroPosAnim.Duration = heroScaleAnim.Duration = artScaleAnim.Duration = radiusAnim.Duration =
                    shellPosAnim.Duration = shellScaleAnim.Duration = shellOpacityAnim.Duration =
                    chromeOpacityAnim.Duration = backdropOpacityAnim.Duration = duration;

                foreach (var (t, p) in samples)
                {
                    var rect = SpringMotion.InterpolateRect(fromRect, toRect, p);
                    var sx = Math.Max(0.02, rect.Width / baseW);
                    var sy = Math.Max(0.02, rect.Height / baseH);
                    var (artSx, artSy) = SpringMotion.ComputeAspectPreservingInnerScale(sx, sy);
                    var r = SpringMotion.InterpolateRadius(fromR, toR, p);
                    var rx = (float)Math.Clamp(r / sx, 0, baseW * 0.5);
                    var ry = (float)Math.Clamp(r / sy, 0, baseH * 0.5);

                    heroPosAnim.InsertKeyFrame(t, new Vector3((float)rect.X, (float)rect.Y, 0f), linear);
                    heroScaleAnim.InsertKeyFrame(t, new Vector3((float)sx, (float)sy, 1f), linear);
                    artScaleAnim.InsertKeyFrame(t, new Vector3((float)artSx, (float)artSy, 1f), linear);
                    radiusAnim.InsertKeyFrame(t, new Vector2(rx, ry), linear);

                    var sp = SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.0, 0.88));
                    var sRect = SpringMotion.InterpolateRect(fromShell, shellEndRect, sp);
                    shellPosAnim.InsertKeyFrame(t, new Vector3((float)sRect.X, (float)sRect.Y, 0f), linear);
                    shellScaleAnim.InsertKeyFrame(t, new Vector3((float)Math.Max(0.02, sRect.Width / shellW), (float)Math.Max(0.02, sRect.Height / shellH), 1f), linear);
                    shellOpacityAnim.InsertKeyFrame(t, (float)(0.68 + 0.32 * (shellFrom+(1-shellFrom)*sp)), linear);

                    var cp = SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.22, 0.92));
                    chromeOpacityAnim.InsertKeyFrame(t, (float)(chromeFrom+(1-chromeFrom)*cp), linear);

                    backdropOpacityAnim.InsertKeyFrame(t, (float)((dimFrom+(1-dimFrom)*SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.0, 0.55))) * 0.22), linear);
                }

                startedTicks = Stopwatch.GetTimestamp();
                var myBatchGen = gen;
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                heroVisual.StartAnimation("Translation", heroPosAnim);
                heroVisual.StartAnimation("Scale", heroScaleAnim);
                heroImgVisual.StartAnimation("Scale", artScaleAnim);
                clipGeom.StartAnimation("CornerRadius", radiusAnim);
                shellVisual.StartAnimation("Translation", shellPosAnim);
                shellVisual.StartAnimation("Scale", shellScaleAnim);
                shellVisual.StartAnimation("Opacity", shellOpacityAnim);
                chromeVisual?.StartAnimation("Opacity", chromeOpacityAnim);
                backdropVisual.StartAnimation("Opacity", backdropOpacityAnim);
                batch.End();

                batch.Completed += (_, _) =>
                {
                    if (_entryGen != myBatchGen || !ReferenceEquals(_entryOverlay, overlay)) return;
                    settled = true;
                    Action dismiss = () =>
                    {
                        if (_entryGen == myBatchGen && ReferenceEquals(_entryOverlay, overlay))
                            StopEntryMorph();
                    };
                    if (onSettled != null) onSettled(dismiss);
                    else dismiss();
                };
            }

            _entryRetargetAction = nextEnd =>
            {
                if (_entryGen != gen || !ReferenceEquals(_entryOverlay, overlay)) return;
                if (settled || nextEnd.Width < 32 || nextEnd.Height < 32) return;
                if (Math.Abs(nextEnd.X - endRect.X) < 4 && Math.Abs(nextEnd.Y - endRect.Y) < 4 &&
                    Math.Abs(nextEnd.Width - endRect.Width) < 4 && Math.Abs(nextEnd.Height - endRect.Height) < 4)
                    return;

                var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(startedTicks).TotalSeconds / segmentDuration, 0, 1);
                var progress = SampleAt(segmentCurve,elapsed);
                var sp = SpringMotion.SmoothStep(SpringMotion.StageProgress(progress,0,.88));
                startRect = SpringMotion.InterpolateRect(startRect,endRect,progress);
                shellStartRect = SpringMotion.InterpolateRect(shellStartRect,shellEndRect,sp);
                startRadius = SpringMotion.InterpolateRadius(startRadius,endRadius,progress);
                shellFrom += (1-shellFrom)*sp;
                chromeFrom += (1-chromeFrom)*SpringMotion.SmoothStep(SpringMotion.StageProgress(progress,.22,.92));
                dimFrom += (1-dimFrom)*SpringMotion.SmoothStep(SpringMotion.StageProgress(progress,0,.55));
                endRect = nextEnd;
                if (stageBacking != null)
                {
                    stageBacking.Width = Math.Max(32, nextEnd.Width);
                    stageBacking.Height = Math.Max(32, nextEnd.Height);
                }
                gen = ++_entryGen;
                LaunchGpuBatch(startRect, endRect, shellStartRect, startRadius, endRadius, Math.Max(0.14, segmentDuration * (1.0 - elapsed)), SpringMotion.HyperOmegaInterrupt);
            };

            LaunchGpuBatch(startRect, endRect, shellStartRect, startRadius, endRadius, entryDurSec, SpringMotion.HyperOmegaContainer);

            // 等 1 个 Low 帧把 GPU ScopedBatch 推给 DWM 后，再执行后台窗口预渲染，保证首帧动画丝滑起飞
            if (onBatchStarted != null)
            {
                rootPanel.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_entryGen == gen && ReferenceEquals(_entryOverlay, overlay))
                        onBatchStarted();
                });
            }
            return true;
        }
        catch
        {
            StopEntryMorph();
            return false;
        }
    }

    public static void RetargetEntryMorph(Rect nextTargetStageDipRect) =>
        _entryRetargetAction?.Invoke(nextTargetStageDipRect);

    private static Action? _stopTrackingStage;
    internal static void TrackEntryStage(FrameworkElement stage,Func<Rect> measure)
    {
        _stopTrackingStage?.Invoke();
        void Changed(object sender,SizeChangedEventArgs args)
        {
            if (_entryOverlay!=null && stage.IsLoaded) RetargetEntryMorph(measure());
        }
        stage.SizeChanged+=Changed;
        _stopTrackingStage=()=>stage.SizeChanged-=Changed;
    }

    public static void StopEntryMorph()
    {
        _stopTrackingStage?.Invoke();
        _stopTrackingStage=null;
        _entryGen++;
        _entryRetargetAction = null;
        if (_entryOverlay != null && _entryHost != null)
        {
            try { _entryHost.Children.Remove(_entryOverlay); } catch { }
        }
        _entryOverlay = null;
        _entryHost = null;
    }

#if WINDOWS
    // 同一 UI 线程的两个窗口共用 Compositor。镜像实际内容树，保留视频、弹幕与面板当前状态，
    // 不读取 GPU 像素，也不在退出时重新构造加载界面。镜像随返回覆层一同释放。
    private static SpriteVisual? MirrorForReturn(FrameworkElement? source, FrameworkElement host)
    {
        if (source is not { IsLoaded: true, ActualWidth: > 1, ActualHeight: > 1 }) return null;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(source);
            var compositor = visual.Compositor;
            var surface = compositor.CreateVisualSurface();
            surface.SourceVisual = visual;
            surface.SourceSize = new((float)source.ActualWidth, (float)source.ActualHeight);
            var brush = compositor.CreateSurfaceBrush(surface);
            brush.Stretch = CompositionStretch.Fill;
            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = new((float)host.Width, (float)host.Height);
            sprite.Brush = brush;
            ElementCompositionPreview.SetElementChildVisual(host, sprite);
            return sprite;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Return surface unavailable: {ex.Message}");
            return null;
        }
    }

#endif
    /// <summary>主窗口先提交与播放器重合的画面，再接管收拢动画，临近落点时淡入卡片封面。</summary>
    public static bool PlayReturnMorph(
        Window targetWindow,
        Panel rootPanel,
        Rect startScreenRect,
        double startRadius,
        ImageSource? coverImage,
        string? coverUrl,
        SeamlessAnchor? anchor,
        Rect? playerWindowScreenRect = null,
        Action? onReadyToHideSource = null,
        Action? onComplete = null, bool fromPull = false,
        FrameworkElement? stage = null, FrameworkElement? player = null, MpvSwapChainEngine? engine = null)
    {
        if (rootPanel.ActualWidth < 64 || rootPanel.ActualHeight < 64) return false;
        StopEntryMorph();
        StopReturnMorph(invokeComplete: true);

        try
        {
            if (!TryProjectToLocalDip(startScreenRect, targetWindow, rootPanel, out var startRect))
                return false;

            var rootW = rootPanel.ActualWidth;
            var rootH = rootPanel.ActualHeight;
            var shellStartRect = new Rect(0, 0, rootW, rootH);
            if (playerWindowScreenRect is { Width: > 16, Height: > 16 } pwRect &&
                TryProjectToLocalDip(pwRect, targetWindow, rootPanel, out var projectedShell))
            {
                shellStartRect = projectedShell;
            }

            Rect endRect = default;
            double endRadius = 8.0;
            FrameworkElement? liveSourceEl = null;

            if (anchor != null)
            {
                endRadius = Math.Max(6.0, anchor.CornerRadius);
                if (anchor.SourceElement != null && anchor.SourceElement.TryGetTarget(out var el) &&
                    anchor.Matches(el) && el.IsLoaded && el.XamlRoot == rootPanel.XamlRoot && el.Visibility == Visibility.Visible && el.ActualWidth >= 8 && el.ActualHeight >= 8)
                {
                    try
                    {
                        endRect = el.TransformToVisual(rootPanel).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                        liveSourceEl = el;
                    }
                    catch { }
                }
                if ((endRect.Width < 8 || endRect.Height < 8) && anchor.ScreenPixelRect.Width >= 8)
                {
                    TryProjectToLocalDip(anchor.ScreenPixelRect, targetWindow, rootPanel, out endRect);
                }
            }

            if (endRect.Width < 8 || endRect.Height < 8 || endRect.Right <= 0 || endRect.Left >= rootW || endRect.Bottom <= 0 || endRect.Top >= rootH)
            {
                liveSourceEl = null;
                var cw = Math.Clamp(rootW * 0.22, 220, 340);
                var ch = cw * 9.0 / 16.0;
                endRect = new Rect((rootW - cw) * 0.5, (rootH - ch) * 0.5, cw, ch);
            }

            var baseW = Math.Max(16.0, Math.Max(startRect.Width, endRect.Width));
            var baseH = Math.Max(16.0, Math.Max(startRect.Height, endRect.Height));
            var shellW = Math.Max(16.0, shellStartRect.Width);
            var shellH = Math.Max(16.0, shellStartRect.Height);

            var shell = new Border
            {
                Width = shellW, Height = shellH,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            // A pulled-out viewport no longer includes the surrounding window.
#if WINDOWS
            if (!fromPull) MirrorForReturn(player, shell);
#endif

            // 用起点舞台比例绘制视频，封面则独立按原图比例裁切。复用舞台裁切会让
            // 非 16:9 窗口的封面在交给真实卡片时突然改变取景。
            if (liveSourceEl != null && anchor?.CoverImage != null) coverImage = anchor.CoverImage;
            var artwork = coverImage as BitmapSource;
            var hasPixels = artwork is { PixelWidth: > 0, PixelHeight: > 0 };
            double aspect = hasPixels ? (double)artwork!.PixelWidth / artwork.PixelHeight : baseW / baseH;
            (double X, double Y) CoverScale(Rect rect) =>
                (Math.Max(1, aspect * rect.Height / rect.Width), Math.Max(1, rect.Width / (aspect * rect.Height)));

            var heroImg = new Image
            {
                Width = baseW,
                Height = baseH,
                Stretch = hasPixels ? Stretch.Fill : Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (coverImage != null) heroImg.Source = coverImage;
            else if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                BiliTouch.WinUI.Services.WinUiImageCache.SetDecodeWidth(heroImg, 540);
                BiliTouch.WinUI.Services.WinUiImageCache.SetUrl(heroImg, coverUrl);
            }

            var heroCard = new Grid
            {
                Width = baseW,
                Height = baseH,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Black)
            };
            heroCard.Children.Add(heroImg);
            Visual? frame = null;
#if WINDOWS
            if (stage is { ActualWidth: > 0, ActualHeight: > 0 } && engine != null)
            {
                var video = new SwapChainPanel { Width = stage.ActualWidth, Height = stage.ActualHeight };
                var picture = new Viewbox { Width = baseW, Height = baseH, Stretch = Stretch.Fill, Child = video };
                heroCard.Children.Add(picture);
                BiliTouch.WinUI.MainWindow.MarkMotion("mirrorStart");
                if (engine.TryMirrorFrame(video))
                {
                    BiliTouch.WinUI.MainWindow.MarkMotion("mirrorReady");
                    _returnVideo = video;
                    frame = ElementCompositionPreview.GetElementVisual(picture);
                    frame.CenterPoint = new((float)(baseW / 2), (float)(baseH / 2), 0);
                }
                else
                {
                    BiliTouch.WinUI.MainWindow.MarkMotion("coverFallback");
                    heroCard.Children.Remove(picture);
                }
            }

#endif
            var backdrop = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 6, 8, 12))
            };

            var overlay = new Grid { IsHitTestVisible = false };
            Canvas.SetZIndex(overlay, 125);
            if (rootPanel is Grid rg)
            {
                Grid.SetRowSpan(overlay, Math.Max(1, rg.RowDefinitions.Count));
                Grid.SetColumnSpan(overlay, Math.Max(1, rg.ColumnDefinitions.Count));
            }
            overlay.Children.Add(backdrop);
            overlay.Children.Add(shell);
            overlay.Children.Add(heroCard);
            rootPanel.Children.Add(overlay);
            // Geometry is explicit. Let XAML arrange this layer in the next composition pass.

            var gen = ++_returnGen;
            _returnOverlay = overlay;
            _returnHost = rootPanel;
            _returnPendingComplete = onComplete;

            ElementCompositionPreview.SetIsTranslationEnabled(shell, true);
            ElementCompositionPreview.SetIsTranslationEnabled(heroCard, true);

            var backdropVisual = ElementCompositionPreview.GetElementVisual(backdrop);
            var shellVisual = ElementCompositionPreview.GetElementVisual(shell);
            var heroVisual = ElementCompositionPreview.GetElementVisual(heroCard);
            var heroImgVisual = ElementCompositionPreview.GetElementVisual(heroImg);
            var compositor = heroVisual.Compositor;

            shellVisual.CenterPoint = Vector3.Zero;
            heroVisual.CenterPoint = Vector3.Zero;
            heroImgVisual.CenterPoint = new Vector3((float)(baseW * 0.5), (float)(baseH * 0.5), 0f);

            var clipGeom = compositor.CreateRoundedRectangleGeometry();
            clipGeom.Size = new Vector2((float)baseW, (float)baseH);
            heroVisual.Clip = compositor.CreateGeometricClip(clipGeom);

            // 先锁定精确 p=0 初始状态，使主窗口在播放器隐藏前已提交严丝合缝的首帧
            var initSx = Math.Max(0.02, startRect.Width / baseW);
            var initSy = Math.Max(0.02, startRect.Height / baseH);
            var (initArtSx, initArtSy) = CoverScale(startRect);
            heroVisual.Properties.InsertVector3("Translation", new((float)startRect.X, (float)startRect.Y, 0f));
            heroVisual.Scale = new Vector3((float)initSx, (float)initSy, 1f);
            heroImgVisual.Scale = new Vector3((float)initArtSx, (float)initArtSy, 1f);
            clipGeom.CornerRadius = new Vector2(
                (float)Math.Clamp(startRadius / initSx, 0, baseW * 0.5),
                (float)Math.Clamp(startRadius / initSy, 0, baseH * 0.5));
            shellVisual.Properties.InsertVector3("Translation", new((float)shellStartRect.X, (float)shellStartRect.Y, 0f));
            shellVisual.Scale = Vector3.One;
            shellVisual.Opacity = 1f;
            backdropVisual.Opacity = 0.22f;

            void StartReturnBatch()
            {
                if (_returnGen != gen || !ReferenceEquals(_returnOverlay, overlay)) return;

                var returnDurSec = ReturnSeconds;
                var duration = TimeSpan.FromSeconds(returnDurSec);
                var linear = compositor.CreateLinearEasingFunction();
                var samples = ReturnCurve;

                var heroPosAnim = compositor.CreateVector3KeyFrameAnimation();
                var heroScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var artScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var videoScale = frame == null ? null : compositor.CreateVector3KeyFrameAnimation();
                if (videoScale != null) videoScale.Duration = duration;
                var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
                var shellPosAnim = compositor.CreateVector3KeyFrameAnimation();
                var shellScaleAnim = compositor.CreateVector3KeyFrameAnimation();
                var shellOpacityAnim = compositor.CreateScalarKeyFrameAnimation();
                var videoOpacity = compositor.CreateScalarKeyFrameAnimation();
                videoOpacity.InsertKeyFrame(0, 1);
                videoOpacity.InsertKeyFrame(.32f, 1);
                videoOpacity.InsertKeyFrame(.88f, heroImg.Source != null ? 0 : 1);
                var backdropOpacityAnim = compositor.CreateScalarKeyFrameAnimation();

                heroPosAnim.Duration = heroScaleAnim.Duration = artScaleAnim.Duration = radiusAnim.Duration =
                    shellPosAnim.Duration = shellScaleAnim.Duration = shellOpacityAnim.Duration =
                    videoOpacity.Duration = backdropOpacityAnim.Duration = duration;

                foreach (var (t, spring) in samples)
                {
                    var p=fromPull ? 1-Math.Pow(1-t,2.4) : spring;
                    var rect = SpringMotion.InterpolateRect(startRect, endRect, p);
                    if (fromPull) rect.Y+=Math.Min(58,rootH*.07)*4*p*(1-p);
                    var sx = Math.Max(0.02, rect.Width / baseW);
                    var sy = Math.Max(0.02, rect.Height / baseH);
                    var (artSx, artSy) = CoverScale(rect);
                    if (videoScale != null)
                    {
                        var (vx, vy) = SpringMotion.ComputeAspectPreservingInnerScale(sx, sy);
                        videoScale.InsertKeyFrame(t, new((float)vx, (float)vy, 1), linear);
                    }
                    var r = SpringMotion.InterpolateRadius(startRadius, endRadius, p);
                    var rx = (float)Math.Clamp(r / sx, 0, baseW * 0.5);
                    var ry = (float)Math.Clamp(r / sy, 0, baseH * 0.5);

                    heroPosAnim.InsertKeyFrame(t, new Vector3((float)rect.X, (float)rect.Y, 0f), linear);
                    heroScaleAnim.InsertKeyFrame(t, new Vector3((float)sx, (float)sy, 1f), linear);
                    artScaleAnim.InsertKeyFrame(t, new Vector3((float)artSx, (float)artSy, 1f), linear);
                    radiusAnim.InsertKeyFrame(t, new Vector2(rx, ry), linear);

                    // Keep the stage inside the shell registered to the foreground video at every sample.
                    var sRect = new Rect(rect.X - (startRect.X - shellStartRect.X) * rect.Width / startRect.Width,
                        rect.Y - (startRect.Y - shellStartRect.Y) * rect.Height / startRect.Height,
                        shellW * rect.Width / startRect.Width, shellH * rect.Height / startRect.Height);
                    shellPosAnim.InsertKeyFrame(t, new Vector3((float)sRect.X, (float)sRect.Y, 0f), linear);
                    shellScaleAnim.InsertKeyFrame(t, new Vector3((float)Math.Max(0.02, sRect.Width / shellW), (float)Math.Max(0.02, sRect.Height / shellH), 1f), linear);
                    shellOpacityAnim.InsertKeyFrame(t, (float)(1.0 - SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.14, 0.80))), linear);
                    backdropOpacityAnim.InsertKeyFrame(t, (float)((1.0 - SpringMotion.SmoothStep(SpringMotion.StageProgress(p, 0.0, 0.72))) * 0.22), linear);
                }

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                heroVisual.StartAnimation("Translation", heroPosAnim);
                heroVisual.StartAnimation("Scale", heroScaleAnim);
                heroImgVisual.StartAnimation("Scale", artScaleAnim);
                clipGeom.StartAnimation("CornerRadius", radiusAnim);
                shellVisual.StartAnimation("Translation", shellPosAnim);
                shellVisual.StartAnimation("Scale", shellScaleAnim);
                shellVisual.StartAnimation("Opacity", shellOpacityAnim);
                if (videoScale != null) frame!.StartAnimation("Scale", videoScale);
                frame?.StartAnimation("Opacity", videoOpacity);
                // 在最后几帧逐步交还真实卡片的角标、悬停缩放与像素取整差异。
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.Duration = duration;
                fade.InsertKeyFrame(liveSourceEl == null || heroImg.Source == null ? .64f : .79f, 1);
                fade.InsertKeyFrame(1, 0);
                heroVisual.StartAnimation("Opacity", fade);
                backdropVisual.StartAnimation("Opacity", backdropOpacityAnim);
                var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ReturnSeconds + .35) };
                void Land()
                {
                    watchdog.Stop();
                    if (_returnGen != gen || !ReferenceEquals(_returnOverlay, overlay)) return;
                    StopReturnMorph(invokeComplete: true);
                    if (liveSourceEl != null && anchor?.Matches(liveSourceEl) == true)
                        SpringMotion.CardScale(liveSourceEl, landing: true);
                }
                batch.Completed += (_, _) => rootPanel.DispatcherQueue.TryEnqueue(Land);
                watchdog.Tick += (_, _) => Land();
                _returnCancelLaunch = watchdog.Stop;
                watchdog.Start();
                batch.End();
            }

            // Commit the stationary proxy first. Activating a covered HWND can
            // block for multiple frames, so no animation clock runs across it.
            var renderTicks = 0;
            var launched = false;
            EventHandler<object>? onRendered = null;
            DispatcherTimer? safetyTimer = null;

            void CancelLaunch()
            {
                launched = true;
                if (onRendered != null) CompositionTarget.Rendering -= onRendered;
                onRendered = null;
                safetyTimer?.Stop();
                safetyTimer = null;
            }

            void LaunchOnce()
            {
                if (launched || _returnGen != gen) return;
                CancelLaunch();
                _returnCancelLaunch = null;
                var hide = _returnPendingHideSource;
                _returnPendingHideSource = null;
                try
                {
                    hide?.Invoke();
                    if (!rootPanel.DispatcherQueue.TryEnqueue(StartReturnBatch)) StartReturnBatch();
                }
                catch (Exception)
                {
                    if (_returnGen == gen) StopReturnMorph(invokeComplete: true);
                }
            }

            _returnPendingHideSource = onReadyToHideSource;
            _returnCancelLaunch = CancelLaunch;

            onRendered = (_, _) =>
            {
                renderTicks++;
                // WinUI forbids HWND activation/visibility changes inside the protected draw tick.
                // LaunchOnce checks the generation again after the dispatch boundary.
                if (renderTicks == (fromPull ? 1 : 2)) rootPanel.DispatcherQueue.TryEnqueue(LaunchOnce);
            };
            CompositionTarget.Rendering += onRendered;
            safetyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(48) };
            safetyTimer.Tick += (_, _) => LaunchOnce();
            safetyTimer.Start();
            return true;
        }
        catch
        {
            var hideCb = _returnPendingHideSource ?? onReadyToHideSource;
            _returnPendingHideSource = null;
            hideCb?.Invoke();
            StopReturnMorph(invokeComplete: true);
            return false;
        }
    }

#if WINDOWS
    private static SwapChainPanel? _returnVideo;
#endif
    private static Action? _returnPendingHideSource;
    private static Action? _returnCancelLaunch;

    private static void AddLightweightSkinBackdrop(Grid host, bool isHeader)
    {
        var key = BiliTouch.WinUI.Services.WinUiThemeManager.IsPhantomBlade
            ? (isHeader ? "weave" : "paper")
            : "head_bg";
        var src = BiliTouch.WinUI.Services.WinUiThemeManager.GetSkinImage(key);
        if (src == null) return;
        host.Children.Add(new Image
        {
            Source = src,
            Stretch = Stretch.UniformToFill,
            Opacity = isHeader ? 0.24 : 0.14,
            IsHitTestVisible = false
        });
    }

    public static void StopReturnMorph(bool invokeComplete = false)
    {
        _returnGen++;
        var cancel = _returnCancelLaunch;
        _returnCancelLaunch = null;
        cancel?.Invoke();
#if WINDOWS
        if (_returnVideo is { } video)
        {
            _returnVideo = null;
            MpvSwapChainEngine.ReleaseMirror(video);
        }
#endif
        if (_returnOverlay != null && _returnHost != null)
        {
            try { _returnHost.Children.Remove(_returnOverlay); } catch { }
        }
        _returnOverlay = null;
        _returnHost = null;
        var hideCb = _returnPendingHideSource;
        _returnPendingHideSource = null;
        var cb = _returnPendingComplete;
        _returnPendingComplete = null;
        if (invokeComplete)
        {
            hideCb?.Invoke();
            cb?.Invoke();
        }
    }

    private static Window? ResolveOwningWindow(FrameworkElement el)
    {
        if (_mainWindow?.Content is FrameworkElement mainRoot && ReferenceEquals(el.XamlRoot, mainRoot.XamlRoot))
            return _mainWindow;
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);
}
