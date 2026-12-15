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
///   · 复用 %LocalAppData%\BiliTouch\imgcache\ 磁盘缓存；
///   · 启动时自动探测系统 WIC 是否具备 WebP / AVIF 解码能力（兼容缺少 Store 扩展的 Win10 LTSC 2021）：
///     支持 WebP 时使用 @480w.webp / @160w.webp，缺失扩展时自动降级为原生 WIC 内置的 @480w.jpg / @160w.png，
///     并自动改写原始带 .webp/.avif 后缀的 BFS 地址；
///   · 下载后校验图片魔数并在 BitmapImage.ImageFailed 时自动熔断 WebP/AVIF、清理坏缓存并回退重拉。
/// </summary>
public static class WinUiImageCache
{
    private static readonly Guid WicWebpDecoderClsid = new("7693E886-51C9-4070-8419-9F70738EC8FA");

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, Task<string?>> InFlight = new();
    private static readonly SemaphoreSlim Gate = new(10);
    private static readonly ConditionalWeakTable<DependencyObject, LoadToken> Tokens = new();

    private static readonly object CodecProbeLock = new();
    private static int _webpSupportState = -1; // -1 = 未探测, 0 = 不支持, 1 = 支持
    private static int _avifSupportState = -1; // -1 = 未探测, 0 = 不支持, 1 = 支持

    private sealed class LoadToken
    {
        public int Generation;
    }

    private static HttpClient CreateHttpClient()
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
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        return c;
    }

    /// <summary>当前系统 WIC 是否可正常解码 WebP（Win10 LTSC 2021 默认缺少 WebP 图像扩展时为 false）。</summary>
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
    public static void MarkWebpUnsupported() => Volatile.Write(ref _webpSupportState, 0);

    /// <summary>运行期一旦发现任何 AVIF 文件解码失败，立即熔断全局状态。</summary>
    public static void MarkAvifUnsupported() => Volatile.Write(ref _avifSupportState, 0);

    private static void EnsureCodecSupportDetected()
    {
        lock (CodecProbeLock)
        {
            if (_webpSupportState >= 0 && _avifSupportState >= 0) return;

            var forceDisable = Environment.GetEnvironmentVariable("BILITOUCH_DISABLE_WEBP");
            if (string.Equals(forceDisable, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(forceDisable, "true", StringComparison.OrdinalIgnoreCase))
            {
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

            // 若系统枚举器宣称存在 WebP 解码器，再用 38 字节合法 1×1 WebP 在线程池做一次快速实证解码，
            // 防止精简系统或损坏的 Store 扩展包残留注册表项造成假阳性。
            if (hasWebp)
                hasWebp = ProbeMinimalWebpDecode();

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
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(BiliImageUrlHelper.MinimalValidWebpBytes.ToArray().AsBuffer()).AsTask().ConfigureAwait(false);
                    stream.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
                    return decoder.PixelWidth == 1 && decoder.PixelHeight == 1;
                }
                catch
                {
                    return false;
                }
            });
            return probeTask.Wait(400) && probeTask.Result;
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

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var raw = e.NewValue as string ?? "";
        var decodeW = GetDecodeWidth(d);
        var token = Tokens.GetOrCreateValue(d);
        var gen = ++token.Generation;

        if (string.IsNullOrWhiteSpace(raw))
        {
            ApplySource(d, null);
            return;
        }

        _ = LoadIntoTargetAsync(d, raw, decodeW, token, gen, explicitUrl: null, allowFallback: true, ignoreImageCache: false);
    }

    private static async Task LoadIntoTargetAsync(
        DependencyObject d,
        string raw,
        int decodeW,
        LoadToken token,
        int gen,
        string? explicitUrl,
        bool allowFallback,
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

            // 若命中有效磁盘缓存直接同步贴图；否则先清空旧条目图片，防止虚拟化复用卡片在下载期间显示上一项的错图
            var quickLocal = TryGetCachedLocalPath(targetUrl);
            if (quickLocal == null)
            {
                if (!ignoreImageCache)
                    ApplySource(d, null);
                quickLocal = await EnsureCachedAsync(targetUrl, decodeW);
            }

            // 防止容器虚拟化复用后或窗口已关闭时把旧图贴到新条目上
            if (token.Generation != gen || GetUrl(d) != raw) return;
            if (quickLocal == null)
            {
                if (allowFallback)
                {
                    var fallbackUrl = BiliImageUrlHelper.BuildCompatibleFallbackUrl(targetUrl, decodeW);
                    if (!string.IsNullOrEmpty(fallbackUrl) &&
                        !string.Equals(fallbackUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowFallback: false, ignoreImageCache: true);
                        return;
                    }
                }
                ApplySource(d, null);
                return;
            }

            var detectedFmt = BiliImageUrlHelper.DetectFileFormat(quickLocal);
            var isGif = detectedFmt == ImageBytesFormat.Gif || quickLocal.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

            var bmp = new BitmapImage
            {
                DecodePixelWidth = (!isGif && decodeW > 0) ? decodeW : 0,
                DecodePixelType = DecodePixelType.Logical,
                CreateOptions = ignoreImageCache ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None
            };

            if (allowFallback)
            {
                var capturedLocal = quickLocal;
                var capturedUrl = targetUrl;
                bmp.ImageFailed += (_, _) =>
                    _ = RecoverAfterDecodeFailureAsync(d, raw, decodeW, token, gen, capturedUrl, capturedLocal);
            }

            bmp.UriSource = new Uri(quickLocal);
            ApplySource(d, bmp);
        }
        catch { }
    }

    private static async Task RecoverAfterDecodeFailureAsync(
        DependencyObject d,
        string raw,
        int decodeW,
        LoadToken token,
        int gen,
        string failedUrl,
        string failedLocalPath)
    {
        try
        {
            if (token.Generation != gen || GetUrl(d) != raw) return;

            var fmt = BiliImageUrlHelper.DetectFileFormat(failedLocalPath);
            if (fmt == ImageBytesFormat.Webp || failedLocalPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                MarkWebpUnsupported();
            else if (fmt == ImageBytesFormat.Avif || failedLocalPath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
                MarkAvifUnsupported();

            TryDeleteCachedFile(failedLocalPath);

            var fallbackUrl = NormalizeBiliImageUrlCompatible(raw, decodeW);
            if (string.Equals(fallbackUrl, failedUrl, StringComparison.OrdinalIgnoreCase))
            {
                fallbackUrl = BiliImageUrlHelper.BuildCompatibleFallbackUrl(failedUrl, decodeW) ?? fallbackUrl;
            }
            if (string.IsNullOrWhiteSpace(fallbackUrl)) return;

            await LoadIntoTargetAsync(d, raw, decodeW, token, gen, fallbackUrl, allowFallback: false, ignoreImageCache: true);
        }
        catch { }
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

    private static bool IsUsableCachedFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 64) return false;
            var fmt = BiliImageUrlHelper.DetectFileFormat(filePath);
            if (BiliImageUrlHelper.IsSupportedFormat(fmt, SupportsWebp, SupportsAvif))
                return true;

            // 缓存文件损坏（如 HTML 错误页）或系统已不支持该编码（如旧 WebP 缓存）时安全清理并触发重拉
            TryDeleteCachedFile(filePath);
            return false;
        }
        catch
        {
            return false;
        }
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
        catch
        {
            return null;
        }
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
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (File.Exists(url)) return url;

        var filePath = ResolveCacheFilePath(url);
        var cacheDir = Path.GetDirectoryName(filePath)!;
        try { Directory.CreateDirectory(cacheDir); } catch { }
        if (IsUsableCachedFile(filePath)) return filePath;

        var task = InFlight.GetOrAdd(url, _ => DownloadToCacheAsync(url, filePath, decodeWidth));
        try
        {
            return await task;
        }
        finally
        {
            // 按精确 (key, task) 对移除，绝不误删其他并发调用者新创建的在飞任务
            InFlight.TryRemove(new KeyValuePair<string, Task<string?>>(url, task));
        }
    }

    private static async Task<string?> DownloadToCacheAsync(string url, string filePath, int decodeWidth)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var tmp = AtomicFile.BuildTempPath(filePath);
        try
        {
            if (IsUsableCachedFile(filePath)) return filePath;

            var bytes = await DownloadImageBytesAsync(url).ConfigureAwait(false);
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
                    return null;
            }

            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, filePath, overwrite: true);
            MaybePruneDiskCacheInBackground(Path.GetDirectoryName(filePath)!);
            return filePath;
        }
        catch { return null; }
        finally
        {
            AtomicFile.TryDelete(tmp);
            Gate.Release();
        }
    }

    private static async Task<byte[]?> DownloadImageBytesAsync(string url)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotFound) return null;
                if (!resp.IsSuccessStatusCode)
                {
                    if (attempt == 0) await Task.Delay(120).ConfigureAwait(false);
                    continue;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length >= 32) return bytes;
            }
            catch
            {
                if (attempt == 0)
                {
                    try { await Task.Delay(120).ConfigureAwait(false); } catch { }
                }
            }
        }
        return null;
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
            var cached = await EnsureCachedAsync(normalized).ConfigureAwait(false);
            if (string.IsNullOrEmpty(cached) || !File.Exists(cached))
                return (false, null, "图片下载失败");

            var picDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "BiliTouch");
            Directory.CreateDirectory(picDir);
            var fmt = BiliImageUrlHelper.DetectFileFormat(cached);
            var ext = fmt != ImageBytesFormat.Unknown
                ? BiliImageUrlHelper.ExtensionForFormat(fmt)
                : Path.GetExtension(cached);
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";
            var safePrefix = string.Concat(prefix.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
            if (string.IsNullOrWhiteSpace(safePrefix)) safePrefix = "BiliTouch";
            var dest = Path.Combine(picDir, $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}{ext}");
            File.Copy(cached, dest, overwrite: true);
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
