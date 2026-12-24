using System;
using System.Runtime.InteropServices;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace BiliTouch.WinUI.Controls;

public sealed partial class WindowButtonsControl : UserControl
{
    private Window? _hostWindow;
    private bool _closeHovered;

    public Brush? CustomIconBrush { get; set; }
    public Brush? CustomHoverBrush { get; set; }
    /// <summary>自定义关闭拦截回调（如播放器逆向一镜到底）；返回 true 表示由宿主接管关闭流程。</summary>
    public Func<bool>? CloseOverride { get; set; }

    private bool _windowClosed;

    public WindowButtonsControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_windowClosed) return;
            WinUiThemeManager.ThemeChanged -= RefreshVisuals;
            WinUiThemeManager.SkinChanged -= RefreshVisuals;
            WinUiThemeManager.ThemeChanged += RefreshVisuals;
            WinUiThemeManager.SkinChanged += RefreshVisuals;
            RefreshVisuals();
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

    private int _closeRevision;

    public void RefreshVisuals()
    {
        var revision = ++_closeRevision;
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
            LoadCloseIconAsync(tint, revision);
        }
    }

    private async void LoadCloseIconAsync(Windows.UI.Color tint, int revision)
    {
        var pending = SkinGlyphControl.LoadTintedAssetAsync("close-icon", tint, cropAlpha: false);
        if (!pending.IsCompletedSuccessfully && PhantomCloseImg.Source == null)
            CloseGlyph.Visibility = Visibility.Visible;
        var icon = await pending;
        if (_windowClosed || revision != _closeRevision) return;
        PhantomCloseImg.Source = icon;
        CloseGlyph.Visibility = icon == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMaxGlyph()
    {
        var maximized = _hostWindow?.AppWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        MaxGlyph.Text = maximized ? "\uE923" : "\uE922";
        ToolTipService.SetToolTip(BtnMax, maximized ? "向下还原" : "最大化");
    }

    private void OnMinClick(object sender, RoutedEventArgs e)
    {
        if (_hostWindow?.AppWindow?.Presenter is OverlappedPresenter p)
            p.Minimize();
    }

    private void OnMaxClick(object sender, RoutedEventArgs e)
    {
        if (_hostWindow?.AppWindow?.Presenter is OverlappedPresenter p)
        {
            if (p.State == OverlappedPresenterState.Maximized) p.Restore();
            else p.Maximize();
            UpdateMaxGlyph();
        }
    }

    private const uint WmClose = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (CloseOverride?.Invoke() == true) return;
        if (_hostWindow == null) return;
        // WinUI 3 中直接调用 Window.Close() 会绕过 WM_CLOSE 与 AppWindow.Closing 事件；
        // 统一发送标准 WM_CLOSE，使自绘关闭按钮与原生关闭键 / Alt+F4 走同一关闭拦截通道。
        var hwnd = WindowNative.GetWindowHandle(_hostWindow);
        if (hwnd != IntPtr.Zero && PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero))
            return;
        _hostWindow.Close();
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
        BtnClose.Background = Application.Current.Resources["BiliAccentPressedBrush"] as Brush;
    }

    private void OnClosePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        BtnClose.Background = _closeHovered
            ? Application.Current.Resources["BiliAccentBrush"] as Brush
            : new SolidColorBrush(Colors.Transparent);
    }
}
