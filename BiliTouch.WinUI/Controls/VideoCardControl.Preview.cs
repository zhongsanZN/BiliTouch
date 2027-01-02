using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class VideoCardControl
{
    private CoverPreview? _preview;

    private void OnCoverEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            e.GetCurrentPoint(CoverHost).Properties.IsLeftButtonPressed || Selectable ||
            !CoreSvc.Settings.HoverPreview || Item is not { IsLive: false } item ||
            !item.Bvid.StartsWith("BV", StringComparison.OrdinalIgnoreCase)) return;
        StartPreview(item, e.GetCurrentPoint(CoverHost).Position.X);
    }

    private void StartPreview(VideoItem item, double x)
    {
        StopPreview();
        _preview = new CoverPreview(CoverHost, x);
        _ = _preview.RunAsync(item.Bvid);
    }

    private void StopPreview()
    {
        _preview?.Stop();
        _preview = null;
    }

    // 一个悬停会话只保留当前一张分镜图，移出或回收卡片时立即移除图层。
    private sealed class CoverPreview
    {
        private readonly Grid _host;
        private readonly CancellationTokenSource _stop = new();
        private Grid? _layer;
        private double _x;
        private int _movement;

        public CoverPreview(Grid host, double x)
        {
            _host = host;
            _x = x;
            host.PointerMoved += Move;
        }

        private void Move(object sender, PointerRoutedEventArgs args)
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var x = args.GetCurrentPoint(_host).Position.X;
            if (Math.Abs(_x - x) < 2) return;
            _x = x;
            _movement++;
        }

        public void Stop()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            _host.PointerMoved -= Move;
            if (_layer != null) _host.Children.Remove(_layer);
            _layer = null;
        }

        private bool Visible()
        {
            if (_stop.IsCancellationRequested || !_host.IsLoaded || !CoreSvc.Settings.HoverPreview ||
                _host.ActualWidth < 2 || _host.ActualHeight < 2) return false;
            for (DependencyObject? node = _host; node != null; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
            return true;
        }

        public async Task RunAsync(string bvid)
        {
            var token = _stop.Token;
            try
            {
                await Task.Delay(450, token);
                if (!Visible()) return;
                var info = await CoreSvc.Api.GetVideoPreviewAsync(bvid);
                if (info == null || !Visible()) return;
                var picture = new Image { Stretch = Stretch.Fill };
                var clip = new RectangleGeometry();
                var canvas = new Canvas { Clip = clip };
                canvas.Children.Add(picture);
                var bar = new Border { Height = 3, HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom, Background = (Brush)Application.Current.Resources["BiliAccentBrush"] };
                var stamp = new TextBlock { FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
                var badge = new Border { Child = stamp, Background = (Brush)Application.Current.Resources["BiliDurationBadgeBrush"],
                    CornerRadius = new CornerRadius(4), Padding = new Thickness(6,2,6,2), Margin = new Thickness(8),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
                var layer = new Grid { IsHitTestVisible = false };
                layer.Children.Add(canvas);
                layer.Children.Add(bar);
                layer.Children.Add(badge);
                int movement = -1, sheet = -1, frame = 0, drawn = -1;
                double width = 0, height = 0;
                long next = 0;
                while (Visible())
                {
                    var now = Environment.TickCount64;
                    if (_movement != movement)
                    {
                        movement = _movement;
                        frame = info.FrameAt(_x / _host.ActualWidth);
                        next = now + 550;
                    }
                    else if (now >= next)
                    {
                        frame = (frame + 1) % info.Seconds.Length;
                        next = now + 420;
                    }

                    int target = frame / info.PerSheet;
                    if (target != sheet)
                    {
                        // 快速横扫时只解码停留位置所在的分镜图。
                        await Task.Delay(65, token);
                        if (movement != _movement) continue;
                        var file = await WinUiImageCache.EnsureCachedAsync(info.Sheets[target]);
                        if (file == null || !Visible()) return;
                        using var stream = File.OpenRead(file);
                        using var source = stream.AsRandomAccessStream();
                        var bitmap = new BitmapImage();
                        await bitmap.SetSourceAsync(source);
                        if (!Visible() || bitmap.PixelWidth < info.Columns || bitmap.PixelHeight < info.Rows) return;
                        picture.Source = bitmap;
                        sheet = target;
                        next = Environment.TickCount64 + 550;
                    }
                    if (frame != drawn || width != _host.ActualWidth || height != _host.ActualHeight)
                    {
                        width = _host.ActualWidth;
                        height = _host.ActualHeight;
                        clip.Rect = new Rect(0, 0, width, height);
                        picture.Width = width * info.Columns;
                        picture.Height = height * info.Rows;
                        Canvas.SetLeft(picture, -(frame % info.Columns) * width);
                        Canvas.SetTop(picture, -(frame % info.PerSheet / info.Columns) * height);
                        stamp.Text = VideoItem.FormatSeconds(info.Seconds[frame]);
                        bar.Width = width * (frame + 1) / info.Seconds.Length;
                        drawn = frame;
                        if (_layer == null)
                        {
                            _layer = layer;
                            _host.Children.Insert(1, layer);
                        }
                    }
                    await Task.Delay(50, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { CoreHost.ReportError(ex); }
            finally { Stop(); }
        }
    }
}
