using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.WinUI.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/SkinSurface.cs + PhantomBladeSurface.cs：
/// 用 Win2D GPU 绘制 StarParty（渐变底 + FlipXY 镜像平铺 tail_bg + 淡入 head_bg + 金边）
/// 与 PhantomBladeZero（织布 weave + 金箔 foil + 墨迹 divider + 宣纸 paper/brush），绝不拉伸变形。
/// </summary>
public sealed partial class SkinSurfaceControl : UserControl
{
    public string Kind { get; set; } = "Rail";

    private readonly Dictionary<string, CanvasBitmap> _bitmaps = new(StringComparer.OrdinalIgnoreCase);
    private string _loadedSkinId = "";
    private bool _resourcesReady;
    private bool _disposed;

    public SkinSurfaceControl()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_disposed) return;
            WinUiThemeManager.SkinChanged -= OnThemeOrSkinChanged;
            WinUiThemeManager.ThemeChanged -= OnThemeOrSkinChanged;
            WinUiThemeManager.SkinChanged += OnThemeOrSkinChanged;
            WinUiThemeManager.ThemeChanged += OnThemeOrSkinChanged;
            UpdateVisibilityAndInvalidate();
        };
        Unloaded += (_, _) =>
        {
            WinUiThemeManager.SkinChanged -= OnThemeOrSkinChanged;
            WinUiThemeManager.ThemeChanged -= OnThemeOrSkinChanged;
        };
    }

    /// <summary>供次级窗口关闭时彻底释放 Win2D CanvasControl 与 GPU 位图资源，打破循环引用防止 VRAM 泄漏。</summary>
    public void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;
        WinUiThemeManager.SkinChanged -= OnThemeOrSkinChanged;
        WinUiThemeManager.ThemeChanged -= OnThemeOrSkinChanged;
        ReleaseBitmaps();
        try
        {
            SurfaceCanvas.CreateResources -= OnCreateResources;
            SurfaceCanvas.Draw -= OnDraw;
            SurfaceCanvas.RemoveFromVisualTree();
        }
        catch { }
    }

    private void ReleaseBitmaps()
    {
        foreach (var bmp in _bitmaps.Values)
        {
            try { bmp.Dispose(); } catch { }
        }
        _bitmaps.Clear();
        _loadedSkinId = "";
        _resourcesReady = false;
    }

    private void OnThemeOrSkinChanged()
    {
        if (_disposed) return;
        UpdateVisibilityAndInvalidate();
    }

    public void UpdateVisibilityAndInvalidate()
    {
        if (_disposed) return;
        var show = Kind == "Content"
            ? WinUiThemeManager.IsPhantomBlade
            : WinUiThemeManager.IsSkinEnabled;
        Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (Visibility == Visibility.Visible)
        {
            var curSkin = CoreSvc.Settings.SkinId ?? "";
            if (!string.Equals(_loadedSkinId, curSkin, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(_loadingSkinId, curSkin, StringComparison.OrdinalIgnoreCase) && SurfaceCanvas.ReadyToDraw)
            {
                _ = LoadActiveSkinBitmapsAsync(SurfaceCanvas);
            }
            SurfaceCanvas.Invalidate();
        }
        else if (_bitmaps.Count > 0 || _loadingSkinId != null)
        {
            _loadGen++;
            _loadingSkinId = null;
            // 主题关闭时主动释放未使用的 GPU 纹理，节省显存
            ReleaseBitmaps();
        }
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        if (_disposed) return;
        args.TrackAsyncAction(LoadActiveSkinBitmapsAsync(sender).AsAsyncAction());
    }

    private int _loadGen;
    private string? _loadingSkinId;

    /// <summary>仅按当前激活主题按需加载对应纹理（显存占用降为原全量加载的 1/3），代际号严格隔离并发切肤避免 Double-Dispose 与跨皮肤混拼。</summary>
    private async Task LoadActiveSkinBitmapsAsync(CanvasControl sender)
    {
        if (_disposed) return;
        var myGen = ++_loadGen;
        ReleaseBitmaps();

        var skinId = CoreSvc.Settings.SkinId ?? "";
        _loadingSkinId = null;
        if (!WinUiThemeManager.IsSkinEnabled || (Kind == "Content" && !WinUiThemeManager.IsPhantomBlade)) return;
        _loadingSkinId = skinId;

        var loaded = new Dictionary<string, CanvasBitmap>(StringComparer.OrdinalIgnoreCase);
        var baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins");
        async Task LoadIntoTemp(string key, string path, bool stripAlpha)
        {
            if (_disposed || myGen != _loadGen) return;
            var bmp = await LoadBitmapAsync(sender, path, stripAlpha);
            if (bmp == null) return;
            if (_disposed || myGen != _loadGen)
            {
                try { bmp.Dispose(); } catch { }
                return;
            }
            loaded[key] = bmp;
        }

        if (WinUiThemeManager.IsPhantomBlade)
        {
            if (Kind == "Content")
            {
                await LoadIntoTemp("PhantomBladeZero/paper", Path.Combine(baseDir, "PhantomBladeZero", "paper.png"), stripAlpha: false);
                await LoadIntoTemp("PhantomBladeZero/brush", Path.Combine(baseDir, "PhantomBladeZero", "brush.png"), stripAlpha: false);
            }
            else
            {
                await LoadIntoTemp("PhantomBladeZero/weave", Path.Combine(baseDir, "PhantomBladeZero", "weave.png"), stripAlpha: true);
                await LoadIntoTemp("PhantomBladeZero/foil", Path.Combine(baseDir, "PhantomBladeZero", "foil.png"), stripAlpha: false);
                await LoadIntoTemp("PhantomBladeZero/divider", Path.Combine(baseDir, "PhantomBladeZero", "divider.png"), stripAlpha: false);
            }
        }
        else if (WinUiThemeManager.IsHonkaiStarRail)
        {
            await LoadIntoTemp("HonkaiStarRail/tail_bg", Path.Combine(baseDir, "HonkaiStarRail", "tail_bg.png"), stripAlpha: false);
            if (Kind != "Rail") await LoadIntoTemp("HonkaiStarRail/head_bg", Path.Combine(baseDir, "HonkaiStarRail", "head_bg.jpg"), stripAlpha: false);
        }
        else
        {
            await LoadIntoTemp("StarParty/tail_bg", Path.Combine(baseDir, "StarParty", "tail_bg.png"), stripAlpha: false);
            if (Kind != "Rail") await LoadIntoTemp("StarParty/head_bg", Path.Combine(baseDir, "StarParty", "head_bg.png"), stripAlpha: false);
        }

        if (_disposed || myGen != _loadGen)
        {
            foreach (var b in loaded.Values) try { b.Dispose(); } catch { }
            return;
        }

        ReleaseBitmaps();
        foreach (var kv in loaded) _bitmaps[kv.Key] = kv.Value;
        _loadingSkinId = null;
        _loadedSkinId = skinId;
        _resourcesReady = true;
        try { sender.Invalidate(); } catch { }
    }

    private static async Task<CanvasBitmap?> LoadBitmapAsync(CanvasControl sender, string path, bool stripAlpha)
    {
        if (!File.Exists(path)) return null;
        try
        {
            if (stripAlpha)
            {
                // 与 WPF FormatConvertedBitmap(Bgr32) 一致：用 BitmapDecoder 按 Straight Alpha 解码出真实纤维 RGB，
                // 再把 alpha 统一设为 255（避免 CanvasBitmap 预乘 12% alpha 导致织布发黑）
                using var fs = File.OpenRead(path);
                using var ras = fs.AsRandomAccessStream();
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras);
                var data = await decoder.GetPixelDataAsync(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                    new Windows.Graphics.Imaging.BitmapTransform(),
                    Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
                var bytes = data.DetachPixelData();
                for (var i = 3; i < bytes.Length; i += 4)
                    bytes[i] = 255;
                return CanvasBitmap.CreateFromBytes(
                    sender, bytes, (int)decoder.PixelWidth, (int)decoder.PixelHeight,
                    Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);
            }
            return await CanvasBitmap.LoadAsync(sender, path);
        }
        catch { return null; }
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (!_resourcesReady || !WinUiThemeManager.IsSkinEnabled) return;
        var w = (float)sender.ActualWidth;
        var h = (float)sender.ActualHeight;
        if (w <= 0 || h <= 0) return;

        var ds = args.DrawingSession;
        var dark = WinUiThemeManager.IsDark;

        if (WinUiThemeManager.IsPhantomBlade)
            DrawPhantomBlade(sender, ds, w, h, dark);
        else
            DrawStarParty(sender, ds, w, h, dark);
    }

    private void DrawStarParty(CanvasControl sender, CanvasDrawingSession ds, float w, float h, bool dark)
    {
        var bounds = new Rect(0, 0, w, h);
        var hsr = WinUiThemeManager.IsHonkaiStarRail;
        var prefix = hsr ? "HonkaiStarRail" : "StarParty";
        var foundation = hsr
            ? (dark ? Color.FromArgb(255, 16, 33, 75) : Color.FromArgb(255, 219, 235, 255))
            : (dark ? Color.FromArgb(255, 88, 37, 63) : Color.FromArgb(255, 255, 220, 237));
        var tileCrop = hsr ? new Rect(0.21, 0.46, 0.56, 0.49) : new Rect(0.08, 0.24, 0.80, 0.70);
        var tileW = hsr ? 560f : 460f;
        var tileH = hsr ? 128f : 81f;

        if (Kind == "Rail")
        {
            var sideColor = (Application.Current.Resources["BiliSideBarBackgroundBrush"] as SolidColorBrush)?.Color
                ?? (dark ? Color.FromArgb(255, 0x20, 0x20, 0x20) : Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
            var gradH = Math.Max(240f, h);
            using var baseFill = new CanvasLinearGradientBrush(sender, new[]
            {
                new CanvasGradientStop { Position = 0f, Color = foundation },
                new CanvasGradientStop { Position = Math.Min(0.95f, 112f / gradH), Color = foundation },
                new CanvasGradientStop { Position = 1f, Color = sideColor }
            })
            {
                StartPoint = new Vector2(0, 0),
                EndPoint = new Vector2(0, gradH)
            };
            ds.FillRectangle(bounds, baseFill);

            DrawMirroredTile(sender, ds, $"{prefix}/tail_bg", bounds,
                srcCropNorm: tileCrop,
                tileW: tileW, tileH: tileH,
                opacity: hsr ? (dark ? 0.36f : 0.14f) : (dark ? 0.14f : 0.12f),
                phaseX: 0f);

            if (hsr)
            {
                using var rimBrush = new CanvasLinearGradientBrush(sender, new[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(dark ? (byte)185 : (byte)215, 0x84, 0xD5, 0xFF) },
                    new CanvasGradientStop { Position = 0.48f, Color = Color.FromArgb(dark ? (byte)120 : (byte)150, 0xE6, 0xC6, 0x7A) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 0xE6, 0xC6, 0x7A) }
                })
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(0, h)
                };
                ds.FillRectangle(new Rect(Math.Max(0, w - 1), 0, 1, h), rimBrush);
            }
            else
            {
                var rim = Color.FromArgb(dark ? (byte)170 : (byte)210, 255, 211, 75);
                ds.FillRectangle(new Rect(Math.Max(0, w - 1), 0, 1, h), rim);
            }
        }
        else
        {
            // Shared Header: left-to-right fade mask
            using var fadeBrush = new CanvasLinearGradientBrush(sender, new[]
            {
                new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(255, 255, 255, 255) },
                new CanvasGradientStop { Position = hsr ? 0.22f : 0.15f, Color = Color.FromArgb(255, 255, 255, 255) },
                new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 255, 255, 255) }
            })
            {
                StartPoint = new Vector2(0, 0),
                EndPoint = new Vector2(w, 0)
            };

            using (ds.CreateLayer(fadeBrush))
            {
                ds.FillRectangle(bounds, foundation);
                DrawMirroredTile(sender, ds, $"{prefix}/tail_bg", bounds,
                    srcCropNorm: tileCrop,
                    tileW: tileW, tileH: tileH,
                    opacity: hsr ? (dark ? 0.44f : 0.15f) : (dark ? 0.14f : 0.12f),
                    phaseX: 96f);

                if (_bitmaps.TryGetValue($"{prefix}/head_bg", out var art))
                {
                    var artW = hsr
                        ? h * (float)art.SizeInPixels.Width / Math.Max(1f, art.SizeInPixels.Height)
                        : h * (float)art.SizeInPixels.Width / Math.Max(1f, art.SizeInPixels.Height - 27f);
                    var srcRect = hsr
                        ? new Rect(0, 0, art.SizeInPixels.Width, art.SizeInPixels.Height)
                        : new Rect(0, art.SizeInPixels.Height * (27.0 / 264.0), art.SizeInPixels.Width, art.SizeInPixels.Height * (237.0 / 264.0));
                    var destRect = new Rect(0, 0, artW, h);
                    using var wordMask = new CanvasLinearGradientBrush(sender, new[]
                    {
                        new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(0, 255, 255, 255) },
                        new CanvasGradientStop { Position = hsr ? 0.12f : 0.14f, Color = Color.FromArgb(255, 255, 255, 255) },
                        new CanvasGradientStop { Position = hsr ? 0.68f : 0.65f, Color = Color.FromArgb(255, 255, 255, 255) },
                        new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 255, 255, 255) }
                    })
                    {
                        StartPoint = new Vector2(0, 0),
                        EndPoint = new Vector2(artW, 0)
                    };
                    using (ds.CreateLayer(hsr ? (dark ? 0.42f : 0.24f) : (dark ? 0.16f : 0.22f)))
                    using (ds.CreateLayer(wordMask))
                    {
                        ds.DrawImage(art, destRect, srcRect);
                    }
                }
            }

            // 1.5px bottom rim (星穹铁道星轨蓝金渐变 / 吉星派对金边)
            if (hsr)
            {
                using var starlightRim = new CanvasLinearGradientBrush(sender, new[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(dark ? (byte)205 : (byte)220, 0x84, 0xD5, 0xFF) },
                    new CanvasGradientStop { Position = 0.38f, Color = Color.FromArgb(dark ? (byte)165 : (byte)185, 0xE6, 0xC6, 0x7A) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 0xE6, 0xC6, 0x7A) }
                })
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(w, 0)
                };
                ds.FillRectangle(new Rect(0, Math.Max(0, h - 1.5f), w, 1.5f), starlightRim);
            }
            else
            {
                using var goldRim = new CanvasLinearGradientBrush(sender, new[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(210, 255, 211, 75) },
                    new CanvasGradientStop { Position = 0.4f, Color = Color.FromArgb(150, 255, 211, 75) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 255, 211, 75) }
                })
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(w, 0)
                };
                ds.FillRectangle(new Rect(0, Math.Max(0, h - 1.5f), w, 1.5f), goldRim);
            }
        }
    }

    private void DrawPhantomBlade(CanvasControl sender, CanvasDrawingSession ds, float w, float h, bool dark)
    {
        var bounds = new Rect(0, 0, w, h);
        var rail = Kind == "Rail";

        if (Kind == "Content")
        {
            DrawMirroredTile(sender, ds, "PhantomBladeZero/paper", bounds,
                srcCropNorm: new Rect(0.06, 0.06, 0.88, 0.88),
                tileW: 760f, tileH: 610f, opacity: dark ? 0.23f : 0.60f, phaseX: 0f);
            if (_bitmaps.TryGetValue("PhantomBladeZero/brush", out var brushImg))
            {
                using (ds.CreateLayer(dark ? 0.46f : 0.18f))
                {
                    ds.DrawImage(brushImg, new Rect(0, Math.Max(0, h - 170), w, 170));
                }
            }
            return;
        }

        var baseColor = dark ? Color.FromArgb(255, 26, 29, 28) : Color.FromArgb(255, 230, 225, 212);
        ds.FillRectangle(bounds, baseColor);

        DrawMirroredTile(sender, ds, "PhantomBladeZero/weave", bounds,
            srcCropNorm: new Rect(0.06, 0.20, 0.88, 0.60),
            tileW: 310f, tileH: 78f, opacity: dark ? 0.92f : 0.22f, phaseX: 0f);

        DrawMirroredTile(sender, ds, "PhantomBladeZero/foil", bounds,
            srcCropNorm: new Rect(0.03, 0.08, 0.94, 0.84),
            tileW: 350f, tileH: 56f, opacity: dark ? (rail ? 0.13f : 0.07f) : (rail ? 0.12f : 0.07f), phaseX: 0f);

        // 1:1 复刻 WPF PhantomBladeSurface.Divider：用 divider.png 作为不透明蒙版画 3px 笔刷墨线
        var divColor = dark ? Color.FromArgb(210, 220, 219, 209) : Color.FromArgb(180, 96, 77, 48);
        if (_bitmaps.TryGetValue("PhantomBladeZero/divider", out var divBmp))
        {
            var prevTransform = ds.Transform;
            var length = rail ? h : w;
            if (rail)
                ds.Transform = new Matrix3x2(0, 1, -1, 0, w, 0) * prevTransform;
            var y = rail ? 0f : h - 3f;
            var dbw = (double)divBmp.Size.Width;
            var dbh = (double)divBmp.Size.Height;
            var srcRect = new Rect(0, 0.30 * dbh, dbw, 0.40 * dbh);
            using var mask = new CanvasImageBrush(sender, divBmp)
            {
                SourceRectangle = srcRect,
                Transform = Matrix3x2.CreateScale(
                    length / (float)Math.Max(1.0, srcRect.Width),
                    3f / (float)Math.Max(1.0, srcRect.Height)) * Matrix3x2.CreateTranslation(0, y)
            };
            using (ds.CreateLayer(mask))
            {
                ds.FillRectangle(new Rect(0, y, length, 3), divColor);
            }
            ds.Transform = prevTransform;
        }
        else if (rail)
        {
            ds.FillRectangle(new Rect(Math.Max(0, w - 2), 0, 2, h), divColor);
        }
        else
        {
            ds.FillRectangle(new Rect(0, Math.Max(0, h - 2), w, 2), divColor);
        }
    }

    private void DrawMirroredTile(
        CanvasControl sender,
        CanvasDrawingSession ds,
        string bitmapKey,
        Rect bounds,
        Rect srcCropNorm,
        float tileW,
        float tileH,
        float opacity,
        float phaseX)
    {
        if (!_bitmaps.TryGetValue(bitmapKey, out var bmp)) return;
        var bw = (double)bmp.Size.Width;
        var bh = (double)bmp.Size.Height;
        if (bw <= 0 || bh <= 0) return;

        var srcRect = new Rect(
            srcCropNorm.X * bw,
            srcCropNorm.Y * bh,
            srcCropNorm.Width * bw,
            srcCropNorm.Height * bh);

        using var brush = new CanvasImageBrush(sender, bmp)
        {
            SourceRectangle = srcRect,
            ExtendX = CanvasEdgeBehavior.Mirror,
            ExtendY = CanvasEdgeBehavior.Mirror,
            Opacity = opacity,
            Transform = Matrix3x2.CreateScale(
                tileW / (float)Math.Max(1.0, srcRect.Width),
                tileH / (float)Math.Max(1.0, srcRect.Height)) * Matrix3x2.CreateTranslation(-phaseX, 0f)
        };
        ds.FillRectangle(bounds, brush);
    }
}
