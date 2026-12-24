using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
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
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 高速磁盘+内存异步图片加载器：
///   · 复用 %LocalAppData%\BiliTouch\imgcache\ 磁盘缓存；若磁盘写入被安全软件/权限拦截，自动降级为有界内存字节渲染；
///   · Win10 全系（含 LTSC 2021 Build 19044）默认关闭 WebP/AVIF，全站改用原生内置 WIC 的 @480w.jpg / @160w.png；
///     Win11+ 通过系统 WIC 枚举器 + VP8L 无损 &amp; VP8 有损双模像素级实证解码确认后才启用 WebP；
///   · 取消触发 WinUI 3 Win10 已知回归的 DecodePixelType.Logical，已由 BFS 缩略的图片走与本地皮肤图完全一致的原生解码路径；
///   · 下载层具备「主通道 -> 干净 HTTP/1.1 回退通道 -> 系统代理故障时直连兜底」三级容错；
///   · 解码层具备「UriSource 原生 -> InMemoryRandomAccessStream SetSourceAsync -> BitmapDecoder(DoNotColorManage) WriteableBitmap」三级自愈；
///   · 限频记录结构化失败诊断到 winui-errors.txt 并接入「网络环境诊断」。
/// </summary>
public static class WinUiImageCache
{
    private static readonly Guid WicWebpDecoderClsid = new("7693E886-51C9-4070-8419-9F70738EC8FA");

    private static readonly HttpClient Http = CreatePrimaryHttpClient();
    private static readonly Lazy<HttpClient> FallbackHttp = new(CreateFallbackHttpClient);
    private static readonly Lazy<HttpClient> NoProxyHttp = new(CreateNoProxyHttpClient);
    private static readonly Lazy<HttpClient> DirectDohHttp = new(CreateDirectDohHttpClient);

    private static long _directDohPreferredUntilTicks;
    private const long DirectDohPromoteDurationMs = 5 * 60 * 1000;

    private readonly record struct FetchResult(CachedImagePayload? Payload, string? Diagnostic);
    private static readonly ConcurrentDictionary<string, Lazy<Task<FetchResult>>> InFlight = new();
    private static readonly ConcurrentDictionary<string, byte[]> MemoryFallbackCache = new();
    private const int MaxMemoryFallbackEntries = 96;
    private const long MaxFallbackBytes = 24L * 1024 * 1024;
    private static readonly object FallbackGate = new();

    private static readonly SemaphoreSlim Gate = new(10);
    private static readonly ConditionalWeakTable<DependencyObject, LoadToken> Tokens = new();

    private static readonly object CodecProbeLock = new();
    private static int _webpSupportState = -1; // -1 = 未探测, 0 = 不支持, 1 = 支持
    private static int _avifSupportState = -1; // -1 = 未探测, 0 = 不支持, 1 = 支持
    private static string _webpStateReason = "未探测";

    // 运行期诊断计数（接入 NetworkDiagnosticService & 限频错误日志）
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

    internal sealed record CachedImagePayload(string? LocalPath, byte[]? Bytes, ImageBytesFormat Format)
    {
        internal bool DiskHit { get; init; }
    }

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
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/gif,image/*,*/*;q=0.8");
    }

    /// <summary>当前系统 WIC 是否可正常解码 WebP（Win10 全系含 LTSC 2021 默认为 false）。</summary>
    public static bool SupportsWebp
    {
        get
        {
            var state = Volatile.Read(ref _webpSupportState);
            if (state >= 0) return state == 1;
            EnsureCodecSupportDetected();
            return Volatile.Read(ref _webpSupportState) == 1;
        }
    }

    /// <summary>当前系统 WIC 是否可正常解码 AVIF。</summary>
    public static bool SupportsAvif
    {
        get
        {
            var state = Volatile.Read(ref _avifSupportState);
            if (state >= 0) return state == 1;
            EnsureCodecSupportDetected();
            return Volatile.Read(ref _avifSupportState) == 1;
        }
    }

    /// <summary>运行期一旦发现任何 WebP 文件解码失败，立即熔断全局状态，后续全站请求改走原生 JPEG/PNG。</summary>
    public static void MarkWebpUnsupported()
    {
        Volatile.Write(ref _webpSupportState, 0);
        _webpStateReason = "运行期解码失败已熔断";
    }

    /// <summary>运行期一旦发现任何 AVIF 文件解码失败，立即熔断全局状态。</summary>
    public static void MarkAvifUnsupported() => Volatile.Write(ref _avifSupportState, 0);

    /// <summary>返回当前进程图片缓存与解码健康摘要，供「网络环境诊断」展示。</summary>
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
            sb.Append($" · 回退(流={streamFb}/像素={wbFb})");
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
        var summary = $"[{stage}] {detail}";
        _lastErrorSummary = stage; // 报告不包含异常正文中的路径、地址或参数。
        if (Interlocked.Increment(ref _reportedErrorCount) <= MaxReportedErrorsPerSession)
        {
            CoreHost.ReportError(new InvalidOperationException($"[ImageCache:{stage}] {detail} | url={shortUrl}"));
        }
    }

    private static void EnsureCodecSupportDetected()
    {
        lock (CodecProbeLock)
        {
            if (_webpSupportState >= 0 && _avifSupportState >= 0) return;

            var forceDisable = Environment.GetEnvironmentVariable("BILITOUCH_DISABLE_WEBP");
            if (string.Equals(forceDisable, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(forceDisable, "true", StringComparison.OrdinalIgnoreCase))
            {
                _webpStateReason = "环境变量强制禁用";
                Volatile.Write(ref _webpSupportState, 0);
                Volatile.Write(ref _avifSupportState, 0);
                return;
            }

            // Win10 全系（Build < 22000，含 LTSC 2021 19044 / 22H2 19045）直接走原生 JPEG/PNG，
            // 彻底规避精简版系统缺失或半残 WebP 扩展（如仅解析头但无法像素解码）引发的全站封面空白。
            var osBuild = Environment.OSVersion.Version.Build;
            if (BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(osBuild))
            {
                _webpStateReason = $"Win10兼容模式 build {osBuild}";
                Volatile.Write(ref _webpSupportState, 0);
                Volatile.Write(ref _avifSupportState, 0);
                return;
            }

            var hasWebp = false;
            var hasAvif = false;
            try
            {
                var decoders = BitmapDecoder.GetDecoderInformationEnumerator();
                if (decoders != null)
                {
                    foreach (var info in decoders)
                    {
                        if (info == null) continue;
                        if (info.CodecId == WicWebpDecoderClsid)
                            hasWebp = true;

                        if (info.FileExtensions != null)
                        {
                            foreach (var ext in info.FileExtensions)
                            {
                                if (string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase)) hasWebp = true;
                                else if (string.Equals(ext, ".avif", StringComparison.OrdinalIgnoreCase)) hasAvif = true;
                            }
                        }

                        if (info.MimeTypes != null)
                        {
                            foreach (var mime in info.MimeTypes)
                            {
                                if (string.Equals(mime, "image/webp", StringComparison.OrdinalIgnoreCase)) hasWebp = true;
                                else if (string.Equals(mime, "image/avif", StringComparison.OrdinalIgnoreCase)) hasAvif = true;
                            }
                        }
                    }
                }
            }
            catch
            {
                hasWebp = false;
                hasAvif = false;
            }

            // Win11+：用 VP8L 无损（1×1）与 VP8 有损（2×2）双样本在线程池实证像素解码，防止假阳性。
            if (hasWebp)
            {
                hasWebp = ProbeMinimalWebpDecode();
                _webpStateReason = hasWebp ? $"WIC双模验证通过 build {osBuild}" : $"WIC实证解码未通过 build {osBuild}";
            }
            else
            {
                _webpStateReason = $"未检出WIC WebP解码器 build {osBuild}";
            }

            Volatile.Write(ref _webpSupportState, hasWebp ? 1 : 0);
            Volatile.Write(ref _avifSupportState, hasAvif ? 1 : 0);
        }
    }

    private static bool ProbeMinimalWebpDecode()
    {
        try
        {
            var probeTask = Task.Run(async () =>
            {
                var losslessOk = await ProbeSingleWebpSampleAsync(BiliImageUrlHelper.MinimalValidWebpBytes.ToArray(), 1, 1).ConfigureAwait(false);
                if (!losslessOk) return false;
                return await ProbeSingleWebpSampleAsync(BiliImageUrlHelper.MinimalValidLossyWebpBytes.ToArray(), 2, 2).ConfigureAwait(false);
            });
            return probeTask.Wait(800) && probeTask.Result;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ProbeSingleWebpSampleAsync(byte[] sample, uint expectedW, uint expectedH)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(sample.AsBuffer()).AsTask().ConfigureAwait(false);
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
            if (decoder.PixelWidth != expectedW || decoder.PixelHeight != expectedH)
                return false;
            var pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            var raw = pixels.DetachPixelData();
            return raw.Length == expectedW * expectedH * 4;
        }
        catch
        {
            return false;
        }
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

            // 文件查询、文件头识别及下载共用一次后台任务，滚动期间不在 UI 线程打开磁盘缓存。
            if (!ignoreImageCache) ApplySource(d, null);
            var payload = await EnsureCachedPayloadAsync(targetUrl, decodeW);

            // 防止容器虚拟化复用后或窗口已关闭时把旧图贴到新条目上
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

            // 若磁盘写入失败仅剩内存字节，直接进入内存流/像素解码通道（绝不因磁盘故障白屏）
            if (string.IsNullOrEmpty(payload.LocalPath))
            {
                if (payload.Bytes != null)
                {
                    await BindFromBytesFallbackAsync(d, raw, decodeW, token, gen, targetUrl, null, payload.Bytes, allowUrlFallback);
                }
                else
                {
                    ApplySource(d, null);
                }
                return;
            }

            var localPath = payload.LocalPath;
            var detectedFmt = payload.Format;
            var isGif = detectedFmt == ImageBytesFormat.Gif || localPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

            // 与已验证在 Win10 LTSC 2021 正常工作的本地皮肤图路径保持一致：
            // 不再设置 DecodePixelType.Logical；对已由 BFS 服务端缩略的小图（@480w/@160w）也不再强行传递 DecodePixelWidth。
            var needDecodeW = !isGif && decodeW > 0 && !BiliImageUrlHelper.IsServerDownscaledBfsUrl(targetUrl);
            var bmp = new BitmapImage
            {
                DecodePixelWidth = needDecodeW ? decodeW : 0,
                CreateOptions = ignoreImageCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
            };

            var recoveryStarted = 0;
            void TriggerRecovery(string errMsg)
            {
                if (token.Generation != gen || Interlocked.Exchange(ref recoveryStarted, 1) != 0) return;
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

            var fmt = knownBytes != null
                ? BiliImageUrlHelper.DetectFormat(knownBytes)
                : BiliImageUrlHelper.DetectFileFormat(failedLocalPath);

            // 1) 若文件实际是 WebP / AVIF：熔断全局标志、删坏缓存，并改拉原生 JPEG/PNG
            if (fmt == ImageBytesFormat.Webp || failedLocalPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                MarkWebpUnsupported();
                TryDeleteCachedFile(failedLocalPath);
                if (allowUrlFallback)
                {
                    var compatUrl = ResolveNextCompatibleUrl(raw, failedUrl, decodeW);
                    if (!string.IsNullOrWhiteSpace(compatUrl))
                    {
                        await LoadIntoTargetAsync(d, raw, decodeW, token, gen, compatUrl, allowUrlFallback: false, ignoreImageCache: true);
                        return;
                    }
                }
            }
            else if (fmt == ImageBytesFormat.Avif || failedLocalPath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
            {
                MarkAvifUnsupported();
                TryDeleteCachedFile(failedLocalPath);
                if (allowUrlFallback)
                {
                    var compatUrl = ResolveNextCompatibleUrl(raw, failedUrl, decodeW);
                    if (!string.IsNullOrWhiteSpace(compatUrl))
                    {
                        await LoadIntoTargetAsync(d, raw, decodeW, token, gen, compatUrl, allowUrlFallback: false, ignoreImageCache: true);
                        return;
                    }
                }
            }

            // 2) 文件本身已是原生 JPEG/PNG/GIF/BMP，但 UriSource 解码失败（如 Win10 文件 URI / ICC 色彩配置 / 缩放管线异常）：
            //    依次尝试 Tier 2（纯内存流 SetSourceAsync）与 Tier 3（BitmapDecoder DoNotColorManage -> WriteableBitmap）。
            var bytes = knownBytes ?? await ReadFileBytesOffUiAsync(failedLocalPath);
            if (token.Generation != gen || GetUrl(d) != raw) return;
            if (bytes is { Length: >= 32 })
            {
                var bound = await BindFromBytesFallbackAsync(d, raw, decodeW, token, gen, failedUrl, failedLocalPath, bytes, allowUrlFallback: false);
                if (bound) return;
            }

            // 3) 缓存文件本身已截断/损坏：清理后尝试回退到备用 URL 重新下载
            TryDeleteCachedFile(failedLocalPath);
            if (allowUrlFallback)
            {
                var fallbackUrl = ResolveNextCompatibleUrl(raw, failedUrl, decodeW);
                if (!string.IsNullOrWhiteSpace(fallbackUrl))
                {
                    await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowUrlFallback: false, ignoreImageCache: true);
                }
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
        // Tier 2: 通过 InMemoryRandomAccessStream 直接 SetSourceAsync（绕开 file:/// URI 装载与 DecodePixelWidth）
        try
        {
            var bmp = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache };
            using (var ras = new InMemoryRandomAccessStream())
            {
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);
                await bmp.SetSourceAsync(ras);
            }
            if (token.Generation != gen || GetUrl(d) != raw) return true;
            if (bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                Interlocked.Increment(ref _streamFallbackCount);
                Interlocked.Increment(ref _loadedCount);
                ApplySource(d, bmp);
                return true;
            }
        }
        catch (Exception ex)
        {
            RecordFailure("decode-stream", url, $"{ex.GetType().Name}: {ex.Message}");
        }

        if (token.Generation != gen || GetUrl(d) != raw) return true;

        // Tier 3: Windows.Graphics.Imaging.BitmapDecoder (DoNotColorManage) -> WriteableBitmap
        // 与 SkinGlyphControl 同源，彻底绕开 XAML BitmapImage 解码器与损坏的显示器 ICC 色彩配置文件。
        try
        {
            var wb = await DecodeBytesToWriteableBitmapAsync(bytes);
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
            RecordFailure("decode-wb", url, $"{ex.GetType().Name}: {ex.Message}");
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

    // 仅复用本 UI 线程解码过的静态 BFS 小图。不会跨 Dispatcher 传递 XAML 对象。
    private sealed class CoverPool(int generation)
    {
        internal readonly int Generation = generation;
        private readonly Dictionary<string, LinkedListNode<(string Url, ImageSource Image, long Bytes)>> _index = new();
        private readonly LinkedList<(string Url, ImageSource Image, long Bytes)> _lru = new();
        private long _bytes;

        private readonly Dictionary<string, Task<(ImageSource? Source, int PixelWidth, int PixelHeight)>> _decoding = new();

        internal async Task<ImageSource?> DecodeAsync(string key, CachedImagePayload payload, Action<string> report)
        {
            // 下载与磁盘读取已共享。解码也只在同一 UI 线程共享，调用方仍各自检查卡片代次。
            if (_decoding.TryGetValue(key, out var pending))
            {
                var shared = (await pending).Source;
                if (shared is not BitmapImage { IsAnimatedBitmap: true })
                {
                    if (shared == null) report("共享缩略图解码失败");
                    return shared;
                }
                return (await TryCreateFallbackSourceAsync(payload.LocalPath, payload.Bytes, 0, report)).Source;
            }
            pending = TryCreateFallbackSourceAsync(payload.LocalPath, payload.Bytes, 0, report);
            _decoding.Add(key, pending);
            try { return (await pending).Source; }
            finally { _decoding.Remove(key); }
        }

        internal ImageSource? Find(string url)
        {
            if (!_index.TryGetValue(url, out var node)) return null;
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Image;
        }

        internal void Keep(string url, ImageSource source)
        {
            if (source is not BitmapSource image || image is BitmapImage { IsAnimatedBitmap: true }) return;
            long bytes = 4L * image.PixelWidth * image.PixelHeight;
            if (bytes is <= 0 or > 2 * 1024 * 1024 || _index.ContainsKey(url)) return;
            _index.Add(url, _lru.AddFirst((url, source, bytes)));
            _bytes += bytes;
            while (_bytes > 16 * 1024 * 1024 || _index.Count > 48)
            {
                var last = _lru.Last!.Value;
                _bytes -= last.Bytes;
                _index.Remove(last.Url);
                _lru.RemoveLast();
            }
        }
    }
    [ThreadStatic] private static CoverPool? _covers;
    private static int _coverGeneration;

    internal static ImageSource? FindDecodedCover(string raw) =>
        _covers is { } pool && pool.Generation == Volatile.Read(ref _coverGeneration) ? pool.Find(raw) : null;

    // 视频墙高频复用容器。不向 Image 交付仍在等待 file URI 解码的空 BitmapImage。
    internal static async Task<ImageSource?> LoadVideoCoverAsync(string raw, Func<bool> current, CoverDiagnostics.Load? trace)
    {
        const int width = 480;
        int epoch = Volatile.Read(ref _coverGeneration);
        if (_covers?.Generation != epoch) _covers = new CoverPool(epoch);
        var pool = _covers;
        if (!current()) return null;
        if (pool.Find(raw) is { } ready) return ready;
        var initial = NormalizeBiliImageUrl(raw, width);
        var url = initial;
        // 服务端缩略图 → 兼容 JPEG/PNG → 原地址。相同地址不重复请求。
        for (int attempt = 0; attempt < 3 && current() && !string.IsNullOrWhiteSpace(url); attempt++)
        {
            try
            {
                var variant = url.Contains('@') ? "缩略图" : "原图";
                if (trace != null) trace.Stage = variant + "缓存或下载";
                void Report(string reason) => trace?.Note(variant + " " + reason);
                var payload = await EnsureCachedPayloadAsync(url, width, Report);
                if (!current()) return null;
                if (payload != null)
                {
                    var location = payload.DiskHit || payload.Bytes == null ? "磁盘缓存" : "内存";
                    if (trace != null) trace.Stage = $"{variant} {location} {payload.Format} 解码";
                    void DecodeError(string reason) => Report($"{location} {payload.Format} {reason}");
                    if (pool.Find(raw) is { } loaded) return loaded;
                    bool scaled = BiliImageUrlHelper.IsServerDownscaledBfsUrl(url);
                    var source = scaled && payload.Format is ImageBytesFormat.Jpeg or ImageBytesFormat.Webp or ImageBytesFormat.Png
                        ? await pool.DecodeAsync(url, payload, DecodeError)
                        : (await TryCreateFallbackSourceAsync(payload.LocalPath, payload.Bytes, scaled ? 0 : width, DecodeError)).Source;
                    if (!current()) return null;
                    if (source != null)
                    {
                        if (payload.Format is ImageBytesFormat.Jpeg or ImageBytesFormat.Webp or ImageBytesFormat.Png &&
                            BiliImageUrlHelper.IsServerDownscaledBfsUrl(initial))
                            pool.Keep(raw, source);
                        return source;
                    }
                    Interlocked.Increment(ref _decodeFailCount);
                    if (payload.LocalPath != null && BiliImageUrlHelper.IsBiliBfsUrl(url))
                        TryDeleteCachedFile(payload.LocalPath);
                    MemoryFallbackCache.TryRemove(url, out _);
                }
            }
            catch (Exception ex)
            {
                trace?.Note($"{trace.Stage} {CoverDiagnostics.Reason(ex)}");
                RecordFailure("cover", url, ex.Message);
            }
            var next = BiliImageUrlHelper.BuildCompatibleFallbackUrl(url, width);
            if (string.IsNullOrEmpty(next) || next.Equals(url, StringComparison.OrdinalIgnoreCase) ||
                next.Equals(initial, StringComparison.OrdinalIgnoreCase)) break;
            url = next;
        }
        return null;
    }

    /// <summary>
    /// 供大图画廊等独立控件在 UriSource 失败或磁盘不可写时复用 Tier 2（内存流）与 Tier 3（WriteableBitmap）解码回退。
    /// </summary>
    internal static async Task<(ImageSource? Source, int PixelWidth, int PixelHeight)> TryCreateFallbackSourceAsync(
        string? localPath,
        byte[]? rawBytes, int decodeWidth = 0, Action<string>? report = null)
    {
        var bytes = rawBytes ?? (!string.IsNullOrEmpty(localPath) ? await ReadFileBytesOffUiAsync(localPath, report) : null);
        if (bytes is not { Length: >= 32 })
        {
            report?.Invoke(bytes == null ? "缓存文件不可读" : $"数据截断 {bytes.Length}B");
            return (null, 0, 0);
        }

        try
        {
            var bmp = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache, DecodePixelWidth = decodeWidth };
            using (var ras = new InMemoryRandomAccessStream())
            {
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);
                await bmp.SetSourceAsync(ras);
            }
            if (bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                Interlocked.Increment(ref _streamFallbackCount);
                Interlocked.Increment(ref _loadedCount);
                return (bmp, bmp.PixelWidth, bmp.PixelHeight);
            }
            report?.Invoke("流解码尺寸为零");
        }
        catch (Exception ex)
        {
            report?.Invoke($"流解码 {bytes.Length}B {CoverDiagnostics.Reason(ex)}");
            RecordFailure("gallery-stream", localPath ?? "mem", $"{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var wb = await DecodeBytesToWriteableBitmapAsync(bytes, report);
            if (wb != null)
            {
                Interlocked.Increment(ref _writeableFallbackCount);
                Interlocked.Increment(ref _loadedCount);
                return (wb, wb.PixelWidth, wb.PixelHeight);
            }
        }
        catch (Exception ex)
        {
            report?.Invoke("像素转换 " + CoverDiagnostics.Reason(ex));
            RecordFailure("gallery-wb", localPath ?? "mem", $"{ex.GetType().Name}: {ex.Message}");
        }

        return (null, 0, 0);
    }

    private static async Task<WriteableBitmap?> DecodeBytesToWriteableBitmapAsync(byte[] bytes, Action<string>? report = null)
    {
        var decoded = await Task.Run(async () =>
        {
            try
            {
                using var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer()).AsTask().ConfigureAwait(false);
                ras.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                var rawW = decoder.PixelWidth;
                var rawH = decoder.PixelHeight;
                if (rawW == 0 || rawH == 0) { report?.Invoke("像素解码尺寸为零"); return ((int W, int H, byte[] Pixels)?)null; }

                var transform = new BitmapTransform();
                var scaledW = rawW;
                var scaledH = rawH;
                const uint maxEdge = 2048;
                if (rawW > maxEdge || rawH > maxEdge)
                {
                    var scale = Math.Min((double)maxEdge / rawW, (double)maxEdge / rawH);
                    scaledW = Math.Max(1u, (uint)Math.Round(rawW * scale));
                    scaledH = Math.Max(1u, (uint)Math.Round(rawH * scale));
                    transform.ScaledWidth = scaledW;
                    transform.ScaledHeight = scaledH;
                    transform.InterpolationMode = BitmapInterpolationMode.Fant;
                }

                var swapped = decoder.OrientedPixelWidth != rawW;
                var outW = (int)(swapped ? scaledH : scaledW);
                var outH = (int)(swapped ? scaledW : scaledH);

                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
                var pixels = pixelData.DetachPixelData();
                if (pixels.Length != outW * outH * 4)
                {
                    report?.Invoke("像素解码长度不匹配");
                    return null;
                }
                return (outW, outH, pixels);
            }
            catch (Exception ex)
            {
                report?.Invoke("像素解码 " + CoverDiagnostics.Reason(ex));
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

    private static Task<byte[]?> ReadFileBytesOffUiAsync(string? path, Action<string>? report = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<byte[]?>(null);
        return Task.Run(() =>
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                report?.Invoke("读缓存 " + CoverDiagnostics.Reason(ex));
                return null;
            }
        });
    }

    /// <summary>
    /// 供大图画廊等直接持有 BitmapImage 的组件在 ImageFailed 时做一次性兼容回退。
    /// </summary>
    public static async Task<string?> RecoverFailedLocalImageAsync(string rawUrl, string? failedLocalPath, int decodeWidth = 0)
    {
        try
        {
            if (!string.IsNullOrEmpty(failedLocalPath))
            {
                var fmt = BiliImageUrlHelper.DetectFileFormat(failedLocalPath);
                if (fmt == ImageBytesFormat.Webp || failedLocalPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                    MarkWebpUnsupported();
                else if (fmt == ImageBytesFormat.Avif || failedLocalPath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
                    MarkAvifUnsupported();

                TryDeleteCachedFile(failedLocalPath);
            }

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
        catch
        {
            return null;
        }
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
        catch
        {
            return false;
        }
    }

    private static void TryDeleteCachedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsInsideCacheDir(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool TryReadCachedFormat(string filePath, out ImageBytesFormat fmt, Action<string> note,
        bool readThumbnail, out byte[]? content)
    {
        content = null;
        fmt = ImageBytesFormat.Unknown;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return false;
            if (info.Length <= 64) { note($"缓存过短 {info.Length}B"); return false; }
            if (readThumbnail && info.Length <= 1024 * 1024)
                content = File.ReadAllBytes(filePath);
            fmt = content == null ? BiliImageUrlHelper.DetectFileFormat(filePath) : BiliImageUrlHelper.DetectFormat(content);
            if (BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
                return true;

            // 缓存文件损坏（如 HTML 错误页）或系统已不支持该编码（如旧 WebP 缓存）时安全清理并触发重拉
            note($"缓存格式不可用 {fmt}");
            TryDeleteCachedFile(filePath);
            return false;
        }
        catch (Exception ex)
        {
            note("检查缓存 " + CoverDiagnostics.Reason(ex));
            return false;
        }
    }

    internal static string ResolveCacheFilePath(string url)
    {
        var cacheDir = ResolveCacheDir();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()[..24];
        var ext = BiliImageUrlHelper.ResolveCacheExtension(url);
        return Path.Combine(cacheDir, hash + ext);
    }

    private static void ApplySource(DependencyObject d, ImageSource? src)
    {
        if (d is Image img)
        {
            img.Source = src;
        }
        else if (d is ImageBrush brush)
        {
            brush.ImageSource = src;
        }
        else if (d is Border border)
        {
            border.Background = src == null
                ? (Application.Current.Resources["BiliPlaceholderBrush"] as Brush)
                : new ImageBrush { ImageSource = src, Stretch = Stretch.UniformToFill };
        }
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

    internal static async Task<CachedImagePayload?> EnsureCachedPayloadAsync(string url, int decodeWidth, Action<string>? report = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (MemoryFallbackCache.TryGetValue(url, out var memBytes))
            return new CachedImagePayload(null, memBytes, BiliImageUrlHelper.DetectFormat(memBytes));

        // GetOrAdd 的工厂可并发运行多次。只启动字典实际选中的任务。
        // 原因与下载结果一起共享，不从全局「上一个错误」推断并发卡片的失败原因。
        bool readThumbnail = report != null;
        var pending = InFlight.GetOrAdd(url, key => new Lazy<Task<FetchResult>>(() => Task.Run(async () =>
        {
            if (File.Exists(key))
                return new FetchResult(new CachedImagePayload(key, null, BiliImageUrlHelper.DetectFileFormat(key)), null);
            var path = ResolveCacheFilePath(key);
            string? notes = null;
            void Note(string reason) => notes = notes == null ? reason : notes + " / " + reason;
            if (TryReadCachedFormat(path, out var format, Note, readThumbnail, out var content))
                return new FetchResult(new CachedImagePayload(path, content, format) { DiskHit = true }, null);
            var payload = await DownloadToCacheAsync(key, path, decodeWidth, Note).ConfigureAwait(false);
            return new FetchResult(payload, notes);
        })));
        try
        {
            var result = await pending.Value.ConfigureAwait(false);
            if (result.Diagnostic != null) report?.Invoke(result.Diagnostic);
            return result.Payload;
        }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<FetchResult>>>(url, pending));
        }
    }

    private static async Task<CachedImagePayload?> DownloadToCacheAsync(string url, string filePath, int decodeWidth, Action<string> note)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var tmp = AtomicFile.BuildTempPath(filePath);
        try
        {
            var bytes = await DownloadImageBytesAsync(url, note).ConfigureAwait(false);
            if (bytes == null) return null;

            var fmt = BiliImageUrlHelper.DetectFormat(bytes);
            if (!BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
            {
                // 例如 URL 后缀写着 .jpg 但 B 站实际返回了 WebP/AVIF 字节，且当前系统不支持该 WIC 解码器：
                // 自动请求 BFS 服务端转码为原生 JPEG/PNG 后落盘。
                if (fmt is ImageBytesFormat.Webp or ImageBytesFormat.Avif)
                {
                    var fallbackUrl = BiliImageUrlHelper.BuildCompatibleFallbackUrl(url, decodeWidth);
                    if (!string.IsNullOrEmpty(fallbackUrl) &&
                        !string.Equals(fallbackUrl, url, StringComparison.OrdinalIgnoreCase))
                    {
                        var fallbackBytes = await DownloadImageBytesAsync(fallbackUrl, note).ConfigureAwait(false);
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
                    note($"响应格式不可用 {fmt}，{bytes.Length}B");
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
                return new CachedImagePayload(filePath, bytes, fmt);
            }
            catch (Exception diskEx)
            {
                // 磁盘写入失败（如 Defender 文件夹保护 / 杀软锁文件 / 权限异常）绝不丢弃已下载的合法字节：
                // 存入有界内存兜底缓存并直接返回字节给 UI 流/像素解码，确保封面照常显示。
                Interlocked.Increment(ref _diskFailCount);
                note("写入缓存失败，改用内存 " + CoverDiagnostics.Reason(diskEx));
                RecordFailure("disk", url, $"{diskEx.GetType().Name}: {diskEx.Message}");
                StoreMemoryFallback(url, bytes);
                return new CachedImagePayload(null, bytes, fmt);
            }
        }
        catch (Exception ex)
        {
            note("下载或缓存 " + CoverDiagnostics.Reason(ex));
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
        // 磁盘不可写时也有字节预算。超大图片仍返回当前请求，只跳过驻留。
        if (bytes.LongLength > MaxFallbackBytes) return;
        lock (FallbackGate)
        {
            MemoryFallbackCache.TryRemove(url, out _);
            long size = bytes.LongLength;
            foreach (var entry in MemoryFallbackCache) size += entry.Value.LongLength;
            if (MemoryFallbackCache.Count >= MaxMemoryFallbackEntries || size > MaxFallbackBytes)
            {
                foreach (var key in MemoryFallbackCache.Keys)
                {
                    if (MemoryFallbackCache.TryRemove(key, out var old)) size -= old.LongLength;
                    if (MemoryFallbackCache.Count < MaxMemoryFallbackEntries && size <= MaxFallbackBytes) break;
                }
            }
            MemoryFallbackCache[url] = bytes;
        }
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
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(string url, Action<string> note)
    {
        string? lastFail = null;
        var isBfs = BiliImageUrlHelper.IsBiliBfsUrl(url);

        // 若近期已证实默认通道对 hdslb.com 不通且 DoH 直连有效，直接优先走 DoH IPv4，避免每张图白等 6s 超时
        if (isBfs && Environment.TickCount64 < Volatile.Read(ref _directDohPreferredUntilTicks))
        {
            var (fastBytes, fastNotFound, fastErr) = await TryFetchOnceAsync(DirectDohHttp.Value, url, forceHttp11: false).ConfigureAwait(false);
            if (fastBytes != null)
            {
                Interlocked.Increment(ref _dohRecoveryCount);
                return fastBytes;
            }
            note("优先 DoH " + fastErr);
            if (fastNotFound) { Interlocked.Increment(ref _networkFailCount); return null; }
            lastFail = fastErr;
        }

        // 通道 0：主通道（双栈 Happy Eyeballs + 系统代理）
        var (bytes0, hardNotFound, err0) = await TryFetchOnceAsync(Http, url, forceHttp11: false).ConfigureAwait(false);
        if (bytes0 != null) return bytes0;
        note("主通道 " + err0);
        if (hardNotFound) { Interlocked.Increment(ref _networkFailCount); return null; }
        lastFail = err0;

        try { await Task.Delay(100).ConfigureAwait(false); } catch { }

        // 通道 1：干净 HTTP/1.1 回退通道（不走自定义 ConnectCallback，规避部分代理/HTTP2 兼容性异常）
        var (bytes1, hardNotFound1, err1) = await TryFetchOnceAsync(FallbackHttp.Value, url, forceHttp11: true).ConfigureAwait(false);
        if (bytes1 != null) return bytes1;
        note("HTTP/1.1 " + err1);
        if (hardNotFound1) { Interlocked.Increment(ref _networkFailCount); return null; }
        if (!string.IsNullOrEmpty(err1)) lastFail = err1;

        // 通道 2：仅当系统代理处于激活态时，尝试绕过代理 + IPv4 优先直连（解决系统代理分流规则误伤 + IPv6 黑洞）
        if (IsSystemProxyActiveFor(url))
        {
            var (bytes2, hardNotFound2, err2) = await TryFetchOnceAsync(NoProxyHttp.Value, url, forceHttp11: true).ConfigureAwait(false);
            if (bytes2 != null)
            {
                Interlocked.Increment(ref _noProxyRecoveryCount);
                return bytes2;
            }
            note("IPv4 直连 " + err2);
            if (hardNotFound2) { Interlocked.Increment(ref _networkFailCount); return null; }
            if (!string.IsNullOrEmpty(err2)) lastFail = err2;
        }

        // 通道 3：对 B 站 BFS 图床使用纯 IP DoH (223.5.5.5 / 1.12.12.12) 解析真实国内公网 IPv4 直连，
        // 同步解决 Clash TUN Fake-IP 规则漏配 hdslb.com、脏 hosts、校园网 IPv6 黑洞，且保留完整 TLS 域名证书校验。
        if (isBfs)
        {
            var (bytes3, hardNotFound3, err3) = await TryFetchOnceAsync(DirectDohHttp.Value, url, forceHttp11: false).ConfigureAwait(false);
            if (bytes3 != null)
            {
                Volatile.Write(ref _directDohPreferredUntilTicks, Environment.TickCount64 + DirectDohPromoteDurationMs);
                Interlocked.Increment(ref _dohRecoveryCount);
                return bytes3;
            }
            note("DoH 直连 " + err3);
            if (hardNotFound3) { Interlocked.Increment(ref _networkFailCount); return null; }
            if (!string.IsNullOrEmpty(err3)) lastFail = err3;
        }

        Interlocked.Increment(ref _networkFailCount);
        RecordFailure("net", url, lastFail ?? "download failed");
        return null;
    }

    private static async Task<(byte[]? Bytes, bool HardNotFound, string? Error)> TryFetchOnceAsync(
        HttpClient client,
        string url,
        bool forceHttp11)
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
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (null, true, "HTTP 404");
            if (!resp.IsSuccessStatusCode)
                return (null, false, $"HTTP {(int)resp.StatusCode}");

            using var timeout = new CancellationTokenSource(client.Timeout);
            var bytes = await resp.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            if (bytes.Length >= 32)
                return (bytes, false, null);
            return (null, false, $"响应体过短 ({bytes.Length}B)");
        }
        catch (Exception ex)
        {
            return (null, false, CoverDiagnostics.Reason(ex));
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
                    try
                    {
                        var len = f.Length;
                        f.Delete();
                        total -= len;
                    }
                    catch { }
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
            if (payload == null)
                return (false, null, "图片下载失败");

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
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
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
        Interlocked.Increment(ref _coverGeneration);
        _covers = null;
        MemoryFallbackCache.Clear();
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
