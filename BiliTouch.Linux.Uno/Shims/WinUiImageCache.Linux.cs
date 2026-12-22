using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// Linux/Skia 影子实现（100% 同签名对齐原版 WinUiImageCache）：
/// 保留完整四级下载容灾（主通道 / HTTP1.1 / 绕过代理 / DoH IPv4）与磁盘/内存缓存，
/// 将 Windows WIC BitmapDecoder 替换为 SkiaSharp 原生全格式解码（JPEG/PNG/WebP/GIF）。
/// </summary>
public static class WinUiImageCache
{
    private static readonly HttpClient Http = CreatePrimaryHttpClient();
    private static readonly Lazy<HttpClient> FallbackHttp = new(CreateFallbackHttpClient);
    private static readonly Lazy<HttpClient> NoProxyHttp = new(CreateNoProxyHttpClient);
    private static readonly Lazy<HttpClient> DirectDohHttp = new(CreateDirectDohHttpClient);

    private static long _directDohPreferredUntilTicks;
    private const long DirectDohPromoteDurationMs = 5 * 60 * 1000;

    private static readonly ConcurrentDictionary<string, Task<CachedImagePayload?>> InFlight = new();
    private static readonly ConcurrentDictionary<string, byte[]> MemoryFallbackCache = new();
    private static readonly ConcurrentQueue<string> MemoryFallbackOrder = new();
    private static long _memoryFallbackBytes;
    private const int MaxMemoryFallbackEntries = 48;
    private const long MaxMemoryFallbackTotalBytes = 24L * 1024 * 1024;

    internal static void TrimMemoryCache()
    {
        while (MemoryFallbackOrder.TryDequeue(out var key))
        {
            if (MemoryFallbackCache.TryRemove(key, out var bytes))
                Interlocked.Add(ref _memoryFallbackBytes, -bytes.Length);
        }
        MemoryFallbackCache.Clear();
        Interlocked.Exchange(ref _memoryFallbackBytes, 0);
    }

    private static readonly SemaphoreSlim Gate = new(10);
    private static readonly ConditionalWeakTable<DependencyObject, LoadToken> Tokens = new();

    private static int _webpSupportState = 1; // SkiaSharp 原生支持 WebP
    private static int _avifSupportState = 0; // 保守走 WebP/JPG，避免部分 libavif 缺失
    private static string _webpStateReason = "SkiaSharp 原生解码";

    private static long _loadedCount;
    private static long _networkFailCount;
    private static long _diskFailCount;
    private static long _decodeFailCount;
    private static long _streamFallbackCount;
    private static long _writeableFallbackCount;
    private static long _noProxyRecoveryCount;
    private static long _dohRecoveryCount;
    private static int _reportedErrorCount;
    private const int MaxReportedErrorsPerSession = 8;
    private static volatile string _lastErrorSummary = "";

    internal sealed record CachedImagePayload(string? LocalPath, byte[]? Bytes, ImageBytesFormat Format);

    private sealed class LoadToken
    {
        public int Generation;
        public ExceptionRoutedEventHandler? ImageFailedHandler;
    }

    private static HttpClient CreatePrimaryHttpClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 12,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectCallback = NetworkSocketHelper.ConnectAsync
        }) { Timeout = TimeSpan.FromSeconds(15) };
        ApplyImageHeaders(c);
        return c;
    }

    private static HttpClient CreateFallbackHttpClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
        }) { Timeout = TimeSpan.FromSeconds(15) };
        ApplyImageHeaders(c);
        return c;
    }

    private static HttpClient CreateNoProxyHttpClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectCallback = (ctx, ct) => NetworkSocketHelper.ConnectWithFixedPreferenceAsync(ctx, preferIpv4: true, ct)
        }) { Timeout = TimeSpan.FromSeconds(10) };
        ApplyImageHeaders(c);
        return c;
    }

    private static HttpClient CreateDirectDohHttpClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 12,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectCallback = NetworkSocketHelper.ConnectViaDohIpv4Async
        }) { Timeout = TimeSpan.FromSeconds(10) };
        ApplyImageHeaders(c);
        return c;
    }

    private static void ApplyImageHeaders(HttpClient client)
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/webp,image/jpeg,image/png,image/gif,image/*,*/*;q=0.8");
    }

    public static bool SupportsWebp => Volatile.Read(ref _webpSupportState) == 1;
    public static bool SupportsAvif => Volatile.Read(ref _avifSupportState) == 1;

    public static void MarkWebpUnsupported()
    {
        Volatile.Write(ref _webpSupportState, 0);
        _webpStateReason = "运行期解码失败已熔断";
    }

    public static void MarkAvifUnsupported() => Volatile.Write(ref _avifSupportState, 0);

    public static string GetDiagnosticSummary()
    {
        var webp = SupportsWebp ? $"开启({_webpStateReason})" : $"关闭({_webpStateReason})";
        var loaded = Interlocked.Read(ref _loadedCount);
        var netFail = Interlocked.Read(ref _networkFailCount);
        var diskFail = Interlocked.Read(ref _diskFailCount);
        var decFail = Interlocked.Read(ref _decodeFailCount);
        var streamFb = Interlocked.Read(ref _streamFallbackCount);
        var wbFb = Interlocked.Read(ref _writeableFallbackCount);
        var noProxy = Interlocked.Read(ref _noProxyRecoveryCount);
        var doh = Interlocked.Read(ref _dohRecoveryCount);

        var sb = new StringBuilder();
        sb.Append($"WebP={webp} · 成功 {loaded} · 网络失败 {netFail} · 磁盘失败 {diskFail} · 解码失败 {decFail}");
        if (streamFb > 0 || wbFb > 0)
            sb.Append($" · 回退(流={streamFb}/Skia={wbFb})");
        if (noProxy > 0 || doh > 0)
            sb.Append($" · 容灾恢复(直连={noProxy}/DoH={doh})");
        var last = _lastErrorSummary;
        if (!string.IsNullOrWhiteSpace(last))
            sb.Append($" · 最近异常: {last}");
        return sb.ToString();
    }

    private static void RecordFailure(string stage, string url, string detail)
    {
        var shortUrl = url.Length > 110 ? url[..110] + "…" : url;
        _lastErrorSummary = $"[{stage}] {detail}";
        if (Interlocked.Increment(ref _reportedErrorCount) <= MaxReportedErrorsPerSession)
            CoreHost.ReportError(new InvalidOperationException($"[ImageCache:{stage}] {detail} | url={shortUrl}"));
    }

    public static readonly DependencyProperty UrlProperty =
        DependencyProperty.RegisterAttached("Url", typeof(string), typeof(WinUiImageCache), new PropertyMetadata("", OnUrlChanged));

    public static readonly DependencyProperty DecodeWidthProperty =
        DependencyProperty.RegisterAttached("DecodeWidth", typeof(int), typeof(WinUiImageCache), new PropertyMetadata(480));

    public static string GetUrl(DependencyObject obj) => (string)obj.GetValue(UrlProperty);
    public static void SetUrl(DependencyObject obj, string value) => obj.SetValue(UrlProperty, value);

    public static int GetDecodeWidth(DependencyObject obj) => (int)obj.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(DependencyObject obj, int value) => obj.SetValue(DecodeWidthProperty, value);

    private static long _lastPruneTicks;
    private const long MaxDiskCacheBytes = 256L * 1024 * 1024;

    private static void DetachImageFailedHandler(DependencyObject d, LoadToken token)
    {
        if (d is Image img && token.ImageFailedHandler != null)
        {
            img.ImageFailed -= token.ImageFailedHandler;
            token.ImageFailedHandler = null;
        }
    }

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var raw = e.NewValue as string ?? "";
        var decodeW = GetDecodeWidth(d);
        var token = Tokens.GetOrCreateValue(d);
        var gen = ++token.Generation;
        DetachImageFailedHandler(d, token);

        if (string.IsNullOrWhiteSpace(raw))
        {
            ApplySource(d, null);
            return;
        }

        _ = LoadIntoTargetAsync(d, raw, decodeW, token, gen, explicitUrl: null, allowUrlFallback: true, ignoreImageCache: false);
    }

    private static async Task LoadIntoTargetAsync(
        DependencyObject d,
        string raw,
        int decodeW,
        LoadToken token,
        int gen,
        string? explicitUrl,
        bool allowUrlFallback,
        bool ignoreImageCache)
    {
        try
        {
            var targetUrl = explicitUrl ?? NormalizeBiliImageUrl(raw, decodeW);
            if (string.IsNullOrWhiteSpace(targetUrl))
            {
                ApplySource(d, null);
                return;
            }

            CachedImagePayload? payload;
            var quickLocal = TryGetCachedLocalPath(targetUrl);
            if (quickLocal != null)
            {
                payload = new CachedImagePayload(quickLocal, null, BiliImageUrlHelper.DetectFileFormat(quickLocal));
            }
            else if (MemoryFallbackCache.TryGetValue(targetUrl, out var cachedMem))
            {
                payload = new CachedImagePayload(null, cachedMem, BiliImageUrlHelper.DetectFormat(cachedMem));
            }
            else
            {
                if (!ignoreImageCache)
                    ApplySource(d, null);
                payload = await EnsureCachedPayloadAsync(targetUrl, decodeW);
            }

            if (token.Generation != gen || GetUrl(d) != raw) return;
            if (payload == null)
            {
                if (allowUrlFallback)
                {
                    var fallbackUrl = BiliImageUrlHelper.BuildCompatibleFallbackUrl(targetUrl, decodeW);
                    if (!string.IsNullOrEmpty(fallbackUrl) &&
                        !string.Equals(fallbackUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowUrlFallback: false, ignoreImageCache: true);
                        return;
                    }
                }
                ApplySource(d, null);
                return;
            }

            if (string.IsNullOrEmpty(payload.LocalPath))
            {
                if (payload.Bytes != null)
                    await BindFromBytesFallbackAsync(d, raw, decodeW, token, gen, targetUrl, null, payload.Bytes, allowUrlFallback);
                else
                    ApplySource(d, null);
                return;
            }

            var localPath = payload.LocalPath;
            var detectedFmt = payload.Format != ImageBytesFormat.Unknown
                ? payload.Format
                : BiliImageUrlHelper.DetectFileFormat(localPath);
            var isGif = detectedFmt == ImageBytesFormat.Gif || localPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

            var isServerDownscaled = BiliImageUrlHelper.IsServerDownscaledBfsUrl(targetUrl);
            var effectiveDecodeW = !isGif
                ? (decodeW > 0
                    ? (isServerDownscaled ? 0 : decodeW)
                    : (isServerDownscaled ? 0 : 1920))
                : 0;
            var bmp = new BitmapImage
            {
                DecodePixelWidth = effectiveDecodeW,
                CreateOptions = ignoreImageCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
            };

            var recoveryStarted = 0;
            void TriggerRecovery(string errMsg)
            {
                if (Interlocked.Exchange(ref recoveryStarted, 1) != 0) return;
                DetachImageFailedHandler(d, token);
                _ = RecoverAfterUriDecodeFailureAsync(d, raw, decodeW, token, gen, targetUrl, localPath, payload.Bytes, allowUrlFallback, errMsg);
            }

            bmp.ImageOpened += (_, _) =>
            {
                if (token.Generation == gen)
                    DetachImageFailedHandler(d, token);
                Interlocked.Increment(ref _loadedCount);
            };
            bmp.ImageFailed += (_, args) => TriggerRecovery(args.ErrorMessage ?? "BitmapImage.ImageFailed");

            DetachImageFailedHandler(d, token);
            if (d is Image img)
            {
                ExceptionRoutedEventHandler handler = (_, args) =>
                {
                    if (token.Generation != gen) return;
                    TriggerRecovery(args.ErrorMessage ?? "Image.ImageFailed");
                };
                token.ImageFailedHandler = handler;
                img.ImageFailed += handler;
            }

            bmp.UriSource = new Uri(localPath);
            ApplySource(d, bmp);
        }
        catch (Exception ex)
        {
            RecordFailure("load", raw, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task RecoverAfterUriDecodeFailureAsync(
        DependencyObject d,
        string raw,
        int decodeW,
        LoadToken token,
        int gen,
        string failedUrl,
        string failedLocalPath,
        byte[]? knownBytes,
        bool allowUrlFallback,
        string errMsg)
    {
        try
        {
            if (token.Generation != gen || GetUrl(d) != raw) return;

            Interlocked.Increment(ref _decodeFailCount);
            RecordFailure("decode-uri", failedUrl, errMsg);

            var bytes = knownBytes ?? await ReadFileBytesOffUiAsync(failedLocalPath);
            if (token.Generation != gen || GetUrl(d) != raw) return;
            if (bytes is { Length: >= 32 })
            {
                var bound = await BindFromBytesFallbackAsync(d, raw, decodeW, token, gen, failedUrl, failedLocalPath, bytes, allowUrlFallback: false);
                if (bound) return;
            }

            TryDeleteCachedFile(failedLocalPath);
            if (allowUrlFallback)
            {
                var fallbackUrl = ResolveNextCompatibleUrl(raw, failedUrl, decodeW);
                if (!string.IsNullOrWhiteSpace(fallbackUrl))
                    await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowUrlFallback: false, ignoreImageCache: true);
            }
        }
        catch (Exception ex)
        {
            RecordFailure("recover", failedUrl, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? ResolveNextCompatibleUrl(string raw, string failedUrl, int decodeW)
    {
        var compat = NormalizeBiliImageUrlCompatible(raw, decodeW);
        if (!string.IsNullOrWhiteSpace(compat) && !string.Equals(compat, failedUrl, StringComparison.OrdinalIgnoreCase))
            return compat;
        var built = BiliImageUrlHelper.BuildCompatibleFallbackUrl(failedUrl, decodeW);
        if (!string.IsNullOrWhiteSpace(built) && !string.Equals(built, failedUrl, StringComparison.OrdinalIgnoreCase))
            return built;
        return null;
    }

    private static async Task<bool> BindFromBytesFallbackAsync(
        DependencyObject d,
        string raw,
        int decodeW,
        LoadToken token,
        int gen,
        string url,
        string? localPath,
        byte[] bytes,
        bool allowUrlFallback)
    {
        try
        {
            var wb = await DecodeBytesToWriteableBitmapAsync(bytes, decodeW);
            if (token.Generation != gen || GetUrl(d) != raw) return true;
            if (wb != null)
            {
                Interlocked.Increment(ref _writeableFallbackCount);
                Interlocked.Increment(ref _loadedCount);
                ApplySource(d, wb);
                return true;
            }
        }
        catch (Exception ex)
        {
            RecordFailure("decode-skia", url, $"{ex.GetType().Name}: {ex.Message}");
        }

        if (allowUrlFallback)
        {
            if (!string.IsNullOrEmpty(localPath))
                TryDeleteCachedFile(localPath);
            var fallbackUrl = ResolveNextCompatibleUrl(raw, url, decodeW);
            if (!string.IsNullOrWhiteSpace(fallbackUrl))
            {
                await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowUrlFallback: false, ignoreImageCache: true);
                return true;
            }
        }

        return false;
    }

    internal static async Task<(ImageSource? Source, int PixelWidth, int PixelHeight)> TryCreateFallbackSourceAsync(
        string? localPath,
        byte[]? rawBytes)
    {
        var bytes = rawBytes ?? (!string.IsNullOrEmpty(localPath) ? await ReadFileBytesOffUiAsync(localPath) : null);
        if (bytes is not { Length: >= 32 }) return (null, 0, 0);

        try
        {
            var wb = await DecodeBytesToWriteableBitmapAsync(bytes, maxEdge: 2048);
            if (wb != null)
            {
                Interlocked.Increment(ref _writeableFallbackCount);
                Interlocked.Increment(ref _loadedCount);
                return (wb, wb.PixelWidth, wb.PixelHeight);
            }
        }
        catch (Exception ex)
        {
            RecordFailure("gallery-skia", localPath ?? "mem", $"{ex.GetType().Name}: {ex.Message}");
        }

        return (null, 0, 0);
    }

    private static async Task<WriteableBitmap?> DecodeBytesToWriteableBitmapAsync(byte[] bytes, int maxEdge = 2048)
    {
        var decoded = await Task.Run(() =>
        {
            try
            {
                using var codec = SKCodec.Create(new MemoryStream(bytes));
                if (codec == null) return ((int W, int H, byte[] Pixels)?)null;
                var info = codec.Info;
                if (info.Width <= 0 || info.Height <= 0) return null;

                using var rawBmp = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                var res = codec.GetPixels(rawBmp.Info, rawBmp.GetPixels());
                if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
                    return null;

                var cap = maxEdge > 0 ? Math.Min(maxEdge, 2048) : 2048;
                SKBitmap target = rawBmp;
                SKBitmap? scaled = null;
                if (rawBmp.Width > cap || rawBmp.Height > cap)
                {
                    var scale = Math.Min((double)cap / rawBmp.Width, (double)cap / rawBmp.Height);
                    var tw = Math.Max(1, (int)Math.Round(rawBmp.Width * scale));
                    var th = Math.Max(1, (int)Math.Round(rawBmp.Height * scale));
                    scaled = rawBmp.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (scaled != null) target = scaled;
                }

                try
                {
                    var byteLen = target.Width * target.Height * 4;
                    var px = new byte[byteLen];
                    Marshal.Copy(target.GetPixels(), px, 0, byteLen);
                    return (target.Width, target.Height, px);
                }
                finally
                {
                    scaled?.Dispose();
                }
            }
            catch
            {
                return null;
            }
        });

        if (decoded == null) return null;
        var (w, h, px) = decoded.Value;
        var wb = new WriteableBitmap(w, h);
        using (var s = wb.PixelBuffer.AsStream())
        {
            s.Write(px, 0, px.Length);
        }
        wb.Invalidate();
        return wb;
    }

    private static Task<byte[]?> ReadFileBytesOffUiAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<byte[]?>(null);
        return Task.Run(() =>
        {
            try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
            catch { return null; }
        });
    }

    public static async Task<string?> RecoverFailedLocalImageAsync(string rawUrl, string? failedLocalPath, int decodeWidth = 0)
    {
        try
        {
            if (!string.IsNullOrEmpty(failedLocalPath))
                TryDeleteCachedFile(failedLocalPath);

            var compatUrl = NormalizeBiliImageUrlCompatible(rawUrl, decodeWidth);
            var fallback = BiliImageUrlHelper.BuildCompatibleFallbackUrl(compatUrl, decodeWidth);
            var nextUrl = !string.IsNullOrWhiteSpace(compatUrl) ? compatUrl : fallback;
            if (string.IsNullOrWhiteSpace(nextUrl)) return null;

            var recovered = await EnsureCachedAsync(nextUrl, decodeWidth);
            if (!string.IsNullOrEmpty(recovered)) return recovered;
            if (!string.IsNullOrWhiteSpace(fallback) && !string.Equals(fallback, nextUrl, StringComparison.OrdinalIgnoreCase))
                return await EnsureCachedAsync(fallback, decodeWidth);
            return null;
        }
        catch { return null; }
    }

    private static string ResolveCacheDir()
    {
        if (!string.IsNullOrEmpty(AppPaths.CacheRoot))
            return AppPaths.CacheDir;
        var baseDir = string.IsNullOrEmpty(AppPaths.DataDir) ? Path.GetTempPath() : AppPaths.DataDir;
        return Path.Combine(baseDir, "imgcache");
    }

    private static bool IsInsideCacheDir(string path)
    {
        try
        {
            var cacheDir = Path.GetFullPath(ResolveCacheDir())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.StartsWith(cacheDir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void TryDeleteCachedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsInsideCacheDir(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool IsUsableCachedFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 64) return false;
            var fmt = BiliImageUrlHelper.DetectFileFormat(filePath);
            if (BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
                return true;
            TryDeleteCachedFile(filePath);
            return false;
        }
        catch { return false; }
    }

    private static string? TryGetCachedLocalPath(string url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (File.Exists(url)) return url;
            var filePath = ResolveCacheFilePath(url);
            return IsUsableCachedFile(filePath) ? filePath : null;
        }
        catch { return null; }
    }

    private static string ResolveCacheFilePath(string url)
    {
        var cacheDir = ResolveCacheDir();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()[..24];
        var ext = BiliImageUrlHelper.ResolveCacheExtension(url);
        return Path.Combine(cacheDir, hash + ext);
    }

    private static void ApplySource(DependencyObject d, ImageSource? src)
    {
        if (d is Image img)
            img.Source = src;
        else if (d is ImageBrush brush)
            brush.ImageSource = src;
        else if (d is Border border)
            border.Background = src == null
                ? (Application.Current.Resources["BiliPlaceholderBrush"] as Brush)
                : new ImageBrush { ImageSource = src, Stretch = Stretch.UniformToFill };
    }

    public static string NormalizeBiliImageUrl(string url, int decodeWidth) =>
        BiliImageUrlHelper.NormalizeImageUrl(url, decodeWidth, allowWebp: SupportsWebp, allowAvif: SupportsAvif);

    public static string NormalizeBiliImageUrlCompatible(string url, int decodeWidth) =>
        BiliImageUrlHelper.NormalizeImageUrl(url, decodeWidth, allowWebp: false, allowAvif: false);

    public static Task<string?> EnsureCachedAsync(string url) => EnsureCachedAsync(url, decodeWidth: 0);

    public static async Task<string?> EnsureCachedAsync(string url, int decodeWidth)
    {
        var payload = await EnsureCachedPayloadAsync(url, decodeWidth).ConfigureAwait(false);
        return payload?.LocalPath;
    }

    internal static async Task<CachedImagePayload?> EnsureCachedPayloadAsync(string url, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (File.Exists(url))
            return new CachedImagePayload(url, null, BiliImageUrlHelper.DetectFileFormat(url));

        var filePath = ResolveCacheFilePath(url);
        if (IsUsableCachedFile(filePath))
            return new CachedImagePayload(filePath, null, BiliImageUrlHelper.DetectFileFormat(filePath));

        if (MemoryFallbackCache.TryGetValue(url, out var memBytes))
            return new CachedImagePayload(null, memBytes, BiliImageUrlHelper.DetectFormat(memBytes));

        var task = InFlight.GetOrAdd(url, _ => DownloadToCacheAsync(url, filePath, decodeWidth));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, Task<CachedImagePayload?>>(url, task));
        }
    }

    private static async Task<CachedImagePayload?> DownloadToCacheAsync(string url, string filePath, int decodeWidth)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var tmp = AtomicFile.BuildTempPath(filePath);
        try
        {
            if (IsUsableCachedFile(filePath))
                return new CachedImagePayload(filePath, null, BiliImageUrlHelper.DetectFileFormat(filePath));

            var bytes = await DownloadImageBytesAsync(url).ConfigureAwait(false);
            if (bytes == null) return null;

            var fmt = BiliImageUrlHelper.DetectFormat(bytes);
            if (!BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
            {
                if (fmt is ImageBytesFormat.Webp or ImageBytesFormat.Avif)
                {
                    var fallbackUrl = BiliImageUrlHelper.BuildCompatibleFallbackUrl(url, decodeWidth);
                    if (!string.IsNullOrEmpty(fallbackUrl) &&
                        !string.Equals(fallbackUrl, url, StringComparison.OrdinalIgnoreCase))
                    {
                        var fallbackBytes = await DownloadImageBytesAsync(fallbackUrl).ConfigureAwait(false);
                        if (fallbackBytes != null)
                        {
                            var fallbackFmt = BiliImageUrlHelper.DetectFormat(fallbackBytes);
                            if (BiliImageUrlHelper.IsSupportedFormat(fallbackFmt, SupportsWebp, SupportsAvif))
                            {
                                bytes = fallbackBytes;
                                fmt = fallbackFmt;
                            }
                        }
                    }
                }

                if (!BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
                {
                    Interlocked.Increment(ref _decodeFailCount);
                    RecordFailure("magic", url, $"unsupported format={fmt}, len={bytes.Length}");
                    return null;
                }
            }

            try
            {
                var cacheDir = Path.GetDirectoryName(filePath)!;
                Directory.CreateDirectory(cacheDir);
                await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
                File.Move(tmp, filePath, overwrite: true);
                MaybePruneDiskCacheInBackground(cacheDir);
                return new CachedImagePayload(filePath, null, fmt);
            }
            catch (Exception diskEx)
            {
                Interlocked.Increment(ref _diskFailCount);
                RecordFailure("disk", url, $"{diskEx.GetType().Name}: {diskEx.Message}");
                StoreMemoryFallback(url, bytes);
                return new CachedImagePayload(null, bytes, fmt);
            }
        }
        catch (Exception ex)
        {
            RecordFailure("download", url, $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            AtomicFile.TryDelete(tmp);
            Gate.Release();
        }
    }

    private static void StoreMemoryFallback(string url, byte[] bytes)
    {
        if (bytes.Length > 4 * 1024 * 1024) return;
        while ((MemoryFallbackCache.Count >= MaxMemoryFallbackEntries
                || Interlocked.Read(ref _memoryFallbackBytes) + bytes.Length > MaxMemoryFallbackTotalBytes)
               && MemoryFallbackOrder.TryDequeue(out var oldest))
        {
            if (MemoryFallbackCache.TryRemove(oldest, out var removed))
                Interlocked.Add(ref _memoryFallbackBytes, -removed.Length);
        }
        if (MemoryFallbackCache.TryGetValue(url, out var prev))
            Interlocked.Add(ref _memoryFallbackBytes, -prev.Length);
        else
            MemoryFallbackOrder.Enqueue(url);
        MemoryFallbackCache[url] = bytes;
        Interlocked.Add(ref _memoryFallbackBytes, bytes.Length);
    }

    private static bool IsSystemProxyActiveFor(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(uri)) return false;
            var proxyUri = proxy.GetProxy(uri);
            return proxyUri != null && !proxyUri.Equals(uri);
        }
        catch { return false; }
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(string url)
    {
        string? lastFail = null;
        var isBfs = BiliImageUrlHelper.IsBiliBfsUrl(url);

        if (isBfs && Environment.TickCount64 < Volatile.Read(ref _directDohPreferredUntilTicks))
        {
            var (fastBytes, fastNotFound, fastErr) = await TryFetchOnceAsync(DirectDohHttp.Value, url, forceHttp11: false).ConfigureAwait(false);
            if (fastBytes != null) { Interlocked.Increment(ref _dohRecoveryCount); return fastBytes; }
            if (fastNotFound) return null;
            lastFail = fastErr;
        }

        var (bytes0, hardNotFound, err0) = await TryFetchOnceAsync(Http, url, forceHttp11: false).ConfigureAwait(false);
        if (bytes0 != null) return bytes0;
        if (hardNotFound) return null;
        lastFail = err0;

        try { await Task.Delay(100).ConfigureAwait(false); } catch { }

        var (bytes1, hardNotFound1, err1) = await TryFetchOnceAsync(FallbackHttp.Value, url, forceHttp11: true).ConfigureAwait(false);
        if (bytes1 != null) return bytes1;
        if (hardNotFound1) return null;
        if (!string.IsNullOrEmpty(err1)) lastFail = err1;

        if (IsSystemProxyActiveFor(url))
        {
            var (bytes2, hardNotFound2, err2) = await TryFetchOnceAsync(NoProxyHttp.Value, url, forceHttp11: true).ConfigureAwait(false);
            if (bytes2 != null) { Interlocked.Increment(ref _noProxyRecoveryCount); return bytes2; }
            if (hardNotFound2) return null;
            if (!string.IsNullOrEmpty(err2)) lastFail = err2;
        }

        if (isBfs)
        {
            var (bytes3, hardNotFound3, err3) = await TryFetchOnceAsync(DirectDohHttp.Value, url, forceHttp11: false).ConfigureAwait(false);
            if (bytes3 != null)
            {
                Volatile.Write(ref _directDohPreferredUntilTicks, Environment.TickCount64 + DirectDohPromoteDurationMs);
                Interlocked.Increment(ref _dohRecoveryCount);
                return bytes3;
            }
            if (hardNotFound3) return null;
            if (!string.IsNullOrEmpty(err3)) lastFail = err3;
        }

        Interlocked.Increment(ref _networkFailCount);
        RecordFailure("net", url, lastFail ?? "download failed");
        return null;
    }

    private static async Task<(byte[]? Bytes, bool HardNotFound, string? Error)> TryFetchOnceAsync(
        HttpClient client, string url, bool forceHttp11)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (forceHttp11)
            {
                req.Version = HttpVersion.Version11;
                req.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) return (null, true, "HTTP 404");
            if (!resp.IsSuccessStatusCode) return (null, false, $"HTTP {(int)resp.StatusCode}");

            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return bytes.Length >= 32 ? (bytes, false, null) : (null, false, $"body too small ({bytes.Length}B)");
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException != null ? $" -> {ex.InnerException.GetType().Name}: {ex.InnerException.Message}" : "";
            return (null, false, $"{ex.GetType().Name}: {ex.Message}{inner}");
        }
    }

    private static void MaybePruneDiskCacheInBackground(string cacheDir)
    {
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastPruneTicks);
        if (now - prev < 10 * 60 * 1000) return;
        if (Interlocked.CompareExchange(ref _lastPruneTicks, now, prev) != prev) return;

        _ = Task.Run(() =>
        {
            try
            {
                var di = new DirectoryInfo(cacheDir);
                if (!di.Exists) return;
                var files = di.GetFiles("*", SearchOption.TopDirectoryOnly);
                long total = 0;
                foreach (var f in files) total += f.Length;
                if (total <= MaxDiskCacheBytes) return;

                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                var target = (long)(MaxDiskCacheBytes * 0.8);
                foreach (var f in files)
                {
                    if (total <= target) break;
                    try { var len = f.Length; f.Delete(); total -= len; } catch { }
                }
            }
            catch { }
        });
    }

    public static async Task<(bool ok, string? savedPath, string? err)> SaveImageToPicturesAsync(string? url, string prefix = "BiliTouch")
    {
        if (string.IsNullOrWhiteSpace(url)) return (false, null, "图片地址为空");
        try
        {
            var normalized = NormalizeBiliImageUrl(url, decodeWidth: 0);
            var payload = await EnsureCachedPayloadAsync(normalized, decodeWidth: 0).ConfigureAwait(false);
            if (payload == null) return (false, null, "图片下载失败");

            var picDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "BiliTouch");
            Directory.CreateDirectory(picDir);
            var fmt = payload.Format != ImageBytesFormat.Unknown
                ? payload.Format
                : (!string.IsNullOrEmpty(payload.LocalPath) ? BiliImageUrlHelper.DetectFileFormat(payload.LocalPath) : ImageBytesFormat.Unknown);
            var ext = fmt != ImageBytesFormat.Unknown
                ? BiliImageUrlHelper.ExtensionForFormat(fmt)
                : (!string.IsNullOrEmpty(payload.LocalPath) ? Path.GetExtension(payload.LocalPath) : ".jpg");
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";
            var safePrefix = string.Concat(prefix.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
            if (string.IsNullOrWhiteSpace(safePrefix)) safePrefix = "BiliTouch";
            var dest = Path.Combine(picDir, $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}");
            if (!string.IsNullOrEmpty(payload.LocalPath) && File.Exists(payload.LocalPath))
                File.Copy(payload.LocalPath, dest, overwrite: true);
            else if (payload.Bytes != null)
                await File.WriteAllBytesAsync(dest, payload.Bytes).ConfigureAwait(false);
            else
                return (false, null, "图片数据不可用");
            return (true, dest, null);
        }
        catch (Exception ex) { return (false, null, ex.Message); }
    }

    public static (int Count, long Bytes) GetStats()
    {
        try
        {
            var dir = ResolveCacheDir();
            if (!Directory.Exists(dir)) return (0, 0);
            var count = 0;
            long bytes = 0;
            foreach (var f in new DirectoryInfo(dir).GetFiles("*", SearchOption.TopDirectoryOnly))
            {
                count++;
                bytes += f.Length;
            }
            return (count, bytes);
        }
        catch { return (0, 0); }
    }

    public static long ClearAll()
    {
        TrimMemoryCache();
        try
        {
            var dir = ResolveCacheDir();
            if (!Directory.Exists(dir)) return 0;
            long freed = 0;
            foreach (var f in new DirectoryInfo(dir).GetFiles("*", SearchOption.TopDirectoryOnly))
            {
                var len = f.Length;
                try { f.Delete(); freed += len; } catch { }
            }
            return freed;
        }
        catch { return 0; }
    }
}
