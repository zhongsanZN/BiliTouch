using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using BiliTouch.Helpers;
using BiliTouch.Playback;
using BiliTouch.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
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

    private CanvasDevice? _canvasDevice;
    private IDirect3DDevice? _winrtDevice;
    private IntPtr _cachedSurfaceTexPtr;
    private float _cachedSurfaceDpi;
    private IDXGISurface? _cachedDxgiSurface;
    private IDirect3DSurface? _cachedWinrtSurface;
    private CanvasRenderTarget? _cachedRenderTarget;
    private CanvasTextFormat? _textFormat;
    private CanvasTextFormat? _subtitleFormat;
    private float _cachedFontSize;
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
        lock (_sync)
        {
            _mediaTimeBase = DanmakuMotion.Calibrate(CurrentMediaTimeLocked(), mediaTimeSeconds);
            _mediaStampTicks = Stopwatch.GetTimestamp();
            _playbackRate = rate > 0 ? rate : 1.0;
            _isPlaying = isPlaying;
        }
        if (isPlaying) _wakeRender?.Invoke();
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
            return _engine.HasAnimationWork(_isPlaying);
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
        try { _cachedRenderTarget?.Dispose(); } catch { }
        _cachedRenderTarget = null;
        try { _cachedWinrtSurface?.Dispose(); } catch { }
        _cachedWinrtSurface = null;
        try { _cachedDxgiSurface?.Dispose(); } catch { }
        _cachedDxgiSurface = null;
        try { _canvasDevice?.Trim(); } catch { }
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
    /// 在渲染线程中把当前帧活跃弹幕和字幕直接合成到离屏 D3D11 合成纹理（零 per-frame COM 分配、不直接碰 SwapChain backbuffer）。
    /// 调用方必须持有 D3D11 ImmediateContext 独占锁。
    /// </summary>
    public void DrawOntoBackBuffer(ID3D11Texture2D targetTex, float dipWidth, float dipHeight, float dpi)
    {
        if (_disposed || _canvasDevice == null || dipWidth < 64 || dipHeight < 64) return;

        var startTs = Stopwatch.GetTimestamp();
        var prevTs = _lastStepTicks == 0 ? startTs : _lastStepTicks;
        _lastStepTicks = startTs;
        var wallDelta = Math.Clamp((startTs - prevTs) / (double)Stopwatch.Frequency, 0.001, 0.1);

        IReadOnlyList<ActiveDanmakuItem> items;
        bool showOutline;
        float fontSize;
        string subtitle;

        lock (_sync)
        {
            _lastViewportW = dipWidth;
            _lastViewportH = dipHeight;
            var mediaTime = CurrentMediaTimeLocked();
            items = _engine.Enabled
                ? _engine.Step(mediaTime, wallDelta, dipWidth, dipHeight, _isPlaying)
                : Array.Empty<ActiveDanmakuItem>();
            showOutline = _engine.ShowOutline;
            fontSize = _engine.BaseFontSize;
            subtitle = _subtitleText;
        }

        if (items.Count == 0 && string.IsNullOrEmpty(subtitle))
        {
            return;
        }

        var drawFontSize = items.Count > 0 ? items[0].FontSize : fontSize;
        EnsureTextFormats(drawFontSize, Math.Clamp(dipHeight * 0.036f, 16f, 34f));

        var rt = EnsureRenderTargetForTexture(targetTex, dpi);
        if (rt == null) return;

        using (var ds = rt.CreateDrawingSession())
        {
            var fmt = _textFormat!;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.CurrentOpacity <= 0.01f) continue;

                var alpha = (byte)Math.Clamp((int)(item.CurrentOpacity * 255f), 0, 255);
                var x = item.CurrentX;
                var y = item.Y;
                if (x > dipWidth + 8 || x + item.MeasuredWidth < -32) continue;

                if (showOutline)
                {
                    var outlineColor = Color.FromArgb((byte)(alpha * 0.85f), 0, 0, 0);
                    ds.DrawText(item.Text, x - 1.3f, y, outlineColor, fmt);
                    ds.DrawText(item.Text, x + 1.3f, y, outlineColor, fmt);
                    ds.DrawText(item.Text, x, y - 1.3f, outlineColor, fmt);
                    ds.DrawText(item.Text, x, y + 1.3f, outlineColor, fmt);
                }
                else
                {
                    var shadowColor = Color.FromArgb((byte)(alpha * 0.72f), 0, 0, 0);
                    ds.DrawText(item.Text, x + 1.2f, y + 1.2f, shadowColor, fmt);
                }

                var r = (byte)((item.ColorRgb >> 16) & 0xFF);
                var g = (byte)((item.ColorRgb >> 8) & 0xFF);
                var b = (byte)(item.ColorRgb & 0xFF);
                ds.DrawText(item.Text, x, y, Color.FromArgb(alpha, r, g, b), fmt);

                if (item.IsSelf)
                {
                    var box = new Rect(x - 6, y - 2, item.MeasuredWidth + 12, item.FontSize * 1.35 + 4);
                    ds.DrawRoundedRectangle(box, 6, 6, Color.FromArgb(alpha, 0xFB, 0x72, 0x99), 1.5f);
                }
            }

            if (!string.IsNullOrEmpty(subtitle) && _subtitleFormat != null)
            {
                using var layout = new CanvasTextLayout(_canvasDevice, subtitle, _subtitleFormat, dipWidth * 0.86f, dipHeight * 0.25f);
                var bounds = layout.LayoutBounds;
                var padX = 14f;
                var padY = 6f;
                var boxW = (float)bounds.Width + padX * 2;
                var boxH = (float)bounds.Height + padY * 2;
                var boxX = (dipWidth - boxW) * 0.5f;
                var boxY = dipHeight - boxH - Math.Max(46f, dipHeight * 0.07f);

                ds.FillRoundedRectangle(new Rect(boxX, boxY, boxW, boxH), 8, 8, Color.FromArgb(172, 0, 0, 0));
                ds.DrawTextLayout(layout, boxX + padX - (float)bounds.X, boxY + padY - (float)bounds.Y, Color.FromArgb(255, 255, 255, 255));
            }
        }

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

    private static string ResolveCanvasFontFamily(string fontId)
    {
        var baseDir = AppContext.BaseDirectory;
        switch (fontId)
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
    }

    private void EnsureTextFormats(float fontSize, float subtitleSize)
    {
        var fontId = CoreSvc.Settings.FontId ?? "System";
        var fontChanged = !string.Equals(_cachedFontId, fontId, StringComparison.Ordinal);
        if (fontChanged) _cachedFontId = fontId;
        var fontFamily = ResolveCanvasFontFamily(fontId);

        if (_textFormat == null || fontChanged || MathF.Abs(_cachedFontSize - fontSize) >= 0.25f)
        {
            _textFormat?.Dispose();
            _cachedFontSize = fontSize;
            _textFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = fontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
        }

        if (_subtitleFormat == null || fontChanged || MathF.Abs(_cachedSubtitleSize - subtitleSize) >= 0.5f)
        {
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
        _textFormat?.Dispose();
        _textFormat = null;
        _subtitleFormat?.Dispose();
        _subtitleFormat = null;
        _canvasDevice?.Dispose();
        _canvasDevice = null;
        _winrtDevice?.Dispose();
        _winrtDevice = null;
    }
}
