using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;

namespace BiliTouch.Services;

/// <summary>
/// UI 无关的离线缓存下载管理器：复用 v0.3.x 的 offline-downloads.json 索引、DashRemuxer 混流与外部 B 站客户端缓存扫描。
/// </summary>
public sealed class CoreOfflineDownloadService
{
    public static CoreOfflineDownloadService Instance { get; } = new();

    public ObservableCollection<OfflineEntry> Items { get; } = new();
    public event Action? Changed;

    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly object _saveGate = new();
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private static readonly HttpClient Http = CreateHttpClient();
    private bool _loaded;

    private static string IndexPath => Path.Combine(AppPaths.DataDir, "offline-downloads.json");

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        return client;
    }

    public void Load()
    {
        if (_loaded) return;
        _loaded = true;
        if (!File.Exists(IndexPath)) return;
        try
        {
            var entries = JsonSerializer.Deserialize<List<OfflineEntry>>(File.ReadAllText(IndexPath)) ?? new();
            foreach (var e in entries.Where(e => Guid.TryParseExact(e.Id, "N", out _) && Path.IsPathFullyQualified(e.RootDirectory)).DistinctBy(e => e.Id))
            {
                if (e.State is OfflineState.Downloading or OfflineState.Queued) e.State = OfflineState.Paused;
                if (e.State == OfflineState.Completed && !File.Exists(e.FilePath))
                {
                    e.State = OfflineState.Failed;
                    e.Error = "文件已移动或删除";
                }
                Items.Add(e);
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
        }
    }

    public async Task RefreshExternalCachesAsync()
    {
        Load();
        var root = BilibiliClientCacheScanner.DefaultCacheDirectory;
        if (string.IsNullOrWhiteSpace(root)) return;
        var detected = await Task.Run(() => BilibiliClientCacheScanner.ScanDirectory(root));
        CoreHost.PostToUi(() =>
        {
            var byId = detected.ToDictionary(e => e.Id, StringComparer.Ordinal);
            for (var i = Items.Count - 1; i >= 0; i--)
            {
                if (Items[i].IsExternalClientCache && !byId.ContainsKey(Items[i].Id))
                    Items.RemoveAt(i);
            }
            var existing = Items.Where(e => e.IsExternalClientCache).ToDictionary(e => e.Id, StringComparer.Ordinal);
            foreach (var ext in detected)
            {
                if (!existing.ContainsKey(ext.Id)) Items.Add(ext);
            }
            Changed?.Invoke();
        });
    }

    public OfflineEntry Enqueue(string bvid, long cid, string title, string author, string coverUrl, int qualityQn, string partTitle = "")
    {
        Load();
        var existing = Items.FirstOrDefault(x => !x.IsExternalClientCache && x.Bvid == bvid && x.Cid == cid && x.State != OfflineState.Failed);
        if (existing != null)
        {
            if (existing.State == OfflineState.Paused) Resume(existing);
            return existing;
        }

        var root = AppPaths.DownloadDir;
        Directory.CreateDirectory(Path.Combine(root, "videos"));
        var id = Guid.NewGuid().ToString("N");
        var entry = new OfflineEntry
        {
            Id = id,
            Bvid = bvid,
            Cid = cid,
            Title = title,
            PartTitle = partTitle,
            Author = author,
            CoverUrl = coverUrl,
            Quality = qualityQn,
            RequestedQuality = qualityQn,
            RootDirectory = root,
            State = OfflineState.Queued,
            AddedAt = DateTimeOffset.Now
        };
        CoreHost.PostToUi(() =>
        {
            Items.Insert(0, entry);
            Save();
            Changed?.Invoke();
        });
        StartDownload(entry);
        return entry;
    }

    /// <summary>1:1 复刻 WPF OfflineDownloadService.Import：复制本地视频到离线缓存目录（原文件完整保留）。</summary>
    public void Import(IEnumerable<string> paths)
    {
        Load();
        var toStart = new List<OfflineEntry>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) continue;
            var existing = Items.FirstOrDefault(e => string.Equals(e.ImportSource, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.State != OfflineState.Completed) toStart.Add(existing);
                continue;
            }
            var entry = new OfflineEntry
            {
                ImportSource = full,
                Title = Path.GetFileNameWithoutExtension(full),
                PartTitle = "本地视频",
                Author = "本地导入",
                RootDirectory = AppPaths.DownloadDir,
                State = OfflineState.Queued,
                AddedAt = DateTimeOffset.Now
            };
            entry.Bvid = "local-" + entry.Id;
            CoreHost.PostToUi(() => Items.Insert(0, entry));
            toStart.Add(entry);
        }
        CoreHost.PostToUi(() =>
        {
            Save();
            Changed?.Invoke();
        });
        foreach (var e in toStart) StartDownload(e);
    }

    public void Pause(OfflineEntry entry)
    {
        if (entry.IsExternalClientCache) return;
        if (_running.Remove(entry.Id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        entry.State = OfflineState.Paused;
        Save();
        Changed?.Invoke();
    }

    public void Resume(OfflineEntry entry)
    {
        if (entry.IsExternalClientCache || entry.State == OfflineState.Completed) return;
        StartDownload(entry);
    }

    public void Remove(OfflineEntry entry, bool deleteFile = true)
    {
        if (!entry.IsExternalClientCache)
        {
            if (_running.Remove(entry.Id, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }
            if (deleteFile)
            {
                try { if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath); } catch { }
                try { if (File.Exists(entry.FilePath + ".part")) File.Delete(entry.FilePath + ".part"); } catch { }
            }
        }
        CoreHost.PostToUi(() =>
        {
            Items.Remove(entry);
            Save();
            Changed?.Invoke();
        });
    }

    private void StartDownload(OfflineEntry entry)
    {
        if (_running.ContainsKey(entry.Id)) return;
        var cts = new CancellationTokenSource();
        _running[entry.Id] = cts;
        _ = Task.Run(() => RunDownloadAsync(entry, cts.Token));
    }

    private async Task RunDownloadAsync(OfflineEntry entry, CancellationToken ct)
    {
        CoreHost.PostToUi(() =>
        {
            entry.State = OfflineState.Downloading;
            entry.Error = "";
            entry.Notify();
            Changed?.Invoke();
        });

        using var progress = CoreSvc.DownloadProgress.Begin(entry.Title);
        var videoTmp = entry.FilePath + ".v.part";
        var audioTmp = entry.FilePath + ".a.part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(entry.FilePath)!);

            // 本地视频导入：流式复制到缓存目录，保留原文件并实时汇报进度
            if (!string.IsNullOrWhiteSpace(entry.ImportSource))
            {
                if (!File.Exists(entry.ImportSource))
                    throw new FileNotFoundException("找不到要导入的本地视频文件", entry.ImportSource);
                var srcInfo = new FileInfo(entry.ImportSource);
                var total = Math.Max(1, srcInfo.Length);
                long copied = 0;
                await using (var srcStream = new FileStream(entry.ImportSource, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 18, useAsync: true))
                await using (var dstStream = new FileStream(videoTmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 18, useAsync: true))
                {
                    var buf = new byte[1 << 18];
                    int n;
                    var lastReport = 0L;
                    while ((n = await srcStream.ReadAsync(buf, ct)) > 0)
                    {
                        await dstStream.WriteAsync(buf.AsMemory(0, n), ct);
                        copied += n;
                        var now = Environment.TickCount64;
                        if (now - lastReport >= 120 || copied >= total)
                        {
                            lastReport = now;
                            var d = copied;
                            CoreHost.PostToUi(() => { entry.Done = d; entry.Total = total; entry.Notify(); });
                            progress.Report(d, total);
                        }
                    }
                }
                File.Move(videoTmp, entry.FilePath, overwrite: true);
            }
            else
            {
                var src = await CoreSvc.Api.GetOfflineDownloadSourceAsync(entry.Bvid, entry.Cid, entry.Quality);
                if (!src.ok || string.IsNullOrWhiteSpace(src.url))
                    throw new InvalidOperationException(src.err ?? "无法获取离线下载地址");

                var referer = $"https://www.bilibili.com/video/{entry.Bvid}";
                var hasAudio = !string.IsNullOrWhiteSpace(src.audioUrl);

                if (!hasAudio)
                {
                    await DownloadFileAsync(src.url, referer, videoTmp, (done, total) =>
                    {
                        CoreHost.PostToUi(() => { entry.Done = done; entry.Total = total; entry.Notify(); });
                        progress.Report(done, total);
                    }, ct);
                    File.Move(videoTmp, entry.FilePath, overwrite: true);
                }
                else
                {
                    long vDone = 0, vTotal = 1, aDone = 0, aTotal = 1;
                    void UpdateCombined()
                    {
                        var d = vDone + aDone;
                        var t = Math.Max(d, vTotal + aTotal);
                        CoreHost.PostToUi(() => { entry.Done = d; entry.Total = t; entry.Notify(); });
                        progress.Report(d, t);
                    }
                    await DownloadFileAsync(src.url, referer, videoTmp, (d, t) => { vDone = d; if (t > 0) vTotal = t; UpdateCombined(); }, ct);
                    await DownloadFileAsync(src.audioUrl!, referer, audioTmp, (d, t) => { aDone = d; if (t > 0) aTotal = t; UpdateCombined(); }, ct);

                    var muxedTmp = entry.FilePath + ".mux.mp4";
                    if (!DashRemuxer.TryMerge(videoTmp, audioTmp, muxedTmp, out var muxErr))
                        throw new InvalidOperationException($"音视频混流失败: {muxErr ?? "未知错误"}");
                    File.Move(muxedTmp, entry.FilePath, overwrite: true);
                    try { File.Delete(videoTmp); } catch { }
                    try { File.Delete(audioTmp); } catch { }
                }
            }

            var finalLen = new FileInfo(entry.FilePath).Length;
            CoreHost.PostToUi(() =>
            {
                entry.Done = finalLen;
                entry.Total = finalLen;
                entry.State = OfflineState.Completed;
                entry.Notify();
                Save();
                Changed?.Invoke();
            });
        }
        catch (OperationCanceledException)
        {
            CoreHost.PostToUi(() => { entry.State = OfflineState.Paused; entry.Notify(); Save(); Changed?.Invoke(); });
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            CoreHost.PostToUi(() =>
            {
                entry.State = OfflineState.Failed;
                entry.Error = ex.Message;
                entry.Notify();
                Save();
                Changed?.Invoke();
            });
        }
        finally
        {
            if (_running.Remove(entry.Id, out var cts)) cts.Dispose();
        }
    }

    private static async Task DownloadFileAsync(string url, string referer, string destPath, Action<long, long> onProgress, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri(referer);
        long existing = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            onProgress(existing, existing);
            return;
        }
        resp.EnsureSuccessStatusCode();

        var append = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
        var contentLen = resp.Content.Headers.ContentLength ?? 0;
        var total = append ? existing + contentLen : contentLen;
        long done = append ? existing : 0;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(destPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buf = new byte[81920];
        long lastTick = 0;
        int read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct);
            done += read;
            var now = Environment.TickCount64;
            if (now - lastTick >= 180)
            {
                lastTick = now;
                onProgress(done, total);
            }
        }
        onProgress(done, Math.Max(done, total));
    }

    private void Save()
    {
        lock (_saveGate)
        {
            try
            {
                var owned = Items.Where(e => !e.IsExternalClientCache).ToList();
                AtomicFile.WriteAllText(IndexPath, JsonSerializer.Serialize(owned, _json));
            }
            catch (Exception ex) { CoreHost.ReportError(ex); }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var s = new string(chars);
        return s.Length > 64 ? s[..64] : (s.Length == 0 ? "video" : s);
    }
}
