using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml.Controls;
using System.IO;

namespace BiliTouch.WinUI.Controls;

public sealed partial class VideoCardControl
{
    internal async Task CheckCoverPreviewAsync(Action<bool, string> check)
    {
        foreach (var name in new[] { "probe.jpg", "probe2.jpg" })
        {
            var file = WinUiImageCache.ResolveCacheFilePath("https://i0.hdslb.com/bfs/videoshot/" + name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", "HonkaiStarRail", "head_bg.jpg"), file, true);
        }
        var item = new VideoItem { Bvid = "BV1xx411c7mD", Title = "Preview" };
        Item = item;
        await Task.Delay(80);
        var footer = AuthorText.TransformToVisual(this).TransformPoint(default).Y;
        var longTitle = string.Concat(Enumerable.Repeat("长标题测试 4K / 夏日旅途 🌤 ", 6)) + "标题末尾";
        Item = new VideoItem { Bvid = item.Bvid, Title = longTitle };
        await Task.Delay(100);
        var tip = ToolTipService.GetToolTip(TitleText) as TextBlock;
        tip?.Measure(new Windows.Foundation.Size(230, double.PositiveInfinity));
        check(tip?.Text == longTitle && tip.DesiredSize.Height > TitleText.ActualHeight, "full-wrapped-title");
        check(Math.Abs(AuthorText.TransformToVisual(this).TransformPoint(default).Y - footer) < 1, "title-footer-aligned");
        Item = item;
        await Task.Delay(80);
        check(tip?.Text == item.Title, "recycled-title");
        var initial = CoverHost.Children.Count;
        StartPreview(item, 0);
        await Task.Delay(160);
        check(CoverHost.Children.Count == initial, "hover-delay");
        async Task<Image?> WaitImage()
        {
            for (var i = 0; i < 100 && CoverHost.Children.Count == initial; i++) await Task.Delay(25);
            return CoverHost.Children[1] is Grid layer ? ((Canvas)layer.Children[0]).Children[0] as Image : null;
        }
        var image = await WaitImage();
        check(image?.Source != null && Canvas.GetLeft(image) == 0, "hover-first-frame");
        await Task.Delay(760);
        check(image != null && Canvas.GetLeft(image) < 0, "hover-advance");
        StartPreview(item, CoverHost.ActualWidth * 0.95);
        image = await WaitImage();
        check(image?.Source != null && Canvas.GetTop(image) < 0 && Canvas.GetLeft(image) == 0, "hover-second-sheet");
        Item = null;
        check(CoverHost.Children.Count == initial, "hover-recycle");
        Item = item;
        StartPreview(item, 0);
        StopPreview();
        await Task.Delay(600);
        check(CoverHost.Children.Count == initial, "hover-cancel");
    }
}
