using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 阶段性视觉验收离屏截帧工具：用 WinUI 3 原生 RenderTargetBitmap 捕获实时可视树为 PNG，
/// 与原版 WPF 逐帧/逐像素对照，绝不盲写 XAML。
/// </summary>
public static class WinUiVisualAudit
{
    public static async Task<(int Width, int Height)> CaptureElementPngAsync(UIElement element, string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(element);

        var w = rtb.PixelWidth;
        var h = rtb.PixelHeight;
        if (w <= 0 || h <= 0)
            throw new InvalidOperationException($"RenderTargetBitmap produced empty image ({w}x{h}) for {outputPath}");

        var pixels = (await rtb.GetPixelsAsync()).ToArray();

        using var mem = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, mem);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)w,
            (uint)h,
            96,
            96,
            pixels);
        await encoder.FlushAsync();

        mem.Seek(0);
        using var fs = File.Create(outputPath);
        await mem.AsStreamForRead().CopyToAsync(fs);
        return (w, h);
    }
}
