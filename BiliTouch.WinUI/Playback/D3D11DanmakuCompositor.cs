using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
using Windows.Graphics.Imaging;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Storage.Streams;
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

    private static readonly HttpClient EmoteHttpClient = CreateEmoteHttpClient();
    private static readonly ConcurrentDictionary<string, byte[]> EmoteBytesCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> EmoteFailedUntil = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> EmoteInFlight = new(StringComparer.Ordinal);
    private const int MaxEmoteBytesEntries = 256;
    private const int MaxEmoteBitmaps = 192;
    private const int MaxEmoteFileBytes = 2 * 1024 * 1024;

    private static HttpClient CreateEmoteHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = BiliTouch.Helpers.NetworkSocketHelper.ConnectAsync
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://live.bilibili.com/");
        return client;
    }

    private readonly record struct DanmakuSpriteKey(
        string Text,
        uint ColorRgb,
        int FontSizeQuarterPx,
        bool ShowOutline,
        bool IsSelf,
        bool IsHdrScRgb,
        string FontId,
        int DpiRounded,
        string EmoteSignature);

    private sealed class CachedDanmakuSprite(
        CanvasRenderTarget target,
        float dipWidth,
        float dipHeight,
        float padX,
        float padY,
        long lastUsedFrame,
        bool hasPendingImages = false)
    {
        public CanvasRenderTarget Target { get; } = target;
        public Rect SourceRect { get; } = target.Bounds;
        public float DipWidth { get; } = dipWidth;
        public float DipHeight { get; } = dipHeight;
        public float PadX { get; } = padX;
        public float PadY { get; } = padY;
        public long LastUsedFrame { get; set; } = lastUsedFrame;
        public bool HasPendingImages { get; } = hasPendingImages;
        public int Revision { get; set; }
    }

    private const int MaxCachedSprites = 384;

    private readonly Dictionary<DanmakuSpriteKey, CachedDanmakuSprite> _spriteCache = new(128);
    private readonly Dictionary<string, CanvasBitmap?> _emoteBitmapCache = new(64, StringComparer.Ordinal);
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
    private volatile bool _disposed;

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
        InvalidateOverlay();
    }

    public void LoadTimeline(IEnumerable<RawDanmaku> items)
    {
        lock (_sync)
        {
            _engine.LoadTimeline(items, CurrentMediaTimeLocked());
        }
        InvalidateOverlay();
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
        if (wake) InvalidateOverlay();
    }

    public void ResetClock(double mediaTimeSeconds)
    {
        lock (_sync)
        {
            _mediaTimeBase = Math.Max(0, mediaTimeSeconds);
            _mediaStampTicks = Stopwatch.GetTimestamp();
            _engine.ResetPlayback(_mediaTimeBase);
        }
        InvalidateOverlay();
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _engine.ClearAll();
            _subtitleText = "";
        }
        InvalidateOverlay();
    }

    public void SetEnabled(bool enabled)
    {
        lock (_sync) _engine.Enabled = enabled;
        InvalidateOverlay();
    }

    public void SetSubtitleText(string? text)
    {
        var next = text?.Trim() ?? "";
        lock (_sync)
        {
            if (_subtitleText == next) return;
            _subtitleText = next;
        }
        InvalidateOverlay();
    }

    public void EmitComment(
        string text,
        uint colorRgb = 0xFFFFFF,
        int mode = 1,
        bool isSelf = false,
        DanmakuEmoteInfo? sticker = null,
        IReadOnlyDictionary<string, DanmakuEmoteInfo>? emotes = null)
    {
        if (sticker != null && !string.IsNullOrWhiteSpace(sticker.Url))
            PrefetchEmoteUrl(sticker.Url);
        if (emotes is { Count: > 0 })
        {
            foreach (var kv in emotes)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value.Url))
                    PrefetchEmoteUrl(kv.Value.Url);
            }
        }
        lock (_sync)
        {
            _engine.EmitImmediate(text, colorRgb, mode, _lastViewportW, _lastViewportH, isSelf, sticker, emotes);
        }
        InvalidateOverlay();
    }

    private void PrefetchEmoteUrl(string rawUrl)
    {
        var url = rawUrl.Trim();
        if (url.Length == 0) return;
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[7..];
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;

        if (EmoteBytesCache.ContainsKey(url)) return;
        if (EmoteFailedUntil.TryGetValue(url, out var until) && Environment.TickCount64 < until) return;
        if (!EmoteInFlight.TryAdd(url, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var resp = await EmoteHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    EmoteFailedUntil[url] = Environment.TickCount64 + 30_000;
                    return;
                }
                if (resp.Content.Headers.ContentLength is > MaxEmoteFileBytes)
                {
                    EmoteFailedUntil[url] = Environment.TickCount64 + 120_000;
                    return;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > MaxEmoteFileBytes)
                {
                    EmoteFailedUntil[url] = Environment.TickCount64 + 60_000;
                    return;
                }
                if (EmoteBytesCache.Count >= MaxEmoteBytesEntries)
                {
                    var toDrop = MaxEmoteBytesEntries / 4;
                    foreach (var k in EmoteBytesCache.Keys)
                    {
                        if (toDrop-- <= 0) break;
                        EmoteBytesCache.TryRemove(k, out _);
                    }
                }
                EmoteBytesCache[url] = bytes;
                EmoteFailedUntil.TryRemove(url, out _);
                if (!_disposed) InvalidateOverlay();
            }
            catch
            {
                EmoteFailedUntil[url] = Environment.TickCount64 + 20_000;
            }
            finally
            {
                EmoteInFlight.TryRemove(url, out _);
            }
        });
    }

    private static string NormalizeEmoteUrl(string rawUrl)
    {
        var url = rawUrl.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + url[7..];
        return url;
    }

    private CanvasBitmap? TryGetEmoteBitmap(string rawUrl, out bool pending)
    {
        pending = false;
        if (_canvasDevice == null || string.IsNullOrWhiteSpace(rawUrl)) return null;
        var url = NormalizeEmoteUrl(rawUrl);

        if (_emoteBitmapCache.TryGetValue(url, out var existing))
            return existing;

        if (!EmoteBytesCache.TryGetValue(url, out var bytes))
        {
            if (EmoteFailedUntil.TryGetValue(url, out var until) && Environment.TickCount64 < until)
                return null;
            pending = true;
            PrefetchEmoteUrl(url);
            return null;
        }

        // 严禁在 D3D 即时上下文锁内等待流写入或系统图片解码。
        pending = true;
        if (_decoding.Count < 4 && _decoding.Add(url))
            _ = Task.Run(() => DecodeEmoteAsync(url, bytes));
        return null;
    }

    // 后台只操作托管字节与 WIC，设备关闭、切换 HDR 时不会有后台任务访问旧设备。
    private readonly HashSet<string> _decoding = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Key, byte[]? Pixels, int Width, int Height)> _decoded = new();
    private int _emoteRevision;

    private async Task DecodeEmoteAsync(string url, byte[] bytes)
    {
        byte[]? pixels = null;
        int width = 0, height = 0;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            // 控制解码暂存量，普通表情按原始分辨率保留。
            var scale = Math.Min(1.0, 1024.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            width = Math.Max(1, (int)Math.Round(decoder.PixelWidth * scale));
            height = Math.Max(1, (int)Math.Round(decoder.PixelHeight * scale));
            var transform = new BitmapTransform { ScaledWidth = (uint)width, ScaledHeight = (uint)height };
            var result = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
            pixels = result.DetachPixelData();
        }
        catch { } // 不支持的格式继续显示原文字。
        if (_disposed) return;
        _decoded.Enqueue((url, pixels, width, height));
        InvalidateOverlay();
    }

    private void CommitEmotes()
    {
        while (_decoded.TryDequeue(out var decoded))
        {
            _decoding.Remove(decoded.Key);
            if (_emoteBitmapCache.Count >= MaxEmoteBitmaps)
            {
                foreach (var kv in _emoteBitmapCache)
                    try { kv.Value?.Dispose(); } catch { }
                _emoteBitmapCache.Clear();
            }
            CanvasBitmap? bitmap = null;
            try
            {
                if (decoded.Pixels is { } bgra && bgra.Length == decoded.Width * decoded.Height * 4)
                    bitmap = CanvasBitmap.CreateFromBytes(_canvasDevice!, bgra, decoded.Width, decoded.Height,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);
            }
            catch { }
            _emoteBitmapCache[decoded.Key] = bitmap;
            _emoteRevision++;
        }
    }

    private readonly Dictionary<(string Text, DanmakuEmoteInfo? Sticker, IReadOnlyDictionary<string, DanmakuEmoteInfo>? Inline), string> _signatures = new();

    private string GetEmoteSignature(in ActiveDanmakuItem item)
    {
        if (item.Sticker == null && item.InlineEmotes == null) return "";
        var key = (item.Text, item.Sticker, item.InlineEmotes);
        if (_signatures.TryGetValue(key, out var cached)) return cached;
        if (_signatures.Count >= MaxCachedSprites) _signatures.Clear();
        return _signatures[key] = BuildEmoteSignature(in item);
    }

    private static string BuildEmoteSignature(in ActiveDanmakuItem item)
    {
        if (item.Sticker != null && !string.IsNullOrWhiteSpace(item.Sticker.Url))
            return "S:" + NormalizeEmoteUrl(item.Sticker.Url);
        if (item.InlineEmotes is not { Count: > 0 } || string.IsNullOrEmpty(item.Text) || !item.Text.Contains('['))
            return "";
        var sb = new StringBuilder(64);
        sb.Append("E:");
        foreach (var kv in item.InlineEmotes)
        {
            if (item.Text.Contains(kv.Key, StringComparison.Ordinal))
                sb.Append(kv.Key).Append('=').Append(NormalizeEmoteUrl(kv.Value.Url)).Append(';');
        }
        return sb.Length > 2 ? sb.ToString() : "";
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
        InvalidateOverlay();
    }

    // 暂停时只响应内容变化。即使本次变为空屏，也要提交最后一帧纯视频。
    private int _overlayInvalidated;

    private void InvalidateOverlay()
    {
        Interlocked.Exchange(ref _overlayInvalidated, 1);
        _wakeRender?.Invoke();
    }

    internal bool ConsumeInvalidation() => Interlocked.Exchange(ref _overlayInvalidated, 0) != 0;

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
    public void ReleaseCachedSurface(bool resizeOnly = false)
    {
        _cachedSurfaceTexPtr = IntPtr.Zero;
        _cachedSurfaceDpi = 0f;
        if (!resizeOnly) ClearRenderCaches();
        try { _cachedSubtitleLayout?.Dispose(); } catch { }
        _cachedSubtitleLayout = null;
        _cachedSubtitleText = "";
        try { _cachedRenderTarget?.Dispose(); } catch { }
        _cachedRenderTarget = null;
        try { _cachedWinrtSurface?.Dispose(); } catch { }
        _cachedWinrtSurface = null;
        try { _cachedDxgiSurface?.Dispose(); } catch { }
        _cachedDxgiSurface = null;
        if (!resizeOnly) { try { _canvasDevice?.Trim(); } catch { } }
    }

    private void ClearRenderCaches()
    {
        foreach (var sp in _spriteCache.Values)
            try { sp.Target.Dispose(); } catch { }
        _spriteCache.Clear();
        _signatures.Clear();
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
        var hasSticker = item.Sticker != null && !string.IsNullOrWhiteSpace(item.Sticker.Url);
        if (_canvasDevice == null || (string.IsNullOrEmpty(item.Text) && !hasSticker)) return null;
        var fontSizeQuarter = Math.Clamp((int)MathF.Round(item.FontSize * 4f), 32, 256);
        var emoteSig = GetEmoteSignature(in item);
        var key = new DanmakuSpriteKey(
            item.Text ?? "",
            item.ColorRgb & 0xFFFFFFu,
            fontSizeQuarter,
            showOutline,
            item.IsSelf,
            isHdrScRgb,
            _cachedFontId,
            (int)MathF.Round(dpi),
            emoteSig);

        if (_spriteCache.TryGetValue(key, out var cached))
        {
            if (!cached.HasPendingImages)
            {
                cached.LastUsedFrame = frameSeq;
                return cached;
            }
            // 若此前贴纸/内联表情仍在下载，检查是否已就绪；就绪则重建高清贴图精灵
            if (!AnyEmoteNewlyReady(in item, cached.Revision))
            {
                cached.LastUsedFrame = frameSeq;
                return cached;
            }
            _spriteCache.Remove(key);
            try { cached.Target.Dispose(); } catch { }
        }

        var fmt = GetDanmakuTextFormat(fontSizeQuarter);
        if (fmt == null) return null;
        if (hasSticker)
            return CreateStickerSprite(key, in item, fmt, surfaceFmt, isHdrScRgb, showOutline, dpi, frameSeq);

        if (emoteSig.Length > 0 && item.InlineEmotes is { Count: > 0 })
            return CreateMixedEmoteSprite(key, in item, fmt, surfaceFmt, isHdrScRgb, showOutline, dpi, frameSeq);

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

    private bool AnyEmoteNewlyReady(in ActiveDanmakuItem item, int revision)
    {
        if (revision != _emoteRevision) return true;
        if (_decoding.Count >= 4) return false;
        if (item.Sticker != null && !string.IsNullOrWhiteSpace(item.Sticker.Url))
        {
            var u = NormalizeEmoteUrl(item.Sticker.Url);
            return !_decoding.Contains(u) && (EmoteBytesCache.ContainsKey(u) || EmoteFailedUntil.ContainsKey(u));
        }
        if (item.InlineEmotes is { Count: > 0 } && !string.IsNullOrEmpty(item.Text))
        {
            foreach (var kv in item.InlineEmotes)
            {
                if (!item.Text.Contains(kv.Key, StringComparison.Ordinal)) continue;
                var u = NormalizeEmoteUrl(kv.Value.Url);
                if (!_decoding.Contains(u) && EmoteBytesCache.ContainsKey(u) && !_emoteBitmapCache.ContainsKey(u))
                    return true;
            }
        }
        return false;
    }

    private CachedDanmakuSprite? CreateStickerSprite(
        DanmakuSpriteKey key,
        in ActiveDanmakuItem item,
        CanvasTextFormat fmt,
        Format surfaceFmt,
        bool isHdrScRgb,
        bool showOutline,
        float dpi,
        long frameSeq)
    {
        var sticker = item.Sticker!;
        var bmp = TryGetEmoteBitmap(sticker.Url, out var pending);
        var pixelFmt = isHdrScRgb ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;

        if (bmp != null)
        {
            var (sw, sh) = DanmakuEngine.ComputeStickerDisplaySize(sticker, item.FontSize, bmp.SizeInPixels.Width, bmp.SizeInPixels.Height);
            var padX = item.IsSelf ? 6f : 3f;
            var padY = item.IsSelf ? 6f : 3f;
            var dipW = Math.Clamp(MathF.Ceiling(sw + padX * 2f), 16f, 512f);
            var dipH = Math.Clamp(MathF.Ceiling(sh + padY * 2f), 16f, 160f);
            // 让大表情垂直居中贴合原文字泳道，视觉与 B 站直播间一致
            var laneH = item.FontSize * 1.34f;
            var effectivePadY = padY + MathF.Max(0f, (sh - laneH) * 0.35f);

            var spriteRt = new CanvasRenderTarget(_canvasDevice!, dipW, dipH, dpi, pixelFmt, CanvasAlphaMode.Premultiplied);
            try
            {
                using var sds = spriteRt.CreateDrawingSession();
                sds.Clear(Color.FromArgb(0, 0, 0, 0));
                sds.DrawImage(bmp, new Rect(padX, padY, sw, sh), bmp.Bounds, 1.0f, CanvasImageInterpolation.Linear);
                if (item.IsSelf)
                {
                    var selfBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 255, 0xFB, 0x72, 0x99);
                    sds.DrawRoundedRectangle(new Rect(1.5, 1.5, dipW - 3.0, dipH - 3.0), 8, 8, selfBrush, 1.5f);
                }
            }
            catch
            {
                spriteRt.Dispose();
                throw;
            }
            var entry = new CachedDanmakuSprite(spriteRt, dipW, dipH, padX, effectivePadY, frameSeq, hasPendingImages: false);
            entry.Revision = _emoteRevision;
            _spriteCache[key] = entry;
            return entry;
        }

        // 图片下载中暂不刷“【表情】”硬字；仅在下载失败时以原表情名温和回退
        if (pending) return null;

        var fallbackText = string.IsNullOrWhiteSpace(item.Text) ? "[表情]" : item.Text;
        using var layout = new CanvasTextLayout(_canvasDevice!, fallbackText, fmt, 1024f, 128f);
        var bounds = layout.LayoutBounds;
        var fPadX = item.IsSelf ? 8f : 3f;
        var fPadY = item.IsSelf ? 4f : 3f;
        var fDipW = Math.Clamp(MathF.Ceiling((float)Math.Max(bounds.Width, 1.0) + fPadX * 2f), 8f, 1024f);
        var fDipH = Math.Clamp(MathF.Ceiling((float)Math.Max(bounds.Height, item.FontSize * 1.35f) + fPadY * 2f), 8f, 128f);
        var fRt = new CanvasRenderTarget(_canvasDevice!, fDipW, fDipH, dpi, pixelFmt, CanvasAlphaMode.Premultiplied);
        try
        {
            using var sds = fRt.CreateDrawingSession();
            sds.Clear(Color.FromArgb(0, 0, 0, 0));
            var dx = fPadX - (float)bounds.X;
            var dy = fPadY - (float)bounds.Y;
            if (showOutline)
            {
                var outlineBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 217, 0, 0, 0);
                sds.DrawTextLayout(layout, dx - 1.3f, dy, outlineBrush);
                sds.DrawTextLayout(layout, dx + 1.3f, dy, outlineBrush);
                sds.DrawTextLayout(layout, dx, dy - 1.3f, outlineBrush);
                sds.DrawTextLayout(layout, dx, dy + 1.3f, outlineBrush);
            }
            var fillBrush = GetCachedBrush(surfaceFmt, isHdrScRgb, 255, (byte)((item.ColorRgb >> 16) & 0xFF), (byte)((item.ColorRgb >> 8) & 0xFF), (byte)(item.ColorRgb & 0xFF));
            sds.DrawTextLayout(layout, dx, dy, fillBrush);
        }
        catch
        {
            fRt.Dispose();
            throw;
        }
        var fEntry = new CachedDanmakuSprite(fRt, fDipW, fDipH, fPadX, fPadY, frameSeq, hasPendingImages: false);
        fEntry.Revision = _emoteRevision;
        _spriteCache[key] = fEntry;
        return fEntry;
    }

    private CachedDanmakuSprite? CreateMixedEmoteSprite(
        DanmakuSpriteKey key,
        in ActiveDanmakuItem item,
        CanvasTextFormat fmt,
        Format surfaceFmt,
        bool isHdrScRgb,
        bool showOutline,
        float dpi,
        long frameSeq)
    {
        var segs = DanmakuEngine.SplitEmoteSegments(item.Text, item.InlineEmotes);
        var layouts = new List<(CanvasTextLayout? Layout, CanvasBitmap? Bitmap, float Width, float Height)>(segs.Count);
        var hasPending = false;
        var emoteSide = Math.Clamp(MathF.Round(item.FontSize * 1.42f), 18f, 64f);
        float totalW = 0f;
        float maxH = item.FontSize * 1.35f;

        try
        {
            foreach (var seg in segs)
            {
                if (seg.IsEmote)
                {
                    var bmp = TryGetEmoteBitmap(seg.Emote!.Url, out var pending);
                    if (pending) hasPending = true;
                    if (bmp != null)
                    {
                        var bw = bmp.SizeInPixels.Width;
                        var bh = bmp.SizeInPixels.Height;
                        var aspect = (bw > 0 && bh > 0) ? Math.Clamp((float)bw / bh, 0.6f, 2.6f) : 1.0f;
                        var w = emoteSide * aspect;
                        layouts.Add((null, bmp, w + 4f, emoteSide));
                        totalW += w + 4f;
                        if (emoteSide > maxH) maxH = emoteSide;
                        continue;
                    }
                    var fallback = seg.Token ?? "";
                    if (fallback.Length == 0) continue;
                    var fl = new CanvasTextLayout(_canvasDevice!, fallback, fmt, 1024f, 128f);
                    var fw = (float)Math.Max(fl.LayoutBounds.Width, 1.0);
                    var fh = (float)Math.Max(fl.LayoutBounds.Height, item.FontSize * 1.25f);
                    layouts.Add((fl, null, fw, fh));
                    totalW += fw;
                    if (fh > maxH) maxH = fh;
                }
                else if (!string.IsNullOrEmpty(seg.Text))
                {
                    var tl = new CanvasTextLayout(_canvasDevice!, seg.Text, fmt, 2048f, 128f);
                    var tw = (float)Math.Max(tl.LayoutBounds.Width + tl.LayoutBounds.X, tl.LayoutBoundsIncludingTrailingWhitespace.Width);
                    if (tw < 1f) tw = (float)Math.Max(tl.LayoutBounds.Width, 1.0);
                    var th = (float)Math.Max(tl.LayoutBounds.Height, item.FontSize * 1.25f);
                    layouts.Add((tl, null, tw, th));
                    totalW += tw;
                    if (th > maxH) maxH = th;
                }
            }

            if (layouts.Count == 0) return null;

            var padX = item.IsSelf ? 8f : 3f;
            var padY = item.IsSelf ? 4f : 3f;
            var dipW = Math.Clamp(MathF.Ceiling(totalW + padX * 2f), 8f, 2048f);
            var dipH = Math.Clamp(MathF.Ceiling(maxH + padY * 2f), 8f, 256f);
            var pixelFmt = isHdrScRgb ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
            var spriteRt = new CanvasRenderTarget(_canvasDevice!, dipW, dipH, dpi, pixelFmt, CanvasAlphaMode.Premultiplied);
            try
            {
                using var sds = spriteRt.CreateDrawingSession();
                sds.Clear(Color.FromArgb(0, 0, 0, 0));

                var outlineBrush = showOutline ? GetCachedBrush(surfaceFmt, isHdrScRgb, 217, 0, 0, 0) : null;
                var shadowBrush = !showOutline ? GetCachedBrush(surfaceFmt, isHdrScRgb, 184, 0, 0, 0) : null;
                var fillBrush = GetCachedBrush(
                    surfaceFmt,
                    isHdrScRgb,
                    255,
                    (byte)((item.ColorRgb >> 16) & 0xFF),
                    (byte)((item.ColorRgb >> 8) & 0xFF),
                    (byte)(item.ColorRgb & 0xFF));

                float cursorX = padX;
                foreach (var part in layouts)
                {
                    if (part.Bitmap != null)
                    {
                        var imgW = part.Width - 4f;
                        var imgY = padY + (maxH - part.Height) * 0.5f;
                        sds.DrawImage(part.Bitmap, new Rect(cursorX + 2f, imgY, imgW, part.Height), part.Bitmap.Bounds, 1.0f, CanvasImageInterpolation.Linear);
                        cursorX += part.Width;
                    }
                    else if (part.Layout != null)
                    {
                        var b = part.Layout.LayoutBounds;
                        var dy = padY + (maxH - (float)b.Height) * 0.5f - (float)b.Y;
                        if (outlineBrush != null)
                        {
                            sds.DrawTextLayout(part.Layout, cursorX - 1.3f, dy, outlineBrush);
                            sds.DrawTextLayout(part.Layout, cursorX + 1.3f, dy, outlineBrush);
                            sds.DrawTextLayout(part.Layout, cursorX, dy - 1.3f, outlineBrush);
                            sds.DrawTextLayout(part.Layout, cursorX, dy + 1.3f, outlineBrush);
                        }
                        else if (shadowBrush != null)
                        {
                            sds.DrawTextLayout(part.Layout, cursorX + 1.2f, dy + 1.2f, shadowBrush);
                        }
                        sds.DrawTextLayout(part.Layout, cursorX, dy, fillBrush);
                        cursorX += part.Width;
                    }
                }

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

            var laneH = item.FontSize * 1.34f;
            var effectivePadY = padY + MathF.Max(0f, (maxH - laneH) * 0.4f);
            var entry = new CachedDanmakuSprite(spriteRt, dipW, dipH, padX, effectivePadY, frameSeq, hasPendingImages: hasPending);
            entry.Revision = _emoteRevision;
            _spriteCache[key] = entry;
            return entry;
        }
        finally
        {
            foreach (var part in layouts)
                try { part.Layout?.Dispose(); } catch { }
        }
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

        ReleaseCachedSurface(resizeOnly: true);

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
    internal double LastStepTime { get; private set; }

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
                LastStepTime = mediaTime;
                var items = _engine.Step(mediaTime, wallDelta, dipWidth, dipHeight, _isPlaying);
                if (items is List<ActiveDanmakuItem> list) _frameSnapshot.AddRange(list);
                else for (var i = 0; i < items.Count; i++) _frameSnapshot.Add(items[i]);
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

        if (!_decoded.IsEmpty) CommitEmotes();
        var subScale = Math.Clamp(CoreSvc.Settings.SubtitleFontScalePercent, 75, 200) / 100f;
        EnsureTextFormats(Math.Clamp(dipHeight * 0.036f * subScale, 12f, 60f));

        var rt = EnsureRenderTargetForTexture(targetTex, dpi);
        if (rt == null) return;
        var surfaceFmt = targetTex.Description.Format;
        var isHdrScRgb = surfaceFmt == Format.R16G16B16A16_Float;
        var frameSeq = Interlocked.Read(ref _drawFrames) + 1;

        using (var ds = rt.CreateDrawingSession())
        {
            foreach (ref readonly var item in CollectionsMarshal.AsSpan(_frameSnapshot))
            {
                if (item.CurrentOpacity <= 0.01f) continue;

                var x = item.CurrentX;
                var y = item.Y;
                if (x > dipWidth + 8 || x + MathF.Max(item.MeasuredWidth, 160f) < -32) continue;

                var sprite = GetOrCreateDanmakuSprite(in item, surfaceFmt, isHdrScRgb, showOutline, dpi, frameSeq);
                if (sprite == null) continue;
                var dstRect = new Rect(x - sprite.PadX, y - sprite.PadY, sprite.DipWidth, sprite.DipHeight);
                ds.DrawImage(sprite.Target, dstRect, sprite.SourceRect, Math.Clamp(item.CurrentOpacity, 0f, 1f), CanvasImageInterpolation.Linear);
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
        if (_subtitleFormat == null || fontChanged || MathF.Abs(_cachedSubtitleSize - subtitleSize) >= 0.5f)
        {
            try { _cachedSubtitleLayout?.Dispose(); } catch { }
            _cachedSubtitleLayout = null;
            _cachedSubtitleText = "";
            _subtitleFormat?.Dispose();
            _cachedSubtitleSize = subtitleSize;
            _subtitleFormat = new CanvasTextFormat
            {
                FontFamily = ResolveCanvasFontFamily(fontId),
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
        foreach (var bmp in _emoteBitmapCache.Values)
            try { bmp?.Dispose(); } catch { }
        _emoteBitmapCache.Clear();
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
