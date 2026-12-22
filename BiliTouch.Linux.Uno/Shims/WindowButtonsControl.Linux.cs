using System;
using System.Runtime.InteropServices;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Controls;

public sealed partial class WindowButtonsControl : UserControl
{
    private Window? _hostWindow;
    private bool _closeHovered;
    private bool _windowClosed;
    private bool _closePointerDown;
    private bool _closeTriggered;

    public Brush? CustomIconBrush { get; set; }
    public Brush? CustomHoverBrush { get; set; }
    public Func<bool>? CloseOverride { get; set; }

    public WindowButtonsControl()
    {
        InitializeComponent();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && WinUiThemeManager.ResolveLinuxSymbolFont() is { } sf)
        {
            MinGlyph.FontFamily = sf;
            MaxGlyph.FontFamily = sf;
            CloseGlyph.FontFamily = sf;
        }
        Loaded += (_, _) =>
        {
            if (_windowClosed) return;
            WinUiThemeManager.ThemeChanged -= RefreshVisuals;
            WinUiThemeManager.SkinChanged -= RefreshVisuals;
            WinUiThemeManager.ThemeChanged += RefreshVisuals;
            WinUiThemeManager.SkinChanged += RefreshVisuals;
            RefreshVisuals();
            UpdateMaxGlyph();
        };
        Unloaded += (_, _) => DetachEvents();
    }

    private void DetachEvents()
    {
        WinUiThemeManager.ThemeChanged -= RefreshVisuals;
        WinUiThemeManager.SkinChanged -= RefreshVisuals;
        if (_hostWindow != null)
        {
            _hostWindow.Closed -= OnHostWindowClosed;
            if (_hostWindow.AppWindow != null)
                _hostWindow.AppWindow.Changed -= OnAppWindowChanged;
        }
    }

    private void OnHostWindowClosed(object sender, WindowEventArgs args)
    {
        _windowClosed = true;
        DetachEvents();
        _hostWindow = null;
    }

    public void AttachWindow(Window window)
    {
        if (_hostWindow != null)
        {
            _hostWindow.Closed -= OnHostWindowClosed;
            if (_hostWindow.AppWindow != null)
                _hostWindow.AppWindow.Changed -= OnAppWindowChanged;
        }
        _windowClosed = false;
        _hostWindow = window;
        _hostWindow.Closed += OnHostWindowClosed;
        if (_hostWindow.AppWindow != null)
            _hostWindow.AppWindow.Changed += OnAppWindowChanged;
        UpdateMaxGlyph();
        RefreshVisuals();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange)
            DispatcherQueue.TryEnqueue(UpdateMaxGlyph);
    }

    private Brush EffectiveIconBrush =>
        CustomIconBrush ?? (Application.Current.Resources["BiliTextPrimaryBrush"] as Brush) ?? new SolidColorBrush(Colors.Black);

    private Brush EffectiveHoverBrush =>
        CustomHoverBrush ?? (Application.Current.Resources["BiliControlFillHoverBrush"] as Brush) ?? new SolidColorBrush(Colors.Gray);

    public void RefreshVisuals()
    {
        if (_windowClosed) return;
        var icon = EffectiveIconBrush;
        MinGlyph.Foreground = icon;
        MaxGlyph.Foreground = icon;
        CloseGlyph.Foreground = _closeHovered
            ? (Application.Current.Resources["BiliTextOnAccentBrush"] as Brush ?? icon)
            : icon;

        var phantom = WinUiThemeManager.IsPhantomBlade;
        CloseGlyph.Visibility = phantom ? Visibility.Collapsed : Visibility.Visible;
        PhantomCloseImg.Visibility = phantom ? Visibility.Visible : Visibility.Collapsed;
        if (phantom)
        {
            var closeBrush = _closeHovered
                ? (Application.Current.Resources["BiliTextOnAccentBrush"] as SolidColorBrush)
                : (icon as SolidColorBrush);
            var tint = closeBrush?.Color ?? (WinUiThemeManager.IsDark
                ? Windows.UI.Color.FromArgb(255, 244, 244, 244)
                : Windows.UI.Color.FromArgb(255, 26, 26, 26));
            PhantomCloseImg.Source = SkinGlyphControl.LoadTintedAsset("close-icon", tint, cropAlpha: false);
        }
    }

    private bool IsHostMaximized()
    {
        if (_hostWindow == null) return false;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return X11WindowInterop.IsMaximized(_hostWindow);
        return _hostWindow.AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
    }

    private void UpdateMaxGlyph()
    {
        if (_windowClosed) return;
        var maximized = IsHostMaximized();
        MaxGlyph.Text = maximized ? "\uE923" : "\uE922";
        ToolTipService.SetToolTip(BtnMax, maximized ? "向下还原" : "最大化");
    }

    private void OnMinClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_hostWindow?.AppWindow?.Presenter is OverlappedPresenter p)
                p.Minimize();
        }
        catch { }
    }

    private void OnMaxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_hostWindow == null) return;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var wantMax = !X11WindowInterop.IsMaximized(_hostWindow);
                X11WindowInterop.SetMaximized(_hostWindow, wantMax);
                MaxGlyph.Text = wantMax ? "\uE923" : "\uE922";
                ToolTipService.SetToolTip(BtnMax, wantMax ? "向下还原" : "最大化");
                // KWin 处理完 _NET_WM_STATE 后再校准一次真实状态
                var q = DispatcherQueue;
                _ = System.Threading.Tasks.Task.Delay(140).ContinueWith(_ =>
                {
                    try { q?.TryEnqueue(UpdateMaxGlyph); } catch { }
                }, System.Threading.Tasks.TaskScheduler.Default);
                return;
            }

            if (_hostWindow.AppWindow?.Presenter is OverlappedPresenter p)
            {
                if (p.State == OverlappedPresenterState.Maximized) p.Restore();
                else p.Maximize();
                UpdateMaxGlyph();
            }
        }
        catch { }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        TriggerClose();
    }

    private void TriggerClose()
    {
        if (_closeTriggered || _windowClosed) return;
        if (CloseOverride?.Invoke() == true) return;
        var win = _hostWindow;
        if (win == null) return;
        _closeTriggered = true;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            X11WindowInterop.DisposeHostedWebViews(win);
        try { win.Close(); } catch { }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            X11WindowInterop.WakeWindowEventLoop(win);
    }

    private void OnNormalBtnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = EffectiveHoverBrush;
    }

    private void OnNormalBtnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b)
        {
            b.Background = new SolidColorBrush(Colors.Transparent);
            b.Opacity = 1.0;
        }
    }

    private void OnNormalBtnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Opacity = 0.7;
    }

    private void OnNormalBtnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Opacity = 1.0;
    }

    private void OnClosePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _closeHovered = true;
        BtnClose.Background = Application.Current.Resources["BiliAccentBrush"] as Brush;
        RefreshVisuals();
    }

    private void OnClosePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _closeHovered = false;
        BtnClose.Background = new SolidColorBrush(Colors.Transparent);
        RefreshVisuals();
    }

    private void OnClosePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _closePointerDown = true;
        BtnClose.Background = Application.Current.Resources["BiliAccentPressedBrush"] as Brush;
    }

    private void OnClosePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var wasDown = _closePointerDown;
        _closePointerDown = false;
        BtnClose.Background = _closeHovered
            ? Application.Current.Resources["BiliAccentBrush"] as Brush
            : new SolidColorBrush(Colors.Transparent);

        // 兜底：部分内嵌原生子窗（如 WebView2 BrowserWindow）上 Button.Click 可能因焦点切换未派发，抬手命中关闭区即兜底关窗
        if (wasDown && RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && !_closeTriggered)
        {
            try
            {
                var pt = e.GetCurrentPoint(BtnClose).Position;
                if (pt.X >= -4 && pt.Y >= -4 && pt.X <= BtnClose.ActualWidth + 4 && pt.Y <= BtnClose.ActualHeight + 4)
                    DispatcherQueue?.TryEnqueue(TriggerClose);
            }
            catch { }
        }
    }
}
