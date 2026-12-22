using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Playback;
using BiliTouch.Services;
using SkiaSharp;

namespace BiliTouch.WinUI.Playback;

/// <summary>
/// Linux/Skia 1:1 实时弹幕与字幕合成器（同签名替代 D3D11DanmakuCompositor）：
/// 复用 BiliTouch.Core 的 DanmakuEngine 轨道/防重叠/过滤引擎，
/// 直接在同一帧 Skia SKCanvas 上抗锯齿绘制滚动/顶部/底部弹幕、描边、表情贴纸、自发高亮边框与底栏字幕。
/// </summary>
public sealed class D3D11DanmakuCompositor : IDisposable
{
    private const int MaxEmoteEntries = 160;
    private const int MaxEmoteFileBytes = 2 * 1024 * 1024;

    private static readonly HttpClient EmoteHttpClient = CreateEmoteClient();
    private static readonly ConcurrentDictionary<string, SKBitmap> EmoteCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> EmoteInFlight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> EmoteFailedUntil = new(StringComparer.Ordinal);

    private static HttpClient CreateEmoteClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        return c;
    }

    private readonly object _sync = new();
    private readonly DanmakuEngine _engine = new();
    private readonly List<ActiveDanmakuItem> _frameSnapshot = new(256);

    private Action? _wakeRender;
    private double _mediaTimeBase;
    private long _mediaStampTicks;
    private double _playbackRate = 1.0;
    private bool _isPlaying;
    private long _lastStepTicks;
    private float _lastViewportW = 1280f;
    private float _lastViewportH = 720f;
    private string _subtitleText = "";

    private long _drawFrames;
    private double _lastDrawMs;
    private double _lastMeasuredFps;
    private long _fpsWindowStart;
    private int _fpsWindowFrames;

    private string _cachedFontId = "";
    private SKTypeface? _typeface;
    private bool _disposed;

    public DanmakuEngine Engine => _engine;
    public double MeasuredFps => _lastMeasuredFps;
    public double LastDrawMs => _lastDrawMs;
    public long TotalDrawFrames => Interlocked.Read(ref _drawFrames);
    public int ActiveCount { get { lock (_sync) return _engine.ActiveCount; } }
    public int TotalLoaded { get { lock (_sync) return _engine.TotalLoaded; } }

    internal void SetWakeCallback(Action? wakeRender) => _wakeRender = wakeRender;

    public void ApplySettings(SettingsStore settings)
    {
        lock (_sync) _engine.ApplySettings(settings);
        _wakeRender?.Invoke();
    }

    public void LoadTimeline(IEnumerable<RawDanmaku> items)
    {
        lock (_sync) _engine.LoadTimeline(items, CurrentMediaTimeLocked());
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
                if (!string.IsNullOrWhiteSpace(kv.Value.Url))
                    PrefetchEmoteUrl(kv.Value.Url);
        }
        lock (_sync)
            _engine.EmitImmediate(text, colorRgb, mode, _lastViewportW, _lastViewportH, isSelf, sticker, emotes);
        _wakeRender?.Invoke();
    }

    public void EmitBurstTest(int count = 120)
    {
        lock (_sync)
        {
            _engine.Enabled = true;
            for (var i = 0; i < count; i++)
            {
                var mode = i % 11 == 0 ? 5 : (i % 13 == 0 ? 4 : 1);
                var color = (i % 4) switch
                {
                    0 => 0xFB7299u,
                    1 => 0xFFFFFFu,
                    2 => 0x00AEECu,
                    _ => 0xFFE66Du
                };
                _engine.EmitImmediate($"BiliTouch Skia 弹幕压测 #{i + 1}", color, mode, _lastViewportW, _lastViewportH, isSelf: i == 0);
            }
        }
        _wakeRender?.Invoke();
    }

    public bool NeedsContinuousTick()
    {
        lock (_sync) return _engine.Enabled && _engine.HasMovingItems(_isPlaying);
    }

    public bool HasAnyOverlayContent()
    {
        lock (_sync)
            return !string.IsNullOrEmpty(_subtitleText) || (_engine.Enabled && (_engine.ActiveCount > 0 || _engine.HasAnimationWork(_isPlaying)));
    }

    public void ReleaseCachedSurface() { }

    internal void DrawOntoCanvas(SKCanvas canvas, float dipWidth, float dipHeight)
    {
        if (_disposed || dipWidth < 64 || dipHeight < 64) return;

        var startTs = Stopwatch.GetTimestamp();
        var prevTs = _lastStepTicks == 0 ? startTs : _lastStepTicks;
        _lastStepTicks = startTs;
        var wallDelta = Math.Clamp((startTs - prevTs) / (double)Stopwatch.Frequency, 0.001, 0.1);

        bool showOutline;
        string subtitle;
        _frameSnapshot.Clear();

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
            subtitle = _subtitleText;
        }

        if (_frameSnapshot.Count == 0 && string.IsNullOrEmpty(subtitle)) return;

        var typeface = EnsureTypeface();

        using var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var strokePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round };
        using var selfBorderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f };
        using var font = new SKFont(typeface, 20f) { Subpixel = true, Edging = SKFontEdging.Antialias };

        for (var i = 0; i < _frameSnapshot.Count; i++)
        {
            var item = _frameSnapshot[i];
            if (item.CurrentOpacity <= 0.01f) continue;

            var x = item.CurrentX;
            var y = item.Y;
            if (x > dipWidth + 16 || x + MathF.Max(item.MeasuredWidth, 180f) < -32) continue;

            var alpha = (byte)Math.Round(Math.Clamp(item.CurrentOpacity, 0f, 1f) * 255);
            var r = (byte)((item.ColorRgb >> 16) & 0xFF);
            var g = (byte)((item.ColorRgb >> 8) & 0xFF);
            var b = (byte)(item.ColorRgb & 0xFF);

            if (item.Sticker != null && !string.IsNullOrWhiteSpace(item.Sticker.Url))
            {
                if (TryGetEmoteBitmap(item.Sticker.Url, out var stickerBmp) && stickerBmp != null)
                {
                    var (sw, sh) = DanmakuEngine.ComputeStickerDisplaySize(item.Sticker, item.FontSize, stickerBmp.Width, stickerBmp.Height);
                    using var imgPaint = new SKPaint { Color = new SKColor(255, 255, 255, alpha), IsAntialias = true };
                    using var img = SKImage.FromBitmap(stickerBmp);
                    canvas.DrawImage(img, new SKRect(x, y, x + sw, y + sh), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), imgPaint);
                    continue;
                }
            }

            font.Size = Math.Clamp(item.FontSize, 12f, 64f);
            var metrics = font.Metrics;
            var baselineY = y - metrics.Ascent;

            if (item.InlineEmotes is { Count: > 0 })
            {
                var segs = DanmakuEngine.SplitEmoteSegments(item.Text, item.InlineEmotes);
                var cursorX = x;
                var emoteH = font.Size * 1.25f;
                foreach (var seg in segs)
                {
                    if (seg.IsEmote && seg.Emote != null && TryGetEmoteBitmap(seg.Emote.Url, out var eBmp) && eBmp != null)
                    {
                        var ew = eBmp.Height > 0 ? emoteH * eBmp.Width / eBmp.Height : emoteH;
                        using var imgPaint = new SKPaint { Color = new SKColor(255, 255, 255, alpha), IsAntialias = true };
                        using var img = SKImage.FromBitmap(eBmp);
                        canvas.DrawImage(img, new SKRect(cursorX, y, cursorX + ew, y + emoteH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), imgPaint);
                        cursorX += ew + 2f;
                    }
                    else
                    {
                        var t = seg.Text ?? seg.Token ?? "";
                        if (t.Length == 0) continue;
                        DrawOutlinedText(canvas, t, cursorX, baselineY, font, fillPaint, strokePaint, r, g, b, alpha, showOutline);
                        cursorX += font.MeasureText(t);
                    }
                }
            }
            else if (!string.IsNullOrEmpty(item.Text))
            {
                DrawOutlinedText(canvas, item.Text, x, baselineY, font, fillPaint, strokePaint, r, g, b, alpha, showOutline);
                if (item.IsSelf)
                {
                    var tw = font.MeasureText(item.Text);
                    var th = metrics.Descent - metrics.Ascent;
                    selfBorderPaint.Color = new SKColor(0x00, 0xAE, 0xEC, alpha);
                    canvas.DrawRoundRect(new SKRect(x - 6, y - 2, x + tw + 6, y + th + 2), 6, 6, selfBorderPaint);
                }
            }
        }

        if (!string.IsNullOrEmpty(subtitle))
            DrawSubtitle(canvas, subtitle, dipWidth, dipHeight, typeface);

        var endTs = Stopwatch.GetTimestamp();
        _lastDrawMs = (endTs - startTs) * 1000.0 / Stopwatch.Frequency;
        Interlocked.Increment(ref _drawFrames);

        if (_fpsWindowStart == 0) _fpsWindowStart = endTs;
        _fpsWindowFrames++;
        var elapsedWindow = (endTs - _fpsWindowStart) / (double)Stopwatch.Frequency;
        if (elapsedWindow >= 0.4)
        {
            _lastMeasuredFps = _fpsWindowFrames / elapsedWindow;
            _fpsWindowFrames = 0;
            _fpsWindowStart = endTs;
        }
    }

    private static void DrawOutlinedText(
        SKCanvas canvas, string text, float x, float baselineY, SKFont font,
        SKPaint fillPaint, SKPaint strokePaint, byte r, byte g, byte b, byte alpha, bool showOutline)
    {
        if (showOutline)
        {
            var outlineAlpha = (byte)(alpha * 220 / 255);
            strokePaint.Color = new SKColor(0, 0, 0, outlineAlpha);
            strokePaint.StrokeWidth = Math.Clamp(font.Size * 0.13f, 2.0f, 4.2f);
            canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, strokePaint);
        }
        fillPaint.Color = new SKColor(r, g, b, alpha);
        canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, fillPaint);
    }

    private static void DrawSubtitle(SKCanvas canvas, string subtitle, float dipWidth, float dipHeight, SKTypeface typeface)
    {
        var subScale = Math.Clamp(CoreSvc.Settings.SubtitleFontScalePercent, 75, 200) / 100f;
        var fontSize = Math.Clamp(dipHeight * 0.036f * subScale, 13f, 56f);
        using var font = new SKFont(typeface, fontSize) { Subpixel = true, Edging = SKFontEdging.Antialias };
        var lines = subtitle.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return;

        var metrics = font.Metrics;
        var lineH = (metrics.Descent - metrics.Ascent) * 1.18f;
        float maxLineW = 0f;
        foreach (var l in lines)
            maxLineW = Math.Max(maxLineW, font.MeasureText(l));

        const float padX = 14f;
        const float padY = 6f;
        var boxW = Math.Min(dipWidth * 0.90f, maxLineW + padX * 2);
        var boxH = lineH * lines.Length + padY * 2;
        var boxX = (dipWidth - boxW) * 0.5f;
        var boxY = dipHeight - boxH - Math.Max(46f, dipHeight * 0.07f);

        using var bgPaint = new SKPaint { Color = new SKColor(0, 0, 0, 172), IsAntialias = true };
        canvas.DrawRoundRect(new SKRect(boxX, boxY, boxX + boxW, boxY + boxH), 8, 8, bgPaint);

        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var cy = boxY + padY - metrics.Ascent;
        foreach (var l in lines)
        {
            canvas.DrawText(l, dipWidth * 0.5f, cy, SKTextAlign.Center, font, textPaint);
            cy += lineH;
        }
    }

    private SKTypeface EnsureTypeface()
    {
        var fontId = CoreSvc.Settings.FontId ?? "System";
        if (_typeface != null && string.Equals(_cachedFontId, fontId, StringComparison.Ordinal))
            return _typeface;

        _cachedFontId = fontId;
        var baseDir = AppContext.BaseDirectory;
        string? file = fontId switch
        {
            "JingNan" or "BoBoHei" => Path.Combine(baseDir, "Assets", "Fonts", "JingNanBoBoHei-Bold.ttf"),
            _ => Path.Combine(baseDir, "Assets", "Fonts", "HarmonyOS_Sans_SC_Bold.ttf")
        };
        if (!File.Exists(file))
            file = Path.Combine(baseDir, "Assets", "Fonts", "HarmonyOS_Sans_SC_Regular.ttf");

        SKTypeface? tf = null;
        if (File.Exists(file))
            try { tf = SKTypeface.FromFile(file); } catch { }

        tf ??= SKTypeface.FromFamilyName("HarmonyOS Sans SC", SKFontStyle.Bold)
            ?? SKTypeface.FromFamilyName("Noto Sans CJK SC", SKFontStyle.Bold)
            ?? SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold)
            ?? SKTypeface.Default;

        _typeface = tf;
        return tf;
    }

    private static string NormalizeEmoteUrl(string rawUrl)
    {
        var url = rawUrl.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + url[7..];
        return url;
    }

    private bool TryGetEmoteBitmap(string rawUrl, out SKBitmap? bmp)
    {
        var url = NormalizeEmoteUrl(rawUrl);
        if (EmoteCache.TryGetValue(url, out bmp)) return true;
        PrefetchEmoteUrl(url);
        return false;
    }

    private void PrefetchEmoteUrl(string rawUrl)
    {
        var url = NormalizeEmoteUrl(rawUrl);
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        if (EmoteCache.ContainsKey(url)) return;
        if (EmoteFailedUntil.TryGetValue(url, out var until) && Environment.TickCount64 < until) return;
        if (!EmoteInFlight.TryAdd(url, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var resp = await EmoteHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) { EmoteFailedUntil[url] = Environment.TickCount64 + 30_000; return; }
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > MaxEmoteFileBytes) return;
                var bmp = SKBitmap.Decode(bytes);
                if (bmp == null) return;
                if (EmoteCache.Count >= MaxEmoteEntries)
                {
                    var drop = MaxEmoteEntries / 4;
                    foreach (var k in EmoteCache.Keys)
                    {
                        if (drop-- <= 0) break;
                        if (EmoteCache.TryRemove(k, out var old)) try { old.Dispose(); } catch { }
                    }
                }
                EmoteCache[url] = bmp;
                _wakeRender?.Invoke();
            }
            catch
            {
                EmoteFailedUntil[url] = Environment.TickCount64 + 30_000;
            }
            finally
            {
                EmoteInFlight.TryRemove(url, out _);
            }
        });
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
        _wakeRender = null;
    }
}
