using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Uno.WinUI.Graphics2DSK;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// Linux/Skia 1:1 像素复刻原版 Win2D SkinSurfaceControl：
/// - 使用进程级单份共享纹理缓存（SharedSkinTextures），避免主窗/播放窗/多面板 6× 重复解码占用原生内存；
/// - 切皮肤或关闭装扮时立即释放旧皮肤 SKBitmap 与瓦片子图，消除连续热切皮肤导致的 RSS 爬升；
/// - 预裁切瓦片子图，RenderOverride 零 ExtractSubset 临时分配。
/// </summary>
public sealed partial class SkinSurfaceControl : UserControl
{
    public string Kind { get; set; } = "Rail";

    private sealed class SkinPack : IDisposable
    {
        public required string SkinId { get; init; }
        public Dictionary<string, SKBitmap> Bitmaps { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SKBitmap> TileSubsets { get; } = new(StringComparer.OrdinalIgnoreCase);
        private int _refCount = 1;
        private bool _disposed;

        public bool TryAddRef()
        {
            lock (this)
            {
                if (_disposed || _refCount <= 0) return false;
                _refCount++;
                return true;
            }
        }

        public void Release()
        {
            bool disposeNow;
            lock (this)
            {
                if (_disposed) return;
                _refCount--;
                disposeNow = _refCount <= 0;
                if (disposeNow) _disposed = true;
            }
            if (disposeNow) Dispose();
        }

        public SKBitmap? GetOrExtractSubset(string bitmapKey, SKRect srcCropNorm)
        {
            if (!Bitmaps.TryGetValue(bitmapKey, out var bmp) || bmp.Width <= 0 || bmp.Height <= 0)
                return null;
            var cacheKey = $"{bitmapKey}|{srcCropNorm.Left:F3},{srcCropNorm.Top:F3},{srcCropNorm.Right:F3},{srcCropNorm.Bottom:F3}";
            lock (TileSubsets)
            {
                if (TileSubsets.TryGetValue(cacheKey, out var cached))
                    return cached;
                var sx = Math.Clamp((int)Math.Floor(srcCropNorm.Left * bmp.Width), 0, bmp.Width - 1);
                var sy = Math.Clamp((int)Math.Floor(srcCropNorm.Top * bmp.Height), 0, bmp.Height - 1);
                var sw = Math.Clamp((int)Math.Ceiling(srcCropNorm.Width * bmp.Width), 1, bmp.Width - sx);
                var sh = Math.Clamp((int)Math.Ceiling(srcCropNorm.Height * bmp.Height), 1, bmp.Height - sy);
                var subset = new SKBitmap();
                if (!bmp.ExtractSubset(subset, new SKRectI(sx, sy, sx + sw, sy + sh)))
                {
                    subset.Dispose();
                    return null;
                }
                TileSubsets[cacheKey] = subset;
                return subset;
            }
        }

        public void Dispose()
        {
            lock (TileSubsets)
            {
                foreach (var s in TileSubsets.Values) try { s.Dispose(); } catch { }
                TileSubsets.Clear();
            }
            foreach (var b in Bitmaps.Values) try { b.Dispose(); } catch { }
            Bitmaps.Clear();
        }
    }

    private static readonly object SharedLock = new();
    private static SkinPack? _sharedPack;
    private static string _loadingSkinId = "";
    private static Task<SkinPack?>? _sharedLoadTask;

    internal static void ReleaseSharedTextures()
    {
        SkinPack? old;
        lock (SharedLock)
        {
            old = _sharedPack;
            _sharedPack = null;
            _loadingSkinId = "";
            _sharedLoadTask = null;
        }
        old?.Release();
    }

    private static Task<SkinPack?> AcquireSharedPackAsync(string skinId)
    {
        lock (SharedLock)
        {
            if (_sharedPack != null && string.Equals(_sharedPack.SkinId, skinId, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<SkinPack?>(_sharedPack);
            if (_sharedLoadTask != null && string.Equals(_loadingSkinId, skinId, StringComparison.OrdinalIgnoreCase))
                return _sharedLoadTask;

            _loadingSkinId = skinId;
            var task = Task.Run(() => BuildSkinPack(skinId));
            _sharedLoadTask = task;
            _ = task.ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                var built = t.Result;
                SkinPack? old = null;
                lock (SharedLock)
                {
                    if (!string.Equals(_loadingSkinId, skinId, StringComparison.OrdinalIgnoreCase))
                    {
                        built?.Release();
                        return;
                    }
                    old = _sharedPack;
                    _sharedPack = built;
                    _sharedLoadTask = null;
                }
                old?.Release();
                if (old != null)
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }, TaskScheduler.Default);
            return task;
        }
    }

    private static SkinPack? BuildSkinPack(string skinId)
    {
        if (string.IsNullOrWhiteSpace(skinId)) return null;
        var pack = new SkinPack { SkinId = skinId };
        var baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins");

        void TryLoad(string key, string path, bool stripAlpha, int maxEdge = 1600)
        {
            var bmp = LoadBitmap(path, stripAlpha, maxEdge);
            if (bmp != null) pack.Bitmaps[key] = bmp;
        }

        if (string.Equals(skinId, WinUiThemeManager.SkinPhantomBlade, StringComparison.OrdinalIgnoreCase))
        {
            TryLoad("PhantomBladeZero/weave", Path.Combine(baseDir, "PhantomBladeZero", "weave.png"), stripAlpha: true, maxEdge: 1024);
            TryLoad("PhantomBladeZero/foil", Path.Combine(baseDir, "PhantomBladeZero", "foil.png"), stripAlpha: false, maxEdge: 1024);
            TryLoad("PhantomBladeZero/divider", Path.Combine(baseDir, "PhantomBladeZero", "divider.png"), stripAlpha: false, maxEdge: 1024);
            TryLoad("PhantomBladeZero/paper", Path.Combine(baseDir, "PhantomBladeZero", "paper.png"), stripAlpha: false, maxEdge: 1280);
            TryLoad("PhantomBladeZero/brush", Path.Combine(baseDir, "PhantomBladeZero", "brush.png"), stripAlpha: false, maxEdge: 1280);
        }
        else if (string.Equals(skinId, WinUiThemeManager.SkinHonkaiStarRail, StringComparison.OrdinalIgnoreCase))
        {
            TryLoad("HonkaiStarRail/tail_bg", Path.Combine(baseDir, "HonkaiStarRail", "tail_bg.png"), stripAlpha: false, maxEdge: 1280);
            TryLoad("HonkaiStarRail/head_bg", Path.Combine(baseDir, "HonkaiStarRail", "head_bg.jpg"), stripAlpha: false, maxEdge: 1440);
        }
        else if (string.Equals(skinId, WinUiThemeManager.SkinStarParty, StringComparison.OrdinalIgnoreCase))
        {
            TryLoad("StarParty/tail_bg", Path.Combine(baseDir, "StarParty", "tail_bg.png"), stripAlpha: false, maxEdge: 1280);
            TryLoad("StarParty/head_bg", Path.Combine(baseDir, "StarParty", "head_bg.png"), stripAlpha: false, maxEdge: 1440);
        }

        return pack;
    }

    private readonly SkinCanvas _canvas;
    private string _loadedSkinId = "";
    private bool _disposed;
    private int _loadGen;

    private sealed class SkinCanvas(SkinSurfaceControl owner) : SKCanvasElement
    {
        protected override void RenderOverride(SKCanvas canvas, Size area) =>
            owner.RenderSkia(canvas, (float)area.Width, (float)area.Height);
    }

    public SkinSurfaceControl()
    {
        IsHitTestVisible = false;
        _canvas = new SkinCanvas(this)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        Content = _canvas;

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

    public void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;
        WinUiThemeManager.SkinChanged -= OnThemeOrSkinChanged;
        WinUiThemeManager.ThemeChanged -= OnThemeOrSkinChanged;
        _loadedSkinId = "";
    }

    private void OnThemeOrSkinChanged()
    {
        if (_disposed) return;
        if (!WinUiThemeManager.IsSkinEnabled)
            ReleaseSharedTextures();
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
            if (!string.Equals(_loadedSkinId, curSkin, StringComparison.OrdinalIgnoreCase))
                _ = LoadActiveSkinBitmapsAsync(curSkin);
            _canvas.Invalidate();
        }
        else
        {
            _loadedSkinId = "";
        }
    }

    private async Task LoadActiveSkinBitmapsAsync(string skinId)
    {
        if (_disposed) return;
        var myGen = ++_loadGen;
        if (!WinUiThemeManager.IsSkinEnabled)
        {
            _loadedSkinId = "";
            return;
        }

        var pack = await AcquireSharedPackAsync(skinId);
        if (_disposed || myGen != _loadGen || pack == null) return;
        _loadedSkinId = skinId;
        _canvas.Invalidate();
    }

    private static SKBitmap? LoadBitmap(string path, bool stripAlpha, int maxEdge)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec == null) return null;
            var srcW = codec.Info.Width;
            var srcH = codec.Info.Height;
            if (srcW <= 0 || srcH <= 0) return null;

            var alphaType = stripAlpha ? SKAlphaType.Unpremul : SKAlphaType.Premul;
            var rawInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, alphaType);
            var raw = new SKBitmap(rawInfo);
            if (codec.GetPixels(rawInfo, raw.GetPixels()) != SKCodecResult.Success)
            {
                raw.Dispose();
                return null;
            }

            if (stripAlpha)
            {
                var byteLen = srcW * srcH * 4;
                var buf = new byte[byteLen];
                Marshal.Copy(raw.GetPixels(), buf, 0, byteLen);
                for (var i = 3; i < buf.Length; i += 4) buf[i] = 255;
                Marshal.Copy(buf, 0, raw.GetPixels(), byteLen);
            }

            var longest = Math.Max(srcW, srcH);
            if (maxEdge > 0 && longest > maxEdge)
            {
                var scale = (double)maxEdge / longest;
                var tw = Math.Max(1, (int)Math.Round(srcW * scale));
                var th = Math.Max(1, (int)Math.Round(srcH * scale));
                var dstInfo = new SKImageInfo(tw, th, SKColorType.Bgra8888, stripAlpha ? SKAlphaType.Opaque : SKAlphaType.Premul);
                var resized = raw.Resize(dstInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                raw.Dispose();
                return resized;
            }

            return raw;
        }
        catch { return null; }
    }

    private static SKColor ToSk(Color c) => new(c.R, c.G, c.B, c.A);

    private void RenderSkia(SKCanvas canvas, float w, float h)
    {
        if (!WinUiThemeManager.IsSkinEnabled || w <= 0 || h <= 0) return;
        SkinPack? pack;
        lock (SharedLock)
        {
            pack = _sharedPack;
            if (pack == null || !pack.TryAddRef()) return;
        }

        try
        {
            var dark = WinUiThemeManager.IsDark;
            if (WinUiThemeManager.IsPhantomBlade)
                DrawPhantomBlade(pack, canvas, w, h, dark);
            else
                DrawStarParty(pack, canvas, w, h, dark);
        }
        finally
        {
            pack.Release();
        }
    }

    private void DrawStarParty(SkinPack pack, SKCanvas canvas, float w, float h, bool dark)
    {
        var bounds = new SKRect(0, 0, w, h);
        var hsr = WinUiThemeManager.IsHonkaiStarRail;
        var prefix = hsr ? "HonkaiStarRail" : "StarParty";
        var foundation = hsr
            ? (dark ? new SKColor(16, 33, 75, 255) : new SKColor(219, 235, 255, 255))
            : (dark ? new SKColor(88, 37, 63, 255) : new SKColor(255, 220, 237, 255));
        var tileCrop = hsr ? new SKRect(0.21f, 0.46f, 0.77f, 0.95f) : new SKRect(0.08f, 0.24f, 0.88f, 0.94f);
        var tileW = hsr ? 560f : 460f;
        var tileH = hsr ? 128f : 81f;

        if (Kind == "Rail")
        {
            var sideColor = (Application.Current.Resources["BiliSideBarBackgroundBrush"] as SolidColorBrush)?.Color is { } sc
                ? ToSk(sc)
                : (dark ? new SKColor(0x20, 0x20, 0x20, 255) : new SKColor(0xF3, 0xF3, 0xF3, 255));
            var gradH = Math.Max(240f, h);
            using var basePaint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(0, gradH),
                    [foundation, foundation, sideColor],
                    [0f, Math.Min(0.95f, 112f / gradH), 1f],
                    SKShaderTileMode.Clamp)
            };
            canvas.DrawRect(bounds, basePaint);

            DrawMirroredTile(pack, canvas, $"{prefix}/tail_bg", bounds, tileCrop, tileW, tileH,
                opacity: hsr ? (dark ? 0.36f : 0.14f) : (dark ? 0.14f : 0.12f), phaseX: 0f);

            if (hsr)
            {
                using var rimPaint = new SKPaint
                {
                    Shader = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0), new SKPoint(0, h),
                        [
                            new SKColor(0x84, 0xD5, 0xFF, dark ? (byte)185 : (byte)215),
                            new SKColor(0xE6, 0xC6, 0x7A, dark ? (byte)120 : (byte)150),
                            new SKColor(0xE6, 0xC6, 0x7A, 0)
                        ],
                        [0f, 0.48f, 1f],
                        SKShaderTileMode.Clamp)
                };
                canvas.DrawRect(new SKRect(Math.Max(0, w - 1), 0, w, h), rimPaint);
            }
            else
            {
                using var rimPaint = new SKPaint { Color = new SKColor(255, 211, 75, dark ? (byte)170 : (byte)210) };
                canvas.DrawRect(new SKRect(Math.Max(0, w - 1), 0, w, h), rimPaint);
            }
        }
        else
        {
            var layerCount = canvas.SaveLayer(bounds, null);
            try
            {
                using (var fillPaint = new SKPaint { Color = foundation })
                    canvas.DrawRect(bounds, fillPaint);

                DrawMirroredTile(pack, canvas, $"{prefix}/tail_bg", bounds, tileCrop, tileW, tileH,
                    opacity: hsr ? (dark ? 0.44f : 0.15f) : (dark ? 0.14f : 0.12f), phaseX: 96f);

                if (pack.Bitmaps.TryGetValue($"{prefix}/head_bg", out var art) && art.Width > 0 && art.Height > 0)
                {
                    var artW = hsr
                        ? h * (float)art.Width / Math.Max(1f, art.Height)
                        : h * (float)art.Width / Math.Max(1f, art.Height - 27f * (art.Height / 264f));
                    var srcRect = hsr
                        ? new SKRect(0, 0, art.Width, art.Height)
                        : new SKRect(0, art.Height * (27f / 264f), art.Width, art.Height);
                    var destRect = new SKRect(0, 0, artW, h);

                    var artAlpha = (byte)Math.Round((hsr ? (dark ? 0.42f : 0.24f) : (dark ? 0.16f : 0.22f)) * 255);
                    using var artLayerPaint = new SKPaint { Color = new SKColor(255, 255, 255, artAlpha) };
                    var artSave = canvas.SaveLayer(destRect, artLayerPaint);
                    try
                    {
                        using var imgPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawBitmap(art, srcRect, destRect, imgPaint);

                        using var wordMaskPaint = new SKPaint
                        {
                            BlendMode = SKBlendMode.DstIn,
                            Shader = SKShader.CreateLinearGradient(
                                new SKPoint(0, 0), new SKPoint(artW, 0),
                                [
                                    new SKColor(255, 255, 255, 0),
                                    new SKColor(255, 255, 255, 255),
                                    new SKColor(255, 255, 255, 255),
                                    new SKColor(255, 255, 255, 0)
                                ],
                                [0f, hsr ? 0.12f : 0.14f, hsr ? 0.68f : 0.65f, 1f],
                                SKShaderTileMode.Clamp)
                        };
                        canvas.DrawRect(destRect, wordMaskPaint);
                    }
                    finally
                    {
                        canvas.RestoreToCount(artSave);
                    }
                }

                using var fadeMaskPaint = new SKPaint
                {
                    BlendMode = SKBlendMode.DstIn,
                    Shader = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0), new SKPoint(w, 0),
                        [
                            new SKColor(255, 255, 255, 255),
                            new SKColor(255, 255, 255, 255),
                            new SKColor(255, 255, 255, 0)
                        ],
                        [0f, hsr ? 0.22f : 0.15f, 1f],
                        SKShaderTileMode.Clamp)
                };
                canvas.DrawRect(bounds, fadeMaskPaint);
            }
            finally
            {
                canvas.RestoreToCount(layerCount);
            }

            if (hsr)
            {
                using var rim = new SKPaint
                {
                    Shader = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0), new SKPoint(w, 0),
                        [
                            new SKColor(0x84, 0xD5, 0xFF, dark ? (byte)205 : (byte)220),
                            new SKColor(0xE6, 0xC6, 0x7A, dark ? (byte)165 : (byte)185),
                            new SKColor(0xE6, 0xC6, 0x7A, 0)
                        ],
                        [0f, 0.38f, 1f],
                        SKShaderTileMode.Clamp)
                };
                canvas.DrawRect(new SKRect(0, Math.Max(0, h - 1.5f), w, h), rim);
            }
            else
            {
                using var rim = new SKPaint
                {
                    Shader = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0), new SKPoint(w, 0),
                        [
                            new SKColor(255, 211, 75, 210),
                            new SKColor(255, 211, 75, 150),
                            new SKColor(255, 211, 75, 0)
                        ],
                        [0f, 0.4f, 1f],
                        SKShaderTileMode.Clamp)
                };
                canvas.DrawRect(new SKRect(0, Math.Max(0, h - 1.5f), w, h), rim);
            }
        }
    }

    private void DrawPhantomBlade(SkinPack pack, SKCanvas canvas, float w, float h, bool dark)
    {
        var bounds = new SKRect(0, 0, w, h);
        var rail = Kind == "Rail";

        if (Kind == "Content")
        {
            DrawMirroredTile(pack, canvas, "PhantomBladeZero/paper", bounds,
                new SKRect(0.06f, 0.06f, 0.94f, 0.94f), 760f, 610f, dark ? 0.23f : 0.60f, 0f);
            if (pack.Bitmaps.TryGetValue("PhantomBladeZero/brush", out var brushImg))
            {
                using var bp = new SKPaint { Color = new SKColor(255, 255, 255, (byte)Math.Round((dark ? 0.46f : 0.18f) * 255)), IsAntialias = true };
                canvas.DrawBitmap(brushImg, new SKRect(0, Math.Max(0, h - 170), w, h), bp);
            }
            return;
        }

        using (var basePaint = new SKPaint { Color = dark ? new SKColor(26, 29, 28, 255) : new SKColor(230, 225, 212, 255) })
            canvas.DrawRect(bounds, basePaint);

        DrawMirroredTile(pack, canvas, "PhantomBladeZero/weave", bounds,
            new SKRect(0.06f, 0.20f, 0.94f, 0.80f), 310f, 78f, dark ? 0.92f : 0.22f, 0f);

        DrawMirroredTile(pack, canvas, "PhantomBladeZero/foil", bounds,
            new SKRect(0.03f, 0.08f, 0.97f, 0.92f), 350f, 56f, dark ? (rail ? 0.13f : 0.07f) : (rail ? 0.12f : 0.07f), 0f);

        var divColor = dark ? new SKColor(220, 219, 209, 210) : new SKColor(96, 77, 48, 180);
        if (pack.Bitmaps.TryGetValue("PhantomBladeZero/divider", out var divBmp) && divBmp.Width > 0 && divBmp.Height > 0)
        {
            var save = canvas.Save();
            try
            {
                var length = rail ? h : w;
                if (rail)
                {
                    canvas.Translate(w, 0);
                    canvas.RotateDegrees(90);
                }
                var y = rail ? 0f : h - 3f;
                var strip = new SKRect(0, y, length, y + 3f);
                var layer = canvas.SaveLayer(strip, null);
                try
                {
                    using var cp = new SKPaint { Color = divColor };
                    canvas.DrawRect(strip, cp);
                    var srcRect = new SKRect(0, 0.30f * divBmp.Height, divBmp.Width, 0.70f * divBmp.Height);
                    using var maskPaint = new SKPaint { BlendMode = SKBlendMode.DstIn, IsAntialias = true };
                    canvas.DrawBitmap(divBmp, srcRect, strip, maskPaint);
                }
                finally
                {
                    canvas.RestoreToCount(layer);
                }
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }
        else
        {
            using var dp = new SKPaint { Color = divColor };
            canvas.DrawRect(rail ? new SKRect(Math.Max(0, w - 2), 0, w, h) : new SKRect(0, Math.Max(0, h - 2), w, h), dp);
        }
    }

    private static void DrawMirroredTile(
        SkinPack pack,
        SKCanvas canvas,
        string bitmapKey,
        SKRect bounds,
        SKRect srcCropNorm,
        float tileW,
        float tileH,
        float opacity,
        float phaseX)
    {
        var subset = pack.GetOrExtractSubset(bitmapKey, srcCropNorm);
        if (subset == null || subset.Width <= 0 || subset.Height <= 0) return;

        var scaleX = tileW / Math.Max(1f, subset.Width);
        var scaleY = tileH / Math.Max(1f, subset.Height);
        var matrix = SKMatrix.CreateScaleTranslation(scaleX, scaleY, -phaseX, 0f);
        using var shader = SKShader.CreateBitmap(subset, SKShaderTileMode.Mirror, SKShaderTileMode.Mirror, matrix);
        using var paint = new SKPaint
        {
            Shader = shader,
            Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255)),
            IsAntialias = true
        };
        canvas.DrawRect(bounds, paint);
    }
}
