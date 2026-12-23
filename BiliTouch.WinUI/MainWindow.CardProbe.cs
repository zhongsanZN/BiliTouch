using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;


namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    // 配合 --ui-audit 的隔离配置运行，不依赖登录状态和远端封面。
    private async Task ProbeVideoCardsAsync(string dir)
    {
        var report = Path.Combine(dir, "cards.txt");
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            File.AppendAllText(report, "PASS " + message + Environment.NewLine);
        }
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        var cover = Path.Combine(assets, "Skins", "HonkaiStarRail", "head_bg.jpg");
        var avatar = Path.Combine(assets, "app.png");
        var wall = new VideoWallControl();
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8) };
        var host = new Grid { Background = IslandMotion.Ink("BiliAppBackgroundBrush"), Width = 780, Height = 560 };
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition());
        Grid.SetColumnSpan(host, 2);
        Grid.SetRow(wall, 1);
        Canvas.SetZIndex(host, 120);
        host.Children.Add(strip);
        host.Children.Add(wall);
        RootGrid.Children.Add(host);
        var rooms = new VideoItem[] {
            new() { RoomId = 1, Author = "小满", Title = "傍晚的散步", AuthorFace = avatar },
            new() { RoomId = 1 }, new() { RoomId = 0 },
            new() { RoomId = 2, Author = "城市漫游指南", Title = "周末出发，一起穿过山谷和小镇", Cover = cover },
            new() { RoomId = 3, Author = "阿青", Title = "随便聊聊" }
        };
        Check(FollowingLiveStrip.Populate(strip, rooms, true) == 3, "live room validation and deduplication");
        var items = Enumerable.Range(0, 120).Select(i => new VideoItem
        {
            Bvid = "BVfixture" + i, Cover = cover, Author = "示例作者", Pubdate = 1797660000,
            Title = i % 2 == 0 ? "单行标题" : "这一期从山谷走到海边，记录沿途见到的风景和故事",
            ViewCount = 123456, DanmakuCount = 555, Duration = "04:28"
        }).ToList();
        wall.SetItems(items);
        await Task.Delay(600);
        var repeater = (ItemsRepeater)wall.FindName("Repeater");
        VideoCardControl Card(int i) => (VideoCardControl)repeater.TryGetElement(i);
        FrameworkElement Part(int i, string name) => (FrameworkElement)Card(i).FindName(name);
        double Y(int i, string name) => Part(i, name).TransformToVisual(host).TransformPoint(default).Y;
        foreach (var width in new[] { 780, 570 })
        {
            host.Width = width;
            await Task.Delay(220);
            Check(Math.Abs(Y(0, "AuthorText") - Y(1, "AuthorText")) < .5 &&
                Math.Abs(Y(0, "MoreBtn") - Y(1, "MoreBtn")) < .5, $"metadata aligned at {width} DIP, y={Y(0, "AuthorText")}");
            Check(Y(0, "MoreBtn") + Part(0, "MoreBtn").ActualHeight <= Y(0, "CoverHost") +
                Part(0, "CoverHost").ActualHeight + VideoCardControl.NonCoverHeight - 19, "footer fits slot");
            await WinUiVisualAudit.CaptureElementPngAsync(host, Path.Combine(dir, $"cards-{width}.png"));
        }
        var source = Part(0, "CoverHost");
        var bitmap = ((Image)Part(0, "CoverImg")).Source as BitmapSource;
        Check(bitmap is { PixelWidth: > 0 }, "cached cover decoded");
        var anchor = WinUiSeamlessTransition.Capture(source, items[0].Bvid, cover, bitmap, remember: false);
        Check(anchor != null && anchor.Matches(source), "source identity captured");
        foreach (var pull in new[] { false, true })
        {
            var rect = WinUiSeamlessTransition.TryGetScreenPixelRect(this, host, out var screen) ? screen : default;
            int completions = 0;
            Check(WinUiSeamlessTransition.PlayReturnMorph(this, RootGrid, rect, 0, bitmap, cover, anchor,
                onComplete: () => completions++, fromPull: pull), $"return started, pull={pull}");
            await Task.Delay(950);
            Check(completions == 1 && !WinUiSeamlessTransition.IsReturnMorphRunning, "return settled once");
        }
        wall.InnerScrollViewer.ChangeView(null, 2400, null, true);
        await Task.Delay(220);
        Check(!source.IsLoaded || !anchor!.Matches(source) || repeater.TryGetElement(0) == null, "source recycled on scroll");
        wall.InnerScrollViewer.ChangeView(null, 0, null, true);
        await Task.Delay(350);
        Check(Card(0).Item == items[0] && ((Image)Part(0, "CoverImg")).Source is BitmapSource { PixelWidth: > 0 },
            "same cover restored after recycling");
        Check(FollowingLiveStrip.Populate(strip, rooms, false) == 3, "dynamic live strip");
        await Task.Delay(200);
        await WinUiVisualAudit.CaptureElementPngAsync(host, Path.Combine(dir, "dynamic.png"));
        RootGrid.Children.Remove(host);

        SelectNav(3);
        _settingsPage!.SelectTab(1);
        await Task.Delay(500);
        var box = (ComboBox)_settingsPage.FindName("CodecBox");
        var pane = (ScrollViewer)_settingsPage.FindName("PanePlayback");
        Check(box.Items.Count == 4 && box.ActualWidth > 0, "four codec choices visible in playback settings");
        foreach (var option in box.Items.Cast<ComboBoxItem>())
        {
            box.SelectedItem = option;
            Check(CoreSvc.Settings.PreferredVideoCodec.ToString() == option.Tag.ToString(), $"setting {option.Tag}");
        }
        box.SelectedIndex = 1;
        pane.ChangeView(null, pane.VerticalOffset + box.TransformToVisual(pane).TransformPoint(default).Y - 160, null, true);
        await Task.Delay(250);
        await WinUiVisualAudit.CaptureElementPngAsync(pane, Path.Combine(dir, "codec.png"));
        CoreSvc.Settings.SaveNow();
        var reloaded = new BiliTouch.Services.SettingsStore();
        reloaded.Load();
        Check(reloaded.PreferredVideoCodec == VideoCodecPreference.HEVC, "codec persisted in isolated profile");
    }
}
