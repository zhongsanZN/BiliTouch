using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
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

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 高速磁盘+内存异步图片加载器：
///   · 复用 %LocalAppData%\BiliTouch\imgcache\ 磁盘缓存；
///   · 自动对 B 站 BFS/HDLB 封面追加合理裁切后缀并设置 DecodePixelWidth，降低 70%+ GPU 显存与解码耗时；
///   · 内置并发限流与重复请求合并，列表高速滑动零掉帧。
/// </summary>
public static class WinUiImageCache
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, Task<string?>> InFlight = new();
    private static readonly SemaphoreSlim Gate = new(10);

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 12,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = NetworkSocketHelper.ConnectAsync
        }) { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        return c;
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

    private static async void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        try
        {
            var raw = e.NewValue as string ?? "";
            var decodeW = GetDecodeWidth(d);

            if (string.IsNullOrWhiteSpace(raw))
            {
                ApplySource(d, null);
                return;
            }

            var normalized = NormalizeBiliImageUrl(raw, decodeW);
            // 若命中磁盘缓存直接同步贴图；否则先清空旧条目图片，防止虚拟化复用卡片在下载期间显示上一项的错图
            var quickLocal = TryGetCachedLocalPath(normalized);
            if (quickLocal == null)
            {
                ApplySource(d, null);
                quickLocal = await EnsureCachedAsync(normalized);
            }

            // 防止容器虚拟化复用后或窗口已关闭时把旧图贴到新条目上
            if (GetUrl(d) != raw) return;
            if (quickLocal == null)
            {
                ApplySource(d, null);
                return;
            }

            var isGif = quickLocal.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            var bmp = new BitmapImage
            {
                DecodePixelWidth = (!isGif && decodeW > 0) ? decodeW : 0,
                DecodePixelType = DecodePixelType.Logical,
                UriSource = new Uri(quickLocal)
            };
            ApplySource(d, bmp);
        }
        catch { }
    }

    private static string? TryGetCachedLocalPath(string url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (File.Exists(url)) return url;
            var filePath = ResolveCacheFilePath(url);
            return File.Exists(filePath) && new FileInfo(filePath).Length > 64 ? filePath : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveCacheFilePath(string url)
    {
        var cacheDir = Path.Combine(
            string.IsNullOrEmpty(AppPaths.DataDir) ? Path.GetTempPath() : AppPaths.DataDir,
            "imgcache");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()[..24];
        var ext = url.Contains(".webp", StringComparison.OrdinalIgnoreCase) ? ".webp"
            : url.Contains(".png", StringComparison.OrdinalIgnoreCase) ? ".png"
            : url.Contains(".gif", StringComparison.OrdinalIgnoreCase) ? ".gif"
            : ".jpg";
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

    public static string NormalizeBiliImageUrl(string url, int decodeWidth)
    {
        var u = url.Trim();
        if (u.StartsWith("//")) u = "https:" + u;
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) u = "https://" + u[7..];

        // 仅对 B 站 BFS 原始图片追加轻量压缩参数（已是本地路径或已带 @ 参数则原样保留）
        if (decodeWidth > 0 && decodeWidth <= 640 &&
            u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            u.Contains("hdslb.com/bfs/", StringComparison.OrdinalIgnoreCase) &&
            !u.Contains('@') &&
            !u.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            var targetW = decodeWidth <= 140 ? 160 : 480;
            u += $"@{targetW}w.webp";
        }
        return u;
    }

    public static async Task<string?> EnsureCachedAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (File.Exists(url)) return url;

        var filePath = ResolveCacheFilePath(url);
        var cacheDir = Path.GetDirectoryName(filePath)!;
        try { Directory.CreateDirectory(cacheDir); } catch { }
        try
        {
            if (File.Exists(filePath) && new FileInfo(filePath).Length > 64) return filePath;
        }
        catch { }

        var task = InFlight.GetOrAdd(url, _ => DownloadToCacheAsync(url, filePath));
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

    private static async Task<string?> DownloadToCacheAsync(string url, string filePath)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var tmp = AtomicFile.BuildTempPath(filePath);
        try
        {
            if (File.Exists(filePath) && new FileInfo(filePath).Length > 64) return filePath;
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length < 32) return null;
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
            var ext = Path.GetExtension(cached);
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
            var dir = AppPaths.CacheDir;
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
            var dir = AppPaths.CacheDir;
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
