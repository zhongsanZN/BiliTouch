using System;
using System.IO;
using Microsoft.Win32;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 1:1 复刻原版 WPF DesktopTint：读取当前桌面壁纸并降采样至 64px 求平均色，
/// 为 Mica / MicaAlt / Acrylic 提供确定性的壁纸色调基础色，避免 DWM 退化为纯灰白。
/// </summary>
public static class WinUiDesktopTint
{
    private const int SampleSize = 64;
    private const double DefaultHue = 210.0 / 360.0;

    public const double LightChroma = 0.078;
    public const double DarkChroma = 0.10;

    private static Color? _cached;
    private static int _computing;

    public static Color Get()
    {
        if (_cached is { } c) return c;
        // 绝不在 UI 线程同步等待 WinRT BitmapDecoder；首次调用立即返回中性兜底并在后台异步采样壁纸，完成后自动刷新主题
        if (System.Threading.Interlocked.CompareExchange(ref _computing, 1, 0) == 0)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var color = await ComputeAsync().ConfigureAwait(false);
                    _cached = color;
                    if (color.A > 0)
                        CoreHost.PostToUi(WinUiThemeManager.ApplyAll);
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _computing, 0);
                }
            });
        }
        return Color.FromArgb(0, 0, 0, 0);
    }

    public static void Invalidate()
    {
        _cached = null;
        _ = Get();
    }

    public static Color TintedBase(double lightness, double chroma = LightChroma)
    {
        var src = Get();
        double h;
        if (src.A == 0)
        {
            h = DefaultHue;
        }
        else
        {
            ToHsl(src, out h, out _, out _);
            if (ToChroma(src) < 0.02) h = DefaultHue;
        }

        var l = Math.Clamp(lightness, 0, 1);
        var denom = l > 0.5 ? 2 * (1 - l) : 2 * l;
        var s = denom <= 0.0001 ? 0 : Math.Clamp(chroma / denom, 0, 1);
        return FromHsl(h, s, l);
    }

    private static double ToChroma(Color c)
    {
        var max = Math.Max(c.R, Math.Max(c.G, c.B));
        var min = Math.Min(c.R, Math.Min(c.G, c.B));
        return (max - min) / 255.0;
    }

    private static async System.Threading.Tasks.Task<Color> ComputeAsync()
    {
        try
        {
            var path = ReadWallpaperPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return Color.FromArgb(0, 0, 0, 0);

            using var fs = File.OpenRead(path);
            using var ras = fs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
            var origW = decoder.PixelWidth;
            var origH = decoder.PixelHeight;
            if (origW == 0 || origH == 0) return Color.FromArgb(0, 0, 0, 0);

            var targetW = Math.Min(origW, (uint)SampleSize);
            var targetH = Math.Max(1u, (uint)Math.Round(origH * (double)targetW / origW));
            var transform = new BitmapTransform
            {
                ScaledWidth = targetW,
                ScaledHeight = targetH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            var buf = data.DetachPixelData();

            long r = 0, g = 0, b = 0;
            var n = 0;
            for (var i = 0; i + 3 < buf.Length; i += 4)
            {
                b += buf[i];
                g += buf[i + 1];
                r += buf[i + 2];
                n++;
            }
            if (n == 0) return Color.FromArgb(0, 0, 0, 0);
            return Color.FromArgb(255, (byte)(r / n), (byte)(g / n), (byte)(b / n));
        }
        catch
        {
            return Color.FromArgb(0, 0, 0, 0);
        }
    }

    private static void ToHsl(Color c, out double h, out double s, out double l)
    {
        var r = c.R / 255.0;
        var g = c.G / 255.0;
        var b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;

        l = (max + min) / 2.0;
        if (d <= 0.0001)
        {
            h = DefaultHue;
            s = 0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        h = max == r ? (g - b) / d + (g < b ? 6.0 : 0.0)
            : max == g ? (b - r) / d + 2.0
            : (r - g) / d + 4.0;
        h /= 6.0;
    }

    private static Color FromHsl(double h, double s, double l)
    {
        if (s <= 0.0001)
        {
            var v = (byte)Math.Round(Math.Clamp(l, 0, 1) * 255);
            return Color.FromArgb(255, v, v, v);
        }

        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        return Color.FromArgb(255, Channel(p, q, h + 1.0 / 3), Channel(p, q, h), Channel(p, q, h - 1.0 / 3));
    }

    private static byte Channel(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        var v = t < 1.0 / 6 ? p + (q - p) * 6 * t
            : t < 1.0 / 2 ? q
            : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6
            : p;
        return (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }

    private static string? ReadWallpaperPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            var direct = key?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(direct) && File.Exists(direct)) return direct;
        }
        catch { }

        try
        {
            var transcoded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            if (File.Exists(transcoded)) return transcoded;
        }
        catch { }

        return null;
    }
}
