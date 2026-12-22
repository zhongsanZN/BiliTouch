using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// Linux/Skia 视觉验收截帧器：使用 Uno 原生 RenderTargetBitmap + SkiaSharp 编码 PNG，
/// 完美兼容 --ui-audit 全自动视觉巡检管线。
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
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        Marshal.Copy(pixels, 0, bmp.GetPixels(), Math.Min(pixels.Length, w * h * 4));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outputPath);
        data.SaveTo(fs);
        return (w, h);
    }
}
