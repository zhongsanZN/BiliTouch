#if WINDOWS
using System;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.AppWindows;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private async Task AuditPlayerHistoryAsync(string outDir, string backClip)
    {
        if (CoreSvc.Session.HasLogin) throw new InvalidOperationException("Expected isolated profile");
        CoreSvc.Settings.PlayerVolume = 0;
        if (Environment.GetEnvironmentVariable("BILITOUCH_BACK_WEB") == "1")
        {
            var sample = Environment.GetEnvironmentVariable("BILITOUCH_BACK_SAMPLE") ?? _homePage.FirstRecommendVideo?.Bvid;
            if (string.IsNullOrWhiteSpace(sample))
                throw new InvalidOperationException("Set BILITOUCH_BACK_SAMPLE to a public video ID.");
            var window = new PlayerWindow();
            WindowChromeHelper.ShowNoActivate(window);
            await Task.Delay(650);
            window.UpdateDragRects();
            await window.IslandPlayer.AuditHistoryAsync(outDir, backClip, window, sample);
        }
        else
        {
            CoreSvc.Settings.SetTabletMode(TabletMode.Always);
            WindowChromeHelper.SetMinDipSize(this, TabletPortraitMinWidth, WindowMinHeight);
            WindowChromeHelper.ResizeClientDip(this, 480, 860);
            await Task.Delay(400);
            ApplyResponsiveLayout(force: true);
            var view = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            ScheduleCaptionUpdate();
            await Task.Delay(500);
            await view.AuditHistoryAsync(outDir, backClip, this, null);
        }
    }
}
#endif
