using System;
using System.Collections.Generic;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;

namespace BiliTouch.WinUI.AppWindows;

// The owner can be hidden. Keep the menu independent, out of the task switcher,
// and reactivate the owner only for commands that actually open it.
internal sealed class TrayMenuWindow : Window
{
    private readonly StackPanel _items = new() { Spacing = 2 };
    private readonly List<Button> _rows = new();
    private readonly Border _root;
    private bool _open;
    private bool _shutdown;
    internal void ShutDown() { _shutdown = true; Close(); }
    private static Brush Ink(string name) => (Brush)Application.Current.Resources[name];

    internal TrayMenuWindow()
    {
        Title = "BiliTouch";
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
        }
        _root = new Border
        {
            // 窗口外沿由 DWM 统一绘制，避免矩形描边在系统圆角处断开。
            Background = Ink("BiliAppBackgroundBrush"), Padding = new Thickness(8), Child = _items
        };
        Content = _root;
        WinUiThemeManager.RegisterWindow(this);
        WindowChromeHelper.SetTransitionsDisabled(this, true);
        _root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKey), true);
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) Dismiss(); };
        AppWindow.Closing += (_, args) =>
        {
            if (_shutdown || WinUiTrayService.Instance.IsExiting) return;
            args.Cancel = true;
            Dismiss();
        };
    }

    internal void Dismiss()
    {
        if (!_open) return;
        _open = false;
        AppWindow.Hide();
    }

    private void OnKey(object sender, KeyRoutedEventArgs args)
    {
        if (!_open) return;
        int i = _rows.FindIndex(b => b.FocusState != FocusState.Unfocused);
        switch (args.Key)
        {
            case VirtualKey.Escape: Dismiss(); break;
            case VirtualKey.Home: _rows[0].Focus(FocusState.Keyboard); break;
            case VirtualKey.End: _rows[^1].Focus(FocusState.Keyboard); break;
            case VirtualKey.Up:
            case VirtualKey.Down:
                _rows[(i + (args.Key == VirtualKey.Up ? -1 : 1) + _rows.Count) % _rows.Count].Focus(FocusState.Keyboard);
                break;
            default: return;
        }
        args.Handled = true;
    }

    private void Row(string glyph, string label, Action invoke, bool primary = false)
    {
        var contents = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 13 };
        contents.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Width = 20, TextAlignment = TextAlignment.Center, FontSize = 16, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Ink(primary ? "BiliAccentTextBrush" : "BiliTextSecondaryBrush")
        });
        contents.Children.Add(new TextBlock { Text = label, FontSize = 14, Foreground = Ink("BiliTextPrimaryBrush") });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["BiliSubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(7), MinHeight = 38, Padding = new Thickness(11,6,11,6), Content = contents
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => { Dismiss(); DispatcherQueue.TryEnqueue(() => invoke()); };
        _rows.Add(button);
        _items.Children.Add(button);
    }

    internal void ShowAt(MainWindow owner, int x, int y, bool keyboard)
    {
        var tray = WinUiTrayService.Instance;
        _items.Children.Clear();
        _rows.Clear();
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(10,7,8,8) };
        heading.Children.Add(new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(6),
            Background = new ImageBrush { ImageSource = new BitmapImage(new Uri("ms-appx:///Assets/app.png")), Stretch = Stretch.UniformToFill }
        });
        heading.Children.Add(new TextBlock { Text = "BiliTouch", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Foreground = Ink("BiliTextPrimaryBrush") });
        _items.Children.Add(heading);
        void Open(Action action) { tray.RestoreFromTray(); action(); }
        void Line() => _items.Children.Add(new Border { Height = 1, Margin = new Thickness(9,4,9,4), Background = Ink("BiliDividerBrush") });
        Row("\uE80F", "打开主窗口", tray.RestoreFromTray, true);
        if (owner.TrayPlayer != null)
            Row("\uE768", "回到播放器", () => owner.TrayPlayer?.RestoreAndActivate());
        Line();
        Row("\uE721", "搜索", () => Open(owner.OpenTraySearch));
        Row("\uE823", "稍后再看", () => Open(owner.OpenTrayLater));
        Row("\uE713", "设置", () => Open(() => owner.SelectNav(3)));
        Line();
        if (owner.AppWindow.IsVisible) Row("\uE921", "收进托盘", tray.MinimizeToTray);
        Row("\uE7E8", "退出 BiliTouch", tray.RequestExit);

        var work = DisplayArea.GetFromPoint(new PointInt32(x,y), DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Move(new PointInt32(work.X + work.Width/2, work.Y + work.Height/2));
        double scale = WindowChromeHelper.GetDpiScale(this);
        int Px(double dip) => (int)Math.Ceiling(dip * scale);
        _root.Measure(new Windows.Foundation.Size(218, double.PositiveInfinity));
        int w = Math.Min(Px(218), work.Width), h = Math.Min(Px(_root.DesiredSize.Height + 2), work.Height);
        var gap = Px(6);
        int left = Math.Clamp(x + w + gap <= work.X + work.Width ? x + gap : x - w - gap, work.X, work.X + work.Width - w);
        int top = Math.Clamp(y + h + gap <= work.Y + work.Height ? y + gap : y - h - gap, work.Y, work.Y + work.Height - h);
        AppWindow.MoveAndResize(new RectInt32(left, top, w, h));
        _open = true;
        Activate();
        _rows[0].Focus(keyboard ? FocusState.Keyboard : FocusState.Programmatic);
    }
}
