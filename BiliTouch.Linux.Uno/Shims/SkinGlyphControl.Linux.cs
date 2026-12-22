using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// Linux/Skia 影子实现（1:1 对齐原版 SkinGlyphControl）：
/// 用 SkiaSharp 解码 PNG 像素，保持完全一致的透明外接盒裁剪与墨色着色逻辑。
/// </summary>
[ContentProperty(Name = nameof(FallbackContent))]
public sealed class SkinGlyphControl : Grid
{
    public static readonly DependencyProperty TintProperty =
        DependencyProperty.Register(nameof(Tint), typeof(Brush), typeof(SkinGlyphControl),
            new PropertyMetadata(null, OnVisualPropChanged));

    public static readonly DependencyProperty IsMutedProperty =
        DependencyProperty.Register(nameof(IsMuted), typeof(bool), typeof(SkinGlyphControl),
            new PropertyMetadata(false, OnVisualPropChanged));

    public string Kind { get; set; } = "Home";
    public double IconSize { get; set; } = 26;

    public Brush? Tint { get => (Brush?)GetValue(TintProperty); set => SetValue(TintProperty, value); }
    public bool IsMuted { get => (bool)GetValue(IsMutedProperty); set => SetValue(IsMutedProperty, value); }

    public UIElement? FallbackContent
    {
        get => _fallback;
        set
        {
            if (_fallback != null) Children.Remove(_fallback);
            _fallback = value;
            if (_fallback != null) Children.Insert(0, _fallback);
            Refresh();
        }
    }

    private UIElement? _fallback;
    private readonly Image _skinImage;
    private readonly Microsoft.UI.Xaml.Shapes.Line _muteSlash;
    private int _refreshGen;
    private static readonly Dictionary<string, WriteableBitmap> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task<(int W, int H, byte[] Pixels)?>> InflightRaw = new(StringComparer.OrdinalIgnoreCase);

    public SkinGlyphControl()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        _skinImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _muteSlash = new Microsoft.UI.Xaml.Shapes.Line
        {
            StrokeThickness = 1.8,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Children.Add(_skinImage);
        Children.Add(_muteSlash);

        Loaded += (_, _) =>
        {
            WinUiThemeManager.SkinChanged -= Refresh;
            WinUiThemeManager.ThemeChanged -= Refresh;
            WinUiThemeManager.SkinChanged += Refresh;
            WinUiThemeManager.ThemeChanged += Refresh;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            WinUiThemeManager.SkinChanged -= Refresh;
            WinUiThemeManager.ThemeChanged -= Refresh;
        };
    }

    private static void OnVisualPropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkinGlyphControl c) c.Refresh();
    }

    public void Refresh()
    {
        if (!IsLoaded && XamlRoot == null) return;
        var active = WinUiThemeManager.IsPhantomBlade;
        if (_fallback != null)
            _fallback.Visibility = active && _skinImage.Source != null ? Visibility.Collapsed : Visibility.Visible;

        if (!active)
        {
            _skinImage.Visibility = Visibility.Collapsed;
            _muteSlash.Visibility = Visibility.Collapsed;
            return;
        }

        _skinImage.Width = IconSize;
        _skinImage.Height = IconSize;
        var dark = WinUiThemeManager.IsDark;
        var asset = ResolveAsset(Kind, dark);
        var ink = ResolveInkColor(dark);
        var myGen = ++_refreshGen;
        if (TryGetCachedTintedAsset(asset, ink, cropAlpha: true, out var cached))
            ApplySkinBitmap(cached, ink);
        else
            _ = LoadAndApplyAsync(myGen, asset, ink);
    }

    private async Task LoadAndApplyAsync(int myGen, string asset, Color ink)
    {
        var bmp = await LoadTintedAssetAsync(asset, ink, cropAlpha: true);
        if (myGen != _refreshGen || !WinUiThemeManager.IsPhantomBlade) return;
        ApplySkinBitmap(bmp, ink);
    }

    private void ApplySkinBitmap(WriteableBitmap? bmp, Color ink)
    {
        if (_fallback != null) _fallback.Visibility = bmp == null ? Visibility.Visible : Visibility.Collapsed;
        _skinImage.Source = bmp;
        _skinImage.Visibility = bmp != null ? Visibility.Visible : Visibility.Collapsed;

        if (string.Equals(Kind, "Volume", StringComparison.Ordinal) && IsMuted && bmp != null)
        {
            _muteSlash.Width = IconSize;
            _muteSlash.Height = IconSize;
            _muteSlash.X1 = 2;
            _muteSlash.Y1 = 2;
            _muteSlash.X2 = Math.Max(4, IconSize - 2);
            _muteSlash.Y2 = Math.Max(4, IconSize - 2);
            _muteSlash.Stroke = Tint ?? new SolidColorBrush(ink);
            _muteSlash.Visibility = Visibility.Visible;
        }
        else
        {
            _muteSlash.Visibility = Visibility.Collapsed;
        }
    }

    private Color ResolveInkColor(bool dark)
    {
        if (Tint is SolidColorBrush scb) return scb.Color;
        return dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 35, 34, 32);
    }

    private static string ResolveAsset(string role, bool dark) => role switch
    {
        "Home" => dark ? "ui_2208" : "ui_2206",
        "Dynamic" => dark ? "ui_2211" : "ui_2212",
        "Settings" => dark ? "ui_2213" : "ui_2214",
        "Favorite" => "ui_2184",
        "Mine" => "ui_2684",
        "Refresh" => "ui_1229",
        "Left" => "ui_1273",
        "Right" => "ui_1275",
        "Pause" => "ui_1316",
        "Puzzle" => "ui_1420",
        "Profile" => "ui_1490",
        "Back" => "ui_2030",
        "Quality" => "ui_2031",
        "DanmakuSettings" => "ui_2032",
        "Finished" => "ui_2193",
        "Volume" => "ui_gramophone",
        _ => "ui_2208"
    };

    internal static Task<(int W, int H, byte[] Pixels)?> DecodeRawPixelsOffStaAsync(
        string path, BitmapAlphaMode alphaMode)
    {
        var cacheKey = $"{path}|{(int)alphaMode}";
        lock (InflightRaw)
        {
            if (InflightRaw.TryGetValue(cacheKey, out var running)) return running;
            var task = Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(path)) return ((int, int, byte[])?)null;
                    using var codec = SKCodec.Create(path);
                    if (codec == null) return null;
                    var skAlpha = alphaMode == BitmapAlphaMode.Premultiplied ? SKAlphaType.Premul : SKAlphaType.Unpremul;
                    var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, skAlpha);
                    using var bmp = new SKBitmap(info);
                    if (codec.GetPixels(info, bmp.GetPixels()) != SKCodecResult.Success)
                        return null;
                    var px = new byte[info.Width * info.Height * 4];
                    Marshal.Copy(bmp.GetPixels(), px, 0, px.Length);
                    return ((int, int, byte[])?)(info.Width, info.Height, px);
                }
                catch { return null; }
            });
            InflightRaw[cacheKey] = task;
            return task;
        }
    }

    public static bool TryGetCachedTintedAsset(string asset, Color ink, bool cropAlpha, out WriteableBitmap? cached)
    {
        var key = $"{asset}/{ink.R:X2}{ink.G:X2}{ink.B:X2}/{(cropAlpha ? 1 : 0)}";
        return Cache.TryGetValue(key, out cached);
    }

    public static async Task<WriteableBitmap?> LoadTintedAssetAsync(string asset, Color ink, bool cropAlpha = true)
    {
        var key = $"{asset}/{ink.R:X2}{ink.G:X2}{ink.B:X2}/{(cropAlpha ? 1 : 0)}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, asset + ".png");
        var decoded = await DecodeRawPixelsOffStaAsync(path, BitmapAlphaMode.Straight);
        if (decoded == null) return null;

        try
        {
            var (w, h, src) = decoded.Value;
            var (cw, ch, dst) = await Task.Run(() => BuildTintedPixels(w, h, src, ink, cropAlpha));
            if (Cache.TryGetValue(key, out cached)) return cached;
            var wb = new WriteableBitmap(cw, ch);
            using (var stream = wb.PixelBuffer.AsStream())
                stream.Write(dst, 0, dst.Length);
            wb.Invalidate();
            Cache[key] = wb;
            return wb;
        }
        catch { return null; }
    }

    public static WriteableBitmap? LoadTintedAsset(string asset, Color ink, bool cropAlpha = true)
    {
        var key = $"{asset}/{ink.R:X2}{ink.G:X2}{ink.B:X2}/{(cropAlpha ? 1 : 0)}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, asset + ".png");
        if (!File.Exists(path)) return null;

        try
        {
            var decoded = DecodeRawPixelsOffStaAsync(path, BitmapAlphaMode.Straight).GetAwaiter().GetResult();
            if (decoded == null) return null;
            var (w, h, src) = decoded.Value;
            var (cw, ch, dst) = BuildTintedPixels(w, h, src, ink, cropAlpha);

            var wb = new WriteableBitmap(cw, ch);
            using (var stream = wb.PixelBuffer.AsStream())
                stream.Write(dst, 0, dst.Length);
            wb.Invalidate();
            Cache[key] = wb;
            return wb;
        }
        catch { return null; }
    }

    private static (int W, int H, byte[] Pixels) BuildTintedPixels(int w, int h, byte[] src, Color ink, bool cropAlpha)
    {
        int left = 0, top = 0, right = w - 1, bottom = h - 1;
        if (cropAlpha)
        {
            left = w; top = h; right = -1; bottom = -1;
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    if (src[(y * w + x) * 4 + 3] > 4)
                    {
                        if (x < left) left = x;
                        if (x > right) right = x;
                        if (y < top) top = y;
                        if (y > bottom) bottom = y;
                    }
                }
            }
            if (right < left) { left = 0; top = 0; right = w - 1; bottom = h - 1; }
        }

        var cw = right - left + 1;
        var ch = bottom - top + 1;
        var dst = new byte[cw * ch * 4];
        for (var y = 0; y < ch; y++)
        {
            for (var x = 0; x < cw; x++)
            {
                var si = ((top + y) * w + (left + x)) * 4;
                var a = src[si + 3];
                var di = (y * cw + x) * 4;
                dst[di] = (byte)(ink.B * a / 255);
                dst[di + 1] = (byte)(ink.G * a / 255);
                dst[di + 2] = (byte)(ink.R * a / 255);
                dst[di + 3] = a;
            }
        }
        return (cw, ch, dst);
    }
}
