using System;
using System.Diagnostics;
using System.IO;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.AppWindows;

public sealed partial class BrowserWindow : Window
{
    private string _currentUrl;

    public BrowserWindow(string url, string? title = null)
    {
        InitializeComponent();
        _currentUrl = url;
        Title = string.IsNullOrWhiteSpace(title) ? url : title;
        PageTitleText.Text = Title;

        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        WinUiThemeManager.RegisterWindow(this);
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        WinButtons.AttachWindow(this);
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 1160, 780);
        WindowChromeHelper.SetMinDipSize(this, 760, 520);

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            Web.Source = uri;

        Web.NavigationCompleted += (_, _) =>
        {
            if (Web.Source != null) _currentUrl = Web.Source.AbsoluteUri;
        };

        WinUiThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            WinUiThemeManager.ThemeChanged -= OnThemeChanged;
            try { Web.Close(); } catch { }
        };
    }

    private void OnThemeChanged() => WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, 46, NavButtons, BtnExternal, WinButtons);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) { if (Web.CanGoBack) Web.GoBack(); }
    private void OnForwardClick(object sender, RoutedEventArgs e) { if (Web.CanGoForward) Web.GoForward(); }
    private void OnReloadClick(object sender, RoutedEventArgs e) => Web.Reload();

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentUrl) && !BiliTouch.Services.LinkLauncher.OpenInSystemBrowser(_currentUrl))
            AppShell.ShowToast("不支持打开该协议链接");
    }
}
