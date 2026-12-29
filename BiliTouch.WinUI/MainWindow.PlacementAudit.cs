#if WINDOWS
using System;
using System.IO;
using System.Threading.Tasks;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    // Run each phase in a separate --ui-audit process against the same isolated profile.
    private async Task AuditPlacementAsync(string dir, string phase)
    {
        var app = AppWindow;
        var presenter = (OverlappedPresenter)app.Presenter;
        RectInt32 Bounds() => new(app.Position.X, app.Position.Y, app.Size.Width, app.Size.Height);
        void Check(bool value, string label)
        {
            File.AppendAllText(Path.Combine(dir, "placement.txt"), $"{phase} {label}: {value}\n");
            if (!value) throw new InvalidOperationException(label);
        }
        await Task.Delay(450);
        var actual = Bounds();
        Check(WindowChromeHelper.TryGetWorkArea(actual, out var work, out var scale), "monitor");
        bool Inside(RectInt32 r) => r.X >= work.X && r.Y >= work.Y &&
            r.X + r.Width <= work.X + work.Width && r.Y + r.Height <= work.Y + work.Height;
        var saved = MainWindowPlacement.Read();
        var initial = Path.Combine(dir, "normal-bounds.txt");
        static string Describe(RectInt32 r) => $"{r.X},{r.Y} {r.Width}x{r.Height}";
        if (phase == "save")
        {
            var r = new MainWindowPlacement(work.X + 49, work.Y + 57, 964, 692, 1, false);
            var target = r.Fit(work, scale, DesktopMinWidth, WindowMinHeight);
            app.MoveAndResize(target);
            await Task.Delay(350);
            Check(Bounds().Equals(target), "move and resize");
            File.WriteAllText(initial, Describe(target));
            var secondary = new RectInt32(-1920, 40, 1920, 1040);
            var clipped = new MainWindowPlacement(-4200, 1500, 2200, 1600, 1, false)
                .Fit(secondary, 1, 840, 660);
            Check(clipped.Equals(secondary), "negative monitor and top taskbar");
            var scaled = new MainWindowPlacement(-1800, 80, 1500, 1050, 1.5, false)
                .Fit(secondary, 1, 840, 660);
            Check(scaled.Equals(new RectInt32(-1800, 80, 1000, 700)), "DPI conversion");
            return;
        }
        Check(saved != null, "loaded previous placement");
        if (phase == "maximized")
        {
            Check(saved!.Maximized && presenter.State == OverlappedPresenterState.Maximized, "maximized restored");
            presenter.Restore();
            await Task.Delay(350);
            actual = Bounds();
        }
        var expected = saved!.Fit(work, scale, DesktopMinWidth, WindowMinHeight);
        Check(actual.Equals(expected), $"bounds ({actual.X},{actual.Y} {actual.Width}x{actual.Height})");
        Check(Inside(actual), "within work area");
        if (phase != "outside")
            Check(File.ReadAllText(initial) == Describe(actual), "original bounds preserved");
        if (phase == "maximize") presenter.Maximize();
        if (phase == "minimize") presenter.Minimize();
        if (phase == "fullscreen") app.SetPresenter(AppWindowPresenterKind.FullScreen);
        if (phase == "hide") app.Hide();
        await Task.Delay(350);
    }
}
#endif
