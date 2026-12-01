using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.UI;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/SkinActionIcon.cs + PhantomUiArtwork.cs：
/// 统一处理 Puzzle / Play / Like / Coin / Favorite 在默认主题、星引擎派对皮肤与影之刃零皮肤下的图标渲染。
/// </summary>
public sealed class SkinActionIconControl : Grid
{
    public const string PuzzleGeometryData = "M0,0 H8 V8 H0 Z M12,0 H20 V8 H12 Z M0,12 H8 V20 H0 Z M12,12 H20 V20 H12 Z";
    public const string PlayGeometryData = "M 7,4 L 18,11 L 7,18 Z";
    public const string PauseGeometryData = "M 5,4 L 9,4 L 9,18 L 5,18 Z M 12,4 L 16,4 L 16,18 L 12,18 Z";

    public static readonly DependencyProperty KindProperty =
        DependencyProperty.Register(nameof(Kind), typeof(string), typeof(SkinActionIconControl),
            new PropertyMetadata("Puzzle", OnVisualPropChanged));

    public static readonly DependencyProperty FallbackDataProperty =
        DependencyProperty.Register(nameof(FallbackData), typeof(string), typeof(SkinActionIconControl),
            new PropertyMetadata("", OnVisualPropChanged));

    public static readonly DependencyProperty FillProperty =
        DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(SkinActionIconControl),
            new PropertyMetadata(null, OnVisualPropChanged));

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(SkinActionIconControl),
            new PropertyMetadata(false, OnVisualPropChanged));

    public static readonly DependencyProperty IsPauseProperty =
        DependencyProperty.Register(nameof(IsPause), typeof(bool), typeof(SkinActionIconControl),
            new PropertyMetadata(false, OnVisualPropChanged));

    public static readonly DependencyProperty CountProperty =
        DependencyProperty.Register(nameof(Count), typeof(int), typeof(SkinActionIconControl),
            new PropertyMetadata(0, OnVisualPropChanged));

    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string FallbackData { get => (string)GetValue(FallbackDataProperty); set => SetValue(FallbackDataProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public bool IsPause { get => (bool)GetValue(IsPauseProperty); set => SetValue(IsPauseProperty, value); }
    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }

    private readonly XamlPath _vectorPath;
    private readonly Image _bitmapImage;
    private string? _lastData;
    private bool _hasBasePlaybackSize;
    private double _basePlaybackW = 17;
    private double _basePlaybackH = 17;
    private Button? _playHostButton;

    private static readonly Dictionary<string, BitmapImage> RawBitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, WriteableBitmap> CroppedRawBitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<bool, WriteableBitmap> InactiveFlameCache = new();

    private static readonly Color LightInkColor = Color.FromArgb(255, 35, 34, 32);
    private static readonly Color DarkInkColor = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color PhantomBlue = Color.FromArgb(255, 65, 145, 245);
    private static readonly Color PhantomPurple = Color.FromArgb(255, 178, 110, 239);
    private static readonly Color PhantomGold = Color.FromArgb(255, 200, 155, 62);

    public SkinActionIconControl()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        _vectorPath = new XamlPath
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _bitmapImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };

        Children.Add(_vectorPath);
        Children.Add(_bitmapImage);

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
            if (_playHostButton != null)
            {
                _playHostButton.SizeChanged -= OnPlayHostButtonSizeChanged;
                _playHostButton = null;
            }
        };
    }

    private void OnPlayHostButtonSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePlaybackSize();

    private void UpdatePlaybackSize()
    {
        if (!string.Equals(Kind, "Play", StringComparison.Ordinal)) return;

        Button? btn = _playHostButton;
        if (btn == null)
        {
            for (DependencyObject? p = VisualTreeHelper.GetParent(this); p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is Button b) { btn = b; break; }
            }
            if (btn != null)
            {
                _playHostButton = btn;
                btn.SizeChanged += OnPlayHostButtonSizeChanged;
            }
        }
        if (btn == null) return; // 卡片上紧凑播放量图标保持原尺寸

        if (!_hasBasePlaybackSize)
        {
            _basePlaybackW = double.IsFinite(Width) && Width > 0 ? Width : 17;
            _basePlaybackH = double.IsFinite(Height) && Height > 0 ? Height : 17;
            _hasBasePlaybackSize = true;
        }

        if (WinUiThemeManager.IsPhantomBlade)
        {
            var bw = btn.ActualWidth > 0 ? btn.ActualWidth : (double.IsFinite(btn.Width) ? btn.Width : 38);
            var bh = btn.ActualHeight > 0 ? btn.ActualHeight : (double.IsFinite(btn.Height) ? btn.Height : 38);
            var size = Math.Clamp(Math.Min(bw, bh) - 2, 22, 40);
            if (Math.Abs(Width - size) > 0.5) Width = size;
            if (Math.Abs(Height - size) > 0.5) Height = size;
        }
        else
        {
            if (Math.Abs(Width - _basePlaybackW) > 0.5) Width = _basePlaybackW;
            if (Math.Abs(Height - _basePlaybackH) > 0.5) Height = _basePlaybackH;
        }
    }

    private static void OnVisualPropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkinActionIconControl c) c.Refresh();
    }

    private bool IsCompact => (double.IsFinite(Width) ? Width : ActualWidth) <= 22;

    public void Refresh()
    {
        var kind = Kind ?? "Puzzle";
        var dark = WinUiThemeManager.IsDark;

        if (kind == "Play")
            UpdatePlaybackSize();

        // 1. 影之刃零皮肤
        if (WinUiThemeManager.IsPhantomBlade)
        {
            ImageSource? src = null;
            if (kind == "Play")
            {
                if (!IsPause)
                {
                    // 裁剪透明外边距后全尺寸铺满按钮框（与原版 WPF UpdatePlaybackSize 1:1）
                    src = LoadCroppedRawSkinBitmap(WinUiThemeManager.SkinPhantomBlade, "play")
                          ?? (ImageSource?)LoadRawSkinBitmap(WinUiThemeManager.SkinPhantomBlade, "play");
                }
                else
                {
                    var tint = ExtractColor(Fill, dark ? DarkInkColor : LightInkColor);
                    src = SkinGlyphControl.LoadTintedAsset("ui_1316", tint, cropAlpha: true);
                }
            }
            else if (kind is "Puzzle" or "Like" or "Coin" or "Favorite")
            {
                src = ResolvePhantomActionBitmap(kind, dark, IsActive, Count, IsCompact);
            }

            if (src != null)
            {
                _vectorPath.Visibility = Visibility.Collapsed;
                _bitmapImage.Source = src;
                _bitmapImage.Visibility = Visibility.Visible;
                return;
            }
        }

        // 2. 吉星派对 & 崩坏：星穹铁道皮肤（Play 保持默认矢量，其余走彩色 action_*.png）
        if ((WinUiThemeManager.IsStarParty || WinUiThemeManager.IsHonkaiStarRail) && kind != "Play")
        {
            var folder = WinUiThemeManager.IsHonkaiStarRail
                ? WinUiThemeManager.SkinHonkaiStarRail
                : WinUiThemeManager.SkinStarParty;
            var name = kind switch
            {
                "Coin" => Count > 1 ? "action_coins" : "action_coin",
                "Favorite" => "action_favorite",
                "Puzzle" => "action_puzzle",
                _ => "action_like"
            };
            var src = LoadRawSkinBitmap(folder, name);
            if (src != null)
            {
                _vectorPath.Visibility = Visibility.Collapsed;
                _bitmapImage.Source = src;
                _bitmapImage.Visibility = Visibility.Visible;
                return;
            }
        }

        // 3. 默认矢量路径回退
        _bitmapImage.Visibility = Visibility.Collapsed;
        _vectorPath.Visibility = Visibility.Visible;
        var data = !string.IsNullOrEmpty(FallbackData)
            ? FallbackData
            : kind switch
            {
                "Play" => IsPause ? PauseGeometryData : PlayGeometryData,
                "Puzzle" => PuzzleGeometryData,
                "Like" => BiliIcons.LikePath,
                "Coin" => BiliIcons.CoinPath,
                "Favorite" => BiliIcons.FavoritePath,
                _ => PuzzleGeometryData
            };
        if (_lastData != data)
        {
            _lastData = data;
            _vectorPath.Data = BiliIcons.ParseGeometry(data);
        }
        _vectorPath.Fill = Fill ?? (Application.Current.Resources["BiliTextPrimaryBrush"] as Brush);
    }

    private static ImageSource? ResolvePhantomActionBitmap(string kind, bool dark, bool active, int count, bool compact)
    {
        var ink = dark ? DarkInkColor : LightInkColor;
        var asset = kind switch
        {
            "Like" => compact ? "ui_2114" : active ? "ui_0397" : "ui_0395",
            "Coin" => compact ? "ui_1325" : count >= 2 ? "ui_1335" : count == 1 ? "ui_1336" : "ui_1327",
            "Favorite" => compact ? "ui_2184" : dark ? "ui_1334" : "ui_1333",
            "Puzzle" => "ui_1420",
            _ => "ui_1420"
        };

        if (kind == "Like" && !compact && !active)
            return LoadInactiveFlame(dark);

        Color? tint = null;
        if (kind == "Like" && compact) tint = active ? PhantomPurple : ink;
        else if (kind == "Coin" && (compact || count == 0)) tint = count >= 2 ? null : count == 1 ? PhantomGold : ink;
        else if (kind == "Favorite") tint = active ? PhantomBlue : ink;
        else if (kind == "Puzzle") tint = ink;

        if (tint.HasValue)
            return SkinGlyphControl.LoadTintedAsset(asset, tint.Value, cropAlpha: true);

        return LoadCroppedRawSkinBitmap(WinUiThemeManager.SkinPhantomBlade, asset)
            ?? (ImageSource?)LoadRawSkinBitmap(WinUiThemeManager.SkinPhantomBlade, asset);
    }

    private static WriteableBitmap? LoadCroppedRawSkinBitmap(string skinId, string asset)
    {
        var key = $"{skinId}/{asset}";
        if (CroppedRawBitmapCache.TryGetValue(key, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", skinId, asset + ".png");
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
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            var src = data.DetachPixelData();

            int left = w, top = h, right = -1, bottom = -1;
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

            var cw = right - left + 1;
            var ch = bottom - top + 1;
            var dst = new byte[cw * ch * 4];
            for (var y = 0; y < ch; y++)
            {
                Buffer.BlockCopy(src, ((top + y) * w + left) * 4, dst, y * cw * 4, cw * 4);
            }

            var wb = new WriteableBitmap(cw, ch);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(dst, 0, dst.Length);
            }
            wb.Invalidate();
            CroppedRawBitmapCache[key] = wb;
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadRawSkinBitmap(string skinId, string asset)
    {
        var key = $"{skinId}/{asset}";
        if (RawBitmapCache.TryGetValue(key, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", skinId, asset + ".png");
        if (!File.Exists(path)) return null;

        try
        {
            var bmp = new BitmapImage(new Uri(path));
            RawBitmapCache[key] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static WriteableBitmap? LoadInactiveFlame(bool dark)
    {
        if (InactiveFlameCache.TryGetValue(dark, out var cached)) return cached;

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, "ui_0395.png");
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

            int left = w, top = h, right = -1, bottom = -1;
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

            var cw = right - left + 1;
            var ch = bottom - top + 1;
            var dst = new byte[cw * ch * 4];
            for (var y = 0; y < ch; y++)
            {
                for (var x = 0; x < cw; x++)
                {
                    var si = ((top + y) * w + (left + x)) * 4;
                    var a = src[si + 3];
                    var lum = 0.0722 * src[si] + 0.7152 * src[si + 1] + 0.2126 * src[si + 2];
                    var level = Math.Clamp((lum - 212.0) / 43.0, 0.0, 1.0);
                    var tone = (byte)Math.Round(dark ? 164.0 + 86.0 * level : 184.0 - 148.0 * level);
                    var p = (byte)(tone * a / 255);
                    var di = (y * cw + x) * 4;
                    dst[di] = p;
                    dst[di + 1] = p;
                    dst[di + 2] = p;
                    dst[di + 3] = a;
                }
            }

            var wb = new WriteableBitmap(cw, ch);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(dst, 0, dst.Length);
            }
            wb.Invalidate();
            InactiveFlameCache[dark] = wb;
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private static Color ExtractColor(Brush? brush, Color fallback) =>
        brush is SolidColorBrush scb ? scb.Color : fallback;
}
