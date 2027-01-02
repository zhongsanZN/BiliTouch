using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.IO;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private async Task ProbePageFlowsAsync(string dir)
    {
        if (!App.LocalPerformanceAudit || CoreSvc.Session.HasLogin) throw new InvalidOperationException("Empty audit profile required");
        var mock = BiliTouch.Services.FlowFixture.Instance;
        var session = CoreSvc.Session.Current;
        session.SessData = session.Buvid3 = session.Buvid4 = "fixture";
        session.DedeUserID = "42";
        var file = Path.Combine(dir, "flows.txt");
        var timer = Stopwatch.StartNew();
        var failed = false;
        void Check(bool ok, string label)
        {
            File.AppendAllText(file, $"{(ok ? "PASS" : "FAIL")} {label} {timer.ElapsedMilliseconds}ms{Environment.NewLine}");
            failed |= !ok;
        }
        async Task WaitFor(Func<bool> ready, string label)
        {
            var start = timer.ElapsedMilliseconds;
            while (!ready() && timer.ElapsedMilliseconds - start < 8000) await Task.Delay(16);
            Check(ready(), label);
        }
        static bool LaidOut(FrameworkElement page, string name) =>
            ((ItemsRepeater)page.FindName(name)).TryGetElement(0) is FrameworkElement { ActualHeight: > 0, ActualWidth: > 0 };
        SelectNav(1);
        var follow = _followPage!;
        await WaitFor(() => LaidOut(follow, "AllDynamicRepeater"), "dynamic-card");
        Check(mock.Lists == 1 && mock.FollowsDone == 0, "before-5s-follow-list");
        ((RadioButton)follow.FindName("TabModeVideo")).IsChecked = true;
        await WaitFor(() => ((ItemsRepeater)follow.FindName("VideoDynamicRepeater")).ItemsSourceView.Count > 0, "video-tab");
        Check(mock.Feeds == 1, "one-feed-request");
        ((RadioButton)follow.FindName("TabModeAll")).IsChecked = true;
        await follow.ReloadAllAsync();
        Check(mock.Feeds == 2 && mock.Lists == 1, "refresh-during-sidebar");
        SelectNav(0);
        timer.Restart();
        _homePage.SelectTab(4);
        await WaitFor(() => LaidOut(_homePage, "BangumiRecommendRepeater"), "bangumi-card");
        var rec = (ItemsRepeater)_homePage.FindName("BangumiRecommendRepeater");
        var error = (TextBlock)_homePage.FindName("BangumiErrorText");
        File.AppendAllText(file, $"recommend count={rec.ItemsSourceView.Count} size={rec.ActualWidth}x{rec.ActualHeight} error={error.Text}\n");
        Check(mock.PersonalDone == 0, "before-5s-personal-list");
        timer.Restart();
        SelectNav(2);
        await WaitFor(() => LaidOut(_minePage!, "MyVideosRepeater"), "my-video");
        Check(mock.StatsDone == 0, "before-5s-stats");
        await WaitFor(() => mock.FollowsDone > 0 && mock.PersonalDone > 0 && mock.StatsDone > 0, "slow-responses");
        await WaitFor(() => ((ListView)follow.FindName("UpListView")).Items.Count == 5, "sidebar-ready");
        await follow.ReloadAllAsync();
        Check(mock.Lists == 1 && mock.Feeds == 3, "refresh-reuses-list");
        await follow.CheckSortingAsync(Check);
        var card = new Controls.VideoCardControl { Width = 260, Height = 230 };
        MainContentGrid.Children.Add(card);
        try
        {
            await Task.Delay(150);
            await card.CheckCoverPreviewAsync(Check);
        }
        finally { MainContentGrid.Children.Remove(card); }
        var player = new Controls.PlayerView();
        MainContentGrid.Children.Add(player);
        try
        {
            await Task.Delay(120);
            player.SetLayoutForAudit(false);
            await player.CheckThreadSortAsync(Check);
            if (Environment.GetEnvironmentVariable("BILITOUCH_PREVIEW_CLIP") is { Length: > 0 } clip)
                Check((await player.RunSmokeProbeAsync(clip)).Passed, "play-local-clip");
        }
        finally
        {
            MainContentGrid.Children.Remove(player);
            player.Dispose();
        }
        if (failed) throw new InvalidOperationException("See flows.txt");
    }
}
