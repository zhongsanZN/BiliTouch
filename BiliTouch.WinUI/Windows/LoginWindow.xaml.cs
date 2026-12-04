using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace BiliTouch.WinUI.AppWindows;

public sealed partial class LoginWindow : Window
{
    private CancellationTokenSource? _pollCts;

    public LoginWindow()
    {
        InitializeComponent();
        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        WinUiThemeManager.RegisterWindow(this);
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        WinButtons.AttachWindow(this);
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 440, 520);
        WindowChromeHelper.SetMinDipSize(this, 380, 460);

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
        }

        WinUiThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            WinUiThemeManager.ThemeChanged -= OnThemeChanged;
            _pollCts?.Cancel();
        };
        _ = StartQrFlowAsync();
    }

    private void OnThemeChanged() => WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, 44, WinButtons);
    }

    private async Task StartQrFlowAsync()
    {
        var oldCts = _pollCts;
        _pollCts = new CancellationTokenSource();
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        var ct = _pollCts.Token;

        QrLoading.IsActive = true;
        StatusText.Text = "正在生成二维码…";

        try
        {
            var (ok, err, url, key) = await CoreSvc.Passport.CreateQrAsync();
            if (ct.IsCancellationRequested) return;
            QrLoading.IsActive = false;

            if (!ok || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
            {
                StatusText.Text = $"获取二维码失败：{err ?? "网络错误"}";
                return;
            }

            QrImage.Source = RenderQrBitmap(url);
            StatusText.Text = "等待手机扫码…";

            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                if (ct.IsCancellationRequested) break;

                var (state, msg, cookies) = await CoreSvc.Passport.PollQrAsync(key);
                if (ct.IsCancellationRequested) break;

                switch (state)
                {
                    case QrLoginState.Waiting:
                        StatusText.Text = "等待手机扫码…";
                        break;
                    case QrLoginState.Scanned:
                        StatusText.Text = "已扫码，请在手机上点击确认登录";
                        break;
                    case QrLoginState.Expired:
                        StatusText.Text = "二维码已过期，请点击「刷新二维码」";
                        return;
                    case QrLoginState.Success when cookies != null:
                        CoreSvc.Session.UpdateFromCookies(cookies);
                        StatusText.Text = "登录成功！";
                        AppShell.ShowToast("账号登录成功");
                        try { await Task.Delay(400, ct); } catch (OperationCanceledException) { return; }
                        if (!ct.IsCancellationRequested)
                        {
                            try { Close(); } catch { }
                        }
                        return;
                    default:
                        StatusText.Text = msg ?? "轮询异常，正在重试…";
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或刷新二维码取消
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!ct.IsCancellationRequested)
            {
                QrLoading.IsActive = false;
                StatusText.Text = $"登录流程异常：{ex.Message}";
            }
        }
    }

    private static WriteableBitmap RenderQrBitmap(string text)
    {
        var matrix = QrCode.Encode(text);
        var n = matrix.GetLength(0);
        const int quiet = 2;
        const int scale = 6;
        var size = (n + quiet * 2) * scale;
        var wb = new WriteableBitmap(size, size);
        var buf = new byte[size * size * 4];
        Array.Fill(buf, (byte)255);

        for (var r = 0; r < n; r++)
        {
            for (var c = 0; c < n; c++)
            {
                if (!matrix[r, c]) continue;
                var y0 = (r + quiet) * scale;
                var x0 = (c + quiet) * scale;
                for (var dy = 0; dy < scale; dy++)
                {
                    var rowOff = ((y0 + dy) * size + x0) * 4;
                    for (var dx = 0; dx < scale; dx++)
                    {
                        var off = rowOff + dx * 4;
                        buf[off + 0] = 0;
                        buf[off + 1] = 0;
                        buf[off + 2] = 0;
                        buf[off + 3] = 255;
                    }
                }
            }
        }

        using var stream = wb.PixelBuffer.AsStream();
        stream.Write(buf, 0, buf.Length);
        return wb;
    }

    private void OnRefreshQrClick(object sender, RoutedEventArgs e) => _ = StartQrFlowAsync();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
