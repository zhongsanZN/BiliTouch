using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BiliTouch.Helpers;
using BiliTouch.Playback;
using BiliTouch.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using System.Numerics;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.UI;
using WinRT;

namespace BiliTouch.WinUI.Playback;

/// <summary>
/// 同 SwapChain 零拷贝 Win2D（Direct2D + DirectWrite）硬件弹幕与字幕合成器：
/// 直接绑定到 MpvSwapChainEngine 的同一个 ID3D11Device，在每帧视频纹理拷贝至 backbuffer 之后、
/// Present() 之前直接把弹幕与 CC/AI 字幕绘制到同一张 DXGI backbuffer 上。
///
/// 彻底根治 WinUI 3 双 SwapChainPanel 叠层导致的透明通道丢失 / Z-Order 覆盖 / 弹幕不可见问题，
/// 且支持在 24fps 动画或暂停状态下继续以最高 120Hz 独立刷新流畅弹幕。
/// </summary>
public sealed class D3D11DanmakuCompositor : IDisposable
{
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);

    private readonly object _sync = new();
    private readonly DanmakuEngine _engine = new();
    private readonly List<ActiveDanmakuItem> _frameSnapshot = new(256);
    private static readonly ConcurrentDictionary<string, string> ResolvedFontCache = new(StringComparer.Ordinal);
    private static readonly float[] SrgbByteToLinearFloat = BuildSrgbToLinearFloat();
    private static readonly byte[] SrgbToLinearLut = BuildSrgbToLinearLut();

    private static float[] BuildSrgbToLinearFloat()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var s = i / 255.0;
            lut[i] = (float)(s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4));
        }
        return lut;
    }

    private static byte[] BuildSrgbToLinearLut()
    {
        var lut = new byte[256];
        for (var i = 0; i < 256; i++)
            lut[i] = (byte)Math.Clamp((int)Math.Round(SrgbByteToLinearFloat[i] * 255.0), 0, 255);
        return lut;
    }

    private static byte Linear203ToPqByte(double linearRef)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;
        var y = Math.Clamp(linearRef * (203.0 / 10000.0), 0.0, 1.0);
        var ym1 = Math.Pow(y, m1);
        var pq = Math.Pow((c1 + c2 * ym1) / (1.0 + c3 * ym1), m2);
        return (byte)Math.Clamp((int)Math.Round(pq * 255.0), 0, 255);
    }

    private static Color ToSurfaceColor(Format fmt, byte a, byte r, byte g, byte b)
    {
        if (fmt == Format.R10G10B10A2_UNorm)
        {
            // Rec.709 sRGB -> Rec.709 linear -> BT.2020 linear -> ST.2084 PQ (203 nits SDR 参考白，不刺眼、色准 100%)
            var lr = SrgbByteToLinearFloat[r];
            var lg = SrgbByteToLinearFloat[g];
            var lb = SrgbByteToLinearFloat[b];
            var r2020 = 0.6274040 * lr + 0.3292820 * lg + 0.0433136 * lb;
            var g2020 = 0.0690970 * lr + 0.9195400 * lg + 0.0113612 * lb;
            var b2020 = 0.0163916 * lr + 0.0880132 * lg + 0.8955950 * lb;
            return Color.FromArgb(a, Linear203ToPqByte(r2020), Linear203ToPqByte(g2020), Linear203ToPqByte(b2020));
        }
        if (fmt == Format.R16G16B16A16_Float)
            return Color.FromArgb(a, SrgbToLinearLut[r], SrgbToLinearLut[g], SrgbToLinearLut[b]);
        return Color.FromArgb(a, r, g, b);
    }

    private readonly record struct DanmakuSpriteKey(
        string Text,
        uint ColorRgb,
        int FontSizeQuarterPx,
        bool ShowOutline,
        bool IsSelf,
        bool IsHdrScRgb,
        string FontId,
        int DpiRounded);

    private sealed class CachedDanmakuSprite(
        CanvasRenderTarget target,
        float dipWidth,
        float dipHeight,
        float padX,
        float padY,
        long lastUsedFrame)
    {
        public CanvasRenderTarget Target { get; } = target;
        public float DipWidth { get; } = dipWidth;
        public float DipHeight { get; } = dipHeight;
        public float PadX { get; } = padX;
        public float PadY { get; } = padY;
        public long LastUsedFrame { get; set; } = lastUsedFrame;
    }

    private const int MaxCachedSprites = 384;

    private readonly Dictionary<DanmakuSpriteKey, CachedDanmakuSprite> _spriteCache = new(128);
    private readonly List<DanmakuSpriteKey> _evictScratch = new(64);
    private readonly Dictionary<ulong, CanvasSolidColorBrush> _brushCache = new(32);

    private CanvasDevice? _canvasDevice;
    private IDirect3DDevice? _winrtDevice;
    private IntPtr _cachedSurfaceTexPtr;
    private float _cachedSurfaceDpi;
    private IDXGISurface? _cachedDxgiSurface;
    private IDirect3DSurface? _cachedWinrtSurface;
    private CanvasRenderTarget? _cachedRenderTarget;
    private readonly Dictionary<int, CanvasTextFormat> _textFormats = new(8);
    private CanvasTextFormat? _subtitleFormat;
    private CanvasTextLayout? _cachedSubtitleLayout;
    private string _cachedSubtitleText = "";
    private float _cachedSubtitleMaxW;
    private float _cachedSubtitleMaxH;
    private float _cachedSubtitleSize;
    private string _cachedFontId = "";

    private double _mediaTimeBase;
    private long _mediaStampTicks;
    private long _lastStepTicks;
    private double _playbackRate = 1.0;
    private bool _isPlaying;
    private string _subtitleText = "";
    private float _lastViewportW = 1280f;
    private float _lastViewportH = 720f;

    private long _drawFrames;
    private long _fpsWindowStart = Stopwatch.GetTimestamp();
    private int _fpsWindowFrames;
    private double _lastMeasuredFps;
    private double _lastDrawMs;
    private Action? _wakeRender;
    private bool _disposed;

    public DanmakuEngine Engine => _engine;
    public double MeasuredFps => _lastMeasuredFps;
    public double LastDrawMs => _lastDrawMs;
    public long TotalDrawFrames => Interlocked.Read(ref _drawFrames);
    public int ActiveCount { get { lock (_sync) return _engine.ActiveCount; } }
    public int TotalLoaded { get { lock (_sync) return _engine.TotalLoaded; } }

    public void AttachDevice(ID3D11Device d3dDevice, Action wakeRender)
    {
        _wakeRender = wakeRender;
        using var dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
        var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectablePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
        }
        finally
        {
            if (inspectablePtr != IntPtr.Zero) Marshal.Release(inspectablePtr);
        }

        _canvasDevice = CanvasDevice.CreateFromDirect3D11Device(_winrtDevice);
        _lastStepTicks = Stopwatch.GetTimestamp();
    }

    public void ApplySettings(SettingsStore settings)
    {
        lock (_sync)
        {
            _engine.ApplySettings(settings);
        }
        _wakeRender?.Invoke();
    }

    public void LoadTimeline(IEnumerable<RawDanmaku> items)
    {
        lock (_sync)
        {
            _engine.LoadTimeline(items, CurrentMediaTimeLocked());
        }
        _wakeRender?.Invoke();
    }

    public void SyncClock(double mediaTimeSeconds, double rate, bool isPlaying)
    {
        bool wake;
        lock (_sync)
        {
            var wasPlaying = _isPlaying;
            _mediaTimeBase = DanmakuMotion.Calibrate(CurrentMediaTimeLocked(), mediaTimeSeconds);
            _mediaStampTicks = Stopwatch.GetTimestamp();
            _playbackRate = rate > 0 ? rate : 1.0;
            _isPlaying = isPlaying;
            // 仅在状态切入播放时唤醒渲染线程；稳态播放由高精帧时钟与 mpv 新帧信号驱动，避免高频 time-pos 事件风暴打满 DXGI 呈现队列导致掉帧
            wake = isPlaying && !wasPlaying;
        }
        if (wake) _wakeRender?.Invoke();
    }

    public void ResetClock(double mediaTimeSeconds)
    {
        lock (_sync)
        {
            _mediaTimeBase = Math.Max(0, mediaTimeSeconds);
            _mediaStampTicks = Stopwatch.GetTimestamp();
            _engine.ResetPlayback(_mediaTimeBase);
        }
        _wakeRender?.Invoke();
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _engine.ClearAll();
            _subtitleText = "";
        }
        _wakeRender?.Invoke();
    }

    public void SetEnabled(bool enabled)
    {
        lock (_sync) _engine.Enabled = enabled;
        _wakeRender?.Invoke();
    }

    public void SetSubtitleText(string? text)
    {
        var next = text?.Trim() ?? "";
        lock (_sync)
        {
            if (_subtitleText == next) return;
            _subtitleText = next;
        }
        _wakeRender?.Invoke();
    }

    public void EmitComment(string text, uint colorRgb = 0xFFFFFF, int mode = 1, bool isSelf = false)
    {
        lock (_sync)
        {
            _engine.EmitImmediate(text, colorRgb, mode, _lastViewportW, _lastViewportH, isSelf);
        }
        _wakeRender?.Invoke();
    }

    public void EmitBurstTest(int count = 120)
    {
        var samples = new[]
        {
            "前方高能预警！！",
            "WinUI 3 + Win2D 120Hz 弹幕直绘",
            "libmpv D3D11 零拷贝太丝滑了",
            "23333333333333",
            "画质拉满，丝毫不掉帧！",
            "Surface 平板触控模式起飞",
            "好活当赏 三连已投！",
            "DirectWrite 硬件字形描边清晰度绝了"
        };
        uint[] palette = [0xFFFFFF, 0xFFFFFF, 0xFB7299, 0xFB7299, 0x00AEEC, 0xFFE066, 0x7CFFCB];

        lock (_sync)
        {
            for (var i = 0; i < count; i++)
            {
                var mode = i % 15 == 0 ? 5 : (i % 19 == 0 ? 4 : 1);
                _engine.EmitImmediate(samples[i % samples.Length], palette[i % palette.Length], mode, _lastViewportW, _lastViewportH);
            }
        }
        _wakeRender?.Invoke();
    }

    public bool NeedsContinuousTick()
    {
        lock (_sync)
        {
            // 仅当屏幕上实际存在需要位移/淡出的活跃弹幕时才以高精帧时钟高频推进；暂停态冻结时间轴弹幕不空转耗电
            return _engine.HasMovingItems(_isPlaying);
        }
    }

    public bool HasAnyOverlayContent()
    {
        lock (_sync)
        {
            return (_engine.Enabled && (_engine.ActiveCount > 0 || (_isPlaying && _engine.TotalLoaded > 0)))
                || !string.IsNullOrEmpty(_subtitleText);
        }
    }

    /// <summary>
    /// 在 SwapChain ResizeBuffers 或引擎销毁前释放缓存的离屏合成 RenderTarget 并收缩 D2D 显存池，
    /// 彻底避免每帧 COM 句柄高频释放竞态导致的 SharpGen ComObject.DisposeCore 0xc0000005 闪退。
    /// </summary>
    public void ReleaseCachedSurface()
    {
        _cachedSurfaceTexPtr = IntPtr.Zero;
        _cachedSurfaceDpi = 0f;
        ClearRenderCaches();
        try { _cachedSubtitleLayout?.Dispose(); } catch { }
        _cachedSubtitleLayout = null;
        _cachedSubtitleText = "";
        try { _cachedRenderTarget?.Dispose(); } catch { }
        _cachedRenderTarget = null;
        try { _cachedWinrtSurface?.Dispose(); } catch { }
        _cachedWinrtSurface = null;
        try { _cachedDxgiSurface?.Dispose(); } catch { }
        _cachedDxgiSurface = null;
        try { _canvasDevice?.Trim(); } catch { }
    }

    private void ClearRenderCaches()
    {
        foreach (var sp in _spriteCache.Values)
            try { sp.Target.Dispose(); } catch { }
        _spriteCache.Clear();
        foreach (var br in _brushCache.Values)
            try { br.Dispose(); } catch { }
        _brushCache.Clear();
    }

    private CanvasSolidColorBrush GetCachedBrush(Format surfaceFmt, bool isHdrScRgb, byte a, byte r, byte g, byte b)
    {
        const float ScRgbSdrWhite = 2.5375f;
        var key = (isHdrScRgb ? (1UL << 32) : ((ulong)(uint)surfaceFmt << 33))
            | ((ulong)a << 24) | ((ulong)r << 16) | ((ulong)g << 8) | b;
        if (_brushCache.TryGetValue(key, out var existing))
            return existing;

        if (_brushCache.Count >= 128)
        {
            foreach (var br in _brushCache.Values)
                try { br.Dispose(); } catch { }
            _brushCache.Clear();
        }

        CanvasSolidColorBrush created;
        if (isHdrScRgb)
        {
            created = CanvasSolidColorBrush.CreateHdr(_canvasDevice!, new Vector4(
                SrgbByteToLinearFloat[r] * ScRgbSdrWhite,
                SrgbByteToLinearFloat[g] * ScRgbSdrWhite,
                SrgbByteToLinearFloat[b] * ScRgbSdrWhite,
                a / 255f));
        }
        else
        {
            created = new CanvasSolidColorBrush(_canvasDevice!, ToSurfaceColor(surfaceFmt, a, r, g, b));
        }
        _brushCache[key] = created;
        return created;
    }

    private CachedDanmakuSprite? GetOrCreateDanmakuSprite(
        in ActiveDanmakuItem item,
        Format surfaceFmt,
        bool isHdrScRgb,
        bool showOutline,
        float dpi,
        long frameSeq)
    {
        if (_canvasDevice == null || string.IsNullOrEmpty(item.Text)) return null;
        var fontSizeQuarter = Math.Clamp((int)MathF.Round(item.FontSize * 4f), 32, 256);
        var fmt = GetDanmakuTextFormat(fontSizeQuarter);
        if (fmt == null) return null;
        var key = new DanmakuSpriteKey(
            item.Text,
            item.ColorRgb & 0xFFFFFFu,
            fontSizeQuarter,
            showOutline,
            item.IsSelf,
            isHdrScRgb,
            _cachedFontId,
            (int)MathF.Round(dpi));

        if (_spriteCache.TryGetValue(key, out var cached))
        {
            cached.LastUsedFrame = frameSeq;
            return cached;
        }

        // 单条弹幕整个生命周期（约 500~1000 帧）仅做一次 DirectWrite 排版与 4 向描边光栅化，后续每帧仅 1 次 GPU 纹理贴图
        using var layout = new CanvasTextLayout(_canvasDevice, item.Text, fmt, 4096f, 256f);
        var bounds = layout.LayoutBounds;
        var padX = item.IsSelf ? 8f : 3f;
        var padY = item.IsSelf ? 4f : 3f;
        var textW = (float)Math.Max(bounds.Width, 1.0);
        var textH = (float)Math.Max(bounds.Height, item.FontSize * 1.35f);
        var dipW = Math.Clamp(MathF.Ceiling(textW + padX * 2f), 8f, 2048f);
        var dipH = Math.Clamp(MathF.Ceiling(textH + padY * 2f), 8f, 256f);
        var drawX = padX - (float)bounds.X;
        var drawY = padY - (float)bounds.Y;

        var pixelFmt = isHdrScRgb ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        var spriteRt = new CanvasRenderTarget(_canvasDevice, dipW, dipH, dpi, pixelFmt, CanvasAlphaMode.Premultiplied);
        try
        {
            using var sds = spriteRt.CreateDrawingSession();
            sds.Clear(Color.FromArgb(0, 0, 0, 0));

            if (showOutline)
            {
                var outlineBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 217, 0, 0, 0);
                sds.DrawTextLayout(layout, drawX - 1.3f, drawY, outlineBrush);
                sds.DrawTextLayout(layout, drawX + 1.3f, drawY, outlineBrush);
                sds.DrawTextLayout(layout, drawX, drawY - 1.3f, outlineBrush);
                sds.DrawTextLayout(layout, drawX, drawY + 1.3f, outlineBrush);
            }
            else
            {
                var shadowBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 184, 0, 0, 0);
                sds.DrawTextLayout(layout, drawX + 1.2f, drawY + 1.2f, shadowBrush);
            }

            var r = (byte)((item.ColorRgb >> 16) & 0xFF);
            var g = (byte)((item.ColorRgb >> 8) & 0xFF);
            var b = (byte)(item.ColorRgb & 0xFF);
            var fillBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 255, r, g, b);
            sds.DrawTextLayout(layout, drawX, drawY, fillBrush);

            if (item.IsSelf)
            {
                var selfBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 255, 0xFB, 0x72, 0x99);
                sds.DrawRoundedRectangle(new Rect(1.5, 1.5, dipW - 3.0, dipH - 3.0), 6, 6, selfBrush, 1.5f);
            }
        }
        catch
        {
            spriteRt.Dispose();
            throw;
        }

        var entry = new CachedDanmakuSprite(spriteRt, dipW, dipH, padX, padY, frameSeq);
        _spriteCache[key] = entry;
        return entry;
    }

    private void PruneSpriteCacheIfNeeded(long frameSeq)
    {
        if (_spriteCache.Count <= MaxCachedSprites && (frameSeq & 63) != 0) return;

        _evictScratch.Clear();
        foreach (var kv in _spriteCache)
        {
            if (frameSeq - kv.Value.LastUsedFrame > 120)
                _evictScratch.Add(kv.Key);
        }
        for (var i = 0; i < _evictScratch.Count; i++)
        {
            var k = _evictScratch[i];
            if (_spriteCache.Remove(k, out var sp))
                try { sp.Target.Dispose(); } catch { }
        }

        // 若瞬时高能弹幕仍超过上限，再按最早访问淘汰多余条目
        if (_spriteCache.Count > MaxCachedSprites)
        {
            var excess = _spriteCache.Count - (MaxCachedSprites * 3 / 4);
            _evictScratch.Clear();
            foreach (var kv in _spriteCache)
                _evictScratch.Add(kv.Key);
            _evictScratch.Sort((a, b) => _spriteCache[a].LastUsedFrame.CompareTo(_spriteCache[b].LastUsedFrame));
            for (var i = 0; i < excess && i < _evictScratch.Count; i++)
            {
                var k = _evictScratch[i];
                if (_spriteCache.Remove(k, out var sp))
                    try { sp.Target.Dispose(); } catch { }
            }
        }
    }

    private CanvasRenderTarget? EnsureRenderTargetForTexture(ID3D11Texture2D targetTex, float dpi)
    {
        if (_disposed || _canvasDevice == null) return null;
        var ptr = targetTex.NativePointer;
        if (ptr == IntPtr.Zero) return null;

        if (_cachedRenderTarget != null && _cachedSurfaceTexPtr == ptr && MathF.Abs(_cachedSurfaceDpi - dpi) < 0.25f)
            return _cachedRenderTarget;

        ReleaseCachedSurface();

        _cachedDxgiSurface = targetTex.QueryInterface<IDXGISurface>();
        var hr = CreateDirect3D11SurfaceFromDXGISurface(_cachedDxgiSurface.NativePointer, out var surfacePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            _cachedWinrtSurface = MarshalInterface<IDirect3DSurface>.FromAbi(surfacePtr);
        }
        finally
        {
            if (surfacePtr != IntPtr.Zero) Marshal.Release(surfacePtr);
        }

        _cachedRenderTarget = CanvasRenderTarget.CreateFromDirect3D11Surface(_canvasDevice, _cachedWinrtSurface, dpi);
        _cachedSurfaceTexPtr = ptr;
        _cachedSurfaceDpi = dpi;
        return _cachedRenderTarget;
    }

    /// <summary>
    /// 在渲染线程中推进弹幕并把当前帧活跃弹幕快照到复用缓冲（全程持锁拷贝，绝不出锁访问 DanmakuEngine 内部可变列表）。
    /// 返回 true 表示本帧有可见弹幕或字幕需要合成；false 表示空画面，调用方可跳过双倍离屏 CopyResource。
    /// </summary>
    public bool StepFrameSnapshot(float dipWidth, float dipHeight, out bool showOutline, out float fontSize, out string subtitle)
    {
        showOutline = true;
        fontSize = 20f;
        subtitle = "";
        _frameSnapshot.Clear();
        if (_disposed || _canvasDevice == null || dipWidth < 64 || dipHeight < 64) return false;

        var startTs = Stopwatch.GetTimestamp();
        var prevTs = _lastStepTicks == 0 ? startTs : _lastStepTicks;
        _lastStepTicks = startTs;
        var wallDelta = Math.Clamp((startTs - prevTs) / (double)Stopwatch.Frequency, 0.001, 0.1);

        lock (_sync)
        {
            _lastViewportW = dipWidth;
            _lastViewportH = dipHeight;
            var mediaTime = CurrentMediaTimeLocked();
            if (_engine.Enabled)
            {
                var items = _engine.Step(mediaTime, wallDelta, dipWidth, dipHeight, _isPlaying);
                for (var i = 0; i < items.Count; i++)
                    _frameSnapshot.Add(items[i]);
            }
            showOutline = _engine.ShowOutline;
            fontSize = _engine.BaseFontSize;
            subtitle = _subtitleText;
        }

        return _frameSnapshot.Count > 0 || !string.IsNullOrEmpty(subtitle);
    }

    /// <summary>
    /// 在渲染线程中把已快照的当前帧弹幕和字幕直接合成到离屏 D3D11 合成纹理（零 per-frame COM 分配、不直接碰 SwapChain backbuffer）。
    /// 调用方必须持有 D3D11 ImmediateContext 独占锁。
    /// </summary>
    public void DrawSnapshotOntoBackBuffer(ID3D11Texture2D targetTex, float dipWidth, float dipHeight, float dpi, bool showOutline, float fontSize, string subtitle)
    {
        if (_disposed || _canvasDevice == null || dipWidth < 64 || dipHeight < 64) return;
        if (_frameSnapshot.Count == 0 && string.IsNullOrEmpty(subtitle)) return;

        var startTs = Stopwatch.GetTimestamp();

        var subScale = Math.Clamp(CoreSvc.Settings.SubtitleFontScalePercent, 75, 200) / 100f;
        EnsureTextFormats(Math.Clamp(dipHeight * 0.036f * subScale, 12f, 60f));

        var rt = EnsureRenderTargetForTexture(targetTex, dpi);
        if (rt == null) return;
        var surfaceFmt = targetTex.Description.Format;
        var isHdrScRgb = surfaceFmt == Format.R16G16B16A16_Float;
        var frameSeq = Interlocked.Read(ref _drawFrames) + 1;

        using (var ds = rt.CreateDrawingSession())
        {
            for (var i = 0; i < _frameSnapshot.Count; i++)
            {
                var item = _frameSnapshot[i];
                if (item.CurrentOpacity <= 0.01f) continue;

                var x = item.CurrentX;
                var y = item.Y;
                if (x > dipWidth + 8 || x + item.MeasuredWidth < -32) continue;

                var sprite = GetOrCreateDanmakuSprite(in item, surfaceFmt, isHdrScRgb, showOutline, dpi, frameSeq);
                if (sprite == null) continue;
                var dstRect = new Rect(x - sprite.PadX, y - sprite.PadY, sprite.DipWidth, sprite.DipHeight);
                ds.DrawImage(sprite.Target, dstRect, sprite.Target.Bounds, Math.Clamp(item.CurrentOpacity, 0f, 1f), CanvasImageInterpolation.Linear);
            }

            if (!string.IsNullOrEmpty(subtitle) && _subtitleFormat != null)
            {
                var maxW = dipWidth * 0.86f;
                var maxH = dipHeight * 0.25f;
                if (_cachedSubtitleLayout == null
                    || !string.Equals(_cachedSubtitleText, subtitle, StringComparison.Ordinal)
                    || MathF.Abs(_cachedSubtitleMaxW - maxW) > 1f
                    || MathF.Abs(_cachedSubtitleMaxH - maxH) > 1f)
                {
                    try { _cachedSubtitleLayout?.Dispose(); } catch { }
                    _cachedSubtitleLayout = new CanvasTextLayout(_canvasDevice, subtitle, _subtitleFormat, maxW, maxH);
                    _cachedSubtitleText = subtitle;
                    _cachedSubtitleMaxW = maxW;
                    _cachedSubtitleMaxH = maxH;
                }

                var layout = _cachedSubtitleLayout;
                var bounds = layout.LayoutBounds;
                var padX = 14f;
                var padY = 6f;
                var boxW = (float)bounds.Width + padX * 2;
                var boxH = (float)bounds.Height + padY * 2;
                var boxX = (dipWidth - boxW) * 0.5f;
                var boxY = dipHeight - boxH - Math.Max(46f, dipHeight * 0.07f);

                ds.FillRoundedRectangle(new Rect(boxX, boxY, boxW, boxH), 8, 8, Color.FromArgb(172, 0, 0, 0));
                var subBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 255, 255, 255, 255);
                ds.DrawTextLayout(layout, boxX + padX - (float)bounds.X, boxY + padY - (float)bounds.Y, subBrush);
            }
        }

        PruneSpriteCacheIfNeeded(frameSeq);

        var endTs = Stopwatch.GetTimestamp();
        _lastDrawMs = (endTs - startTs) * 1000.0 / Stopwatch.Frequency;
        Interlocked.Increment(ref _drawFrames);

        _fpsWindowFrames++;
        var elapsedWindow = (endTs - _fpsWindowStart) / (double)Stopwatch.Frequency;
        if (elapsedWindow >= 0.4)
        {
            _lastMeasuredFps = _fpsWindowFrames / elapsedWindow;
            _fpsWindowFrames = 0;
            _fpsWindowStart = endTs;
        }
    }

    public void DrawOntoBackBuffer(ID3D11Texture2D targetTex, float dipWidth, float dipHeight, float dpi)
    {
        if (StepFrameSnapshot(dipWidth, dipHeight, out var showOutline, out var fontSize, out var subtitle))
            DrawSnapshotOntoBackBuffer(targetTex, dipWidth, dipHeight, dpi, showOutline, fontSize, subtitle);
    }

    private static string ResolveCanvasFontFamily(string fontId)
    {
        return ResolvedFontCache.GetOrAdd(fontId ?? "System", static id =>
        {
            var baseDir = AppContext.BaseDirectory;
            switch (id)
            {
                case "JingNan":
                case "BoBoHei":
                {
                    var p = Path.Combine(baseDir, "Assets", "Fonts", "JingNanBoBoHei-Bold.ttf");
                    return File.Exists(p) ? $"{p}#荆南波波黑" : "Microsoft YaHei UI";
                }
                case "HarmonyOS":
                {
                    var p = Path.Combine(baseDir, "Assets", "Fonts", "HarmonyOS_Sans_SC_Regular.ttf");
                    return File.Exists(p) ? $"{p}#HarmonyOS Sans SC" : "Microsoft YaHei UI";
                }
                default:
                    return "Microsoft YaHei UI";
            }
        });
    }

    private CanvasTextFormat? GetDanmakuTextFormat(int fontSizeQuarter)
    {
        if (_textFormats.TryGetValue(fontSizeQuarter, out var existing))
            return existing;
        var fontFamily = ResolveCanvasFontFamily(_cachedFontId);
        if (_textFormats.Count >= 16)
        {
            foreach (var f in _textFormats.Values)
                try { f.Dispose(); } catch { }
            _textFormats.Clear();
        }
        var created = new CanvasTextFormat
        {
            FontFamily = fontFamily,
            FontSize = fontSizeQuarter * 0.25f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        _textFormats[fontSizeQuarter] = created;
        return created;
    }

    private void EnsureTextFormats(float subtitleSize)
    {
        var fontId = CoreSvc.Settings.FontId ?? "System";
        var fontChanged = !string.Equals(_cachedFontId, fontId, StringComparison.Ordinal);
        if (fontChanged)
        {
            _cachedFontId = fontId;
            foreach (var f in _textFormats.Values)
                try { f.Dispose(); } catch { }
            _textFormats.Clear();
        }
        var fontFamily = ResolveCanvasFontFamily(fontId);

        if (_subtitleFormat == null || fontChanged || MathF.Abs(_cachedSubtitleSize - subtitleSize) >= 0.5f)
        {
            try { _cachedSubtitleLayout?.Dispose(); } catch { }
            _cachedSubtitleLayout = null;
            _cachedSubtitleText = "";
            _subtitleFormat?.Dispose();
            _cachedSubtitleSize = subtitleSize;
            _subtitleFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = subtitleSize,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                WordWrapping = CanvasWordWrapping.Wrap
            };
        }
    }

    private double CurrentMediaTimeLocked()
    {
        if (!_isPlaying || _mediaStampTicks == 0) return _mediaTimeBase;
        var wallSec = (Stopwatch.GetTimestamp() - _mediaStampTicks) / (double)Stopwatch.Frequency;
        return DanmakuMotion.Extrapolate(_mediaTimeBase, wallSec, _playbackRate);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseCachedSurface();
        foreach (var f in _textFormats.Values)
            try { f.Dispose(); } catch { }
        _textFormats.Clear();
        _subtitleFormat?.Dispose();
        _subtitleFormat = null;
        _canvasDevice?.Dispose();
        _canvasDevice = null;
        _winrtDevice?.Dispose();
        _winrtDevice = null;
    }
}
