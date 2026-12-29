#if WINDOWS
using System;
using System.IO;
using System.Text.Json;
using BiliTouch.Helpers;
using BiliTouch.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace BiliTouch.WinUI.Helpers;

/// <summary>以桌面像素保存正常窗口位置和 DPI。最大化只记录状态，不保存最大化后的外框。</summary>
internal sealed record MainWindowPlacement(int X, int Y, int Width, int Height, double Scale, bool Maximized)
{
    private static string FilePath => Path.Combine(AppPaths.DataDir, "main-window.json");

    private bool TryRestore(AppWindow app, double minWidth, double minHeight)
    {
        var bounds = new RectInt32(X, Y, Width, Height);
        if (!WindowChromeHelper.TryGetWorkArea(bounds, out var work, out var scale)) return false;

        var target = Fit(work, scale, minWidth, minHeight);
        app.MoveAndResize(target);
        // 移到不同 DPI 的显示器时，系统可能在 WM_DPICHANGED 中再次调整尺寸。
        if (app.Size.Width != target.Width || app.Size.Height != target.Height)
            app.MoveAndResize(target);
        return true;
    }

    internal static void Initialize(Window window, double minWidth, double minHeight)
    {
        var app = window.AppWindow;
        bool enabled = !App.IsAutomatedMode || Environment.GetEnvironmentVariable("BILITOUCH_PLACEMENT_AUDIT") != null;
        var saved = enabled ? Read() : null;
        bool restored = false;
        try { restored = saved?.TryRestore(app, minWidth, minHeight) == true; }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        if (!restored) WindowChromeHelper.ApplyInitialDipSizeAndCenter(window, 1280, 800);
        if (!enabled) return;

        MainWindowPlacement Snapshot() => new(app.Position.X, app.Position.Y, app.Size.Width,
            app.Size.Height, WindowChromeHelper.GetDpiScale(window), false);

        var normal = Snapshot();
        if (restored && saved?.Maximized == true && app.Presenter is OverlappedPresenter presenter)
        {
            normal = normal with { Maximized = true };
            presenter.Maximize();
        }

        void Capture()
        {
            if (!app.IsVisible || app.Presenter is not OverlappedPresenter current) return;
            if (current.State == OverlappedPresenterState.Maximized)
                normal = normal with { Maximized = true };
            else if (current.State == OverlappedPresenterState.Restored && app.Size.Width > 0 && app.Size.Height > 0)
                normal = Snapshot();
        }

        // 切换全屏时，尺寸通知可能先于 Presenter 变化。合并同一轮事件后再读取稳定的状态。
        // 仅在关闭时写盘，最小化或托盘退出时保留最后一个有效窗口位置。
        bool queued = false, closed = false;
        app.Changed += (_, args) =>
        {
            if (queued || closed || !(args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)) return;
            queued = window.DispatcherQueue.TryEnqueue(() =>
            {
                queued = false;
                if (!closed) Capture();
            });
        };
        app.Closing += (_, _) => Capture();
        window.Closed += (_, _) =>
        {
            closed = true;
            normal.Save();
        };
    }

    internal RectInt32 Fit(RectInt32 work, double scale, double minWidth, double minHeight)
    {
        int FitSize(int pixels, double minimum, int available)
        {
            var min = Math.Min(available, Math.Max(1, (int)Math.Round(minimum * scale)));
            return Math.Clamp((int)Math.Round(pixels * scale / Scale), min, available);
        }

        var w = FitSize(Width, minWidth, work.Width);
        var h = FitSize(Height, minHeight, work.Height);
        // 使用工作区而非整屏坐标。左侧副屏可以有负坐标，任务栏也可能在上边或左边。
        int x = Math.Clamp(X, work.X, work.X + work.Width - w);
        int y = Math.Clamp(Y, work.Y, work.Y + work.Height - h);
        return new RectInt32(x, y, w, h);
    }

    internal static MainWindowPlacement? Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var saved = JsonSerializer.Deserialize<MainWindowPlacement>(File.ReadAllText(FilePath));
            if (saved is { Width: > 0 and <= 100000, Height: > 0 and <= 100000, Scale: >= 0.5 and <= 10 } &&
                Math.Abs((long)saved.X) <= 1000000 && Math.Abs((long)saved.Y) <= 1000000)
                return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            CoreHost.ReportError(ex);
        }
        return null;
    }

    internal void Save()
    {
        try { AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CoreHost.ReportError(ex); }
    }
}
#endif
