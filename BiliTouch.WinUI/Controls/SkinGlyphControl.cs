using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/SkinGlyph.cs + PhantomUiArtwork.cs：
/// 在影之刃零皮肤下，自动按透明像素外接盒裁剪并着墨色渲染游戏原版图标，其他主题透明回退到默认子图标。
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

    /// <summary>显式着色笔刷（如播放器深色播控栏上传 White，防止浅色主题下渲染成深色）。</summary>
    public Brush? Tint { get => (Brush?)GetValue(TintProperty); set => SetValue(TintProperty, value); }

    /// <summary>音量静音态（影之刃零留声机图标叠加斜杠）。</summary>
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
    private static readonly Dictionary<string, WriteableBitmap> Cache = new(StringComparer.OrdinalIgnoreCase);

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
            _fallback.Visibility = active ? Visibility.Collapsed : Visibility.Visible;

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
        _skinImage.Source = LoadTintedAsset(asset, ink, cropAlpha: true);
        _skinImage.Visibility = _skinImage.Source != null ? Visibility.Visible : Visibility.Collapsed;

        if (string.Equals(Kind, "Volume", StringComparison.Ordinal) && IsMuted && _skinImage.Source != null)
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

    public static WriteableBitmap? LoadTintedAsset(string asset, Color ink, bool cropAlpha = true)
    {
        var key = $"{asset}/{ink.R:X2}{ink.G:X2}{ink.B:X2}/{(cropAlpha ? 1 : 0)}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, asset + ".png");
        if (!File.Exists(path)) return null;

        try
        {
            using var fs = File.OpenRead(path);
            using var ras = fs.AsRandomAccessStream();
            var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
            var w = (int)decoder.PixelWidth;
            var h = (int)decoder.PixelHeight;
            var data = decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            var src = data.DetachPixelData();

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

            var wb = new WriteableBitmap(cw, ch);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(dst, 0, dst.Length);
            }
            wb.Invalidate();
            Cache[key] = wb;
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private static WriteableBitmap? LoadTintedCroppedBitmap(string asset, bool dark)
    {
        var ink = dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 35, 34, 32);
        return LoadTintedAsset(asset, ink, cropAlpha: true);
    }
}
