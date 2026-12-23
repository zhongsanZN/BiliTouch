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
    // 仅本次下载成功落盘。加载旧索引、导入和进度通知都不触发。
    public event Action? DownloadCompleted;

    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly HashSet<string> _removedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingImportSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);
    private readonly object _stateGate = new();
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
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = NetworkSocketHelper.ConnectAsync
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

    public OfflineEntry Enqueue(string bvid, long cid, string title, string author, string coverUrl, int qualityQn, string partTitle = "", int page = 1)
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
            Page = Math.Max(1, page),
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
            lock (_saveGate)
            {
                Items.Insert(0, entry);
            }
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
        var toInsert = new List<OfflineEntry>();
        List<OfflineEntry> existingSnapshot;
        lock (_saveGate) { existingSnapshot = Items.ToList(); }

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) continue;
            var existing = existingSnapshot.FirstOrDefault(e => string.Equals(e.ImportSource, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.State != OfflineState.Completed) toStart.Add(existing);
                continue;
            }
            lock (_stateGate)
            {
                if (!_pendingImportSources.Add(full)) continue;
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
            toInsert.Add(entry);
            toStart.Add(entry);
        }
        CoreHost.PostToUi(() =>
        {
            lock (_saveGate)
            {
                foreach (var entry in toInsert) Items.Insert(0, entry);
            }
            lock (_stateGate)
            {
                foreach (var entry in toInsert) _pendingImportSources.Remove(entry.ImportSource ?? "");
            }
            Save();
            Changed?.Invoke();
        });
        foreach (var e in toStart) StartDownload(e);
    }

    public void Pause(OfflineEntry entry)
    {
        if (entry.IsExternalClientCache) return;
        CancellationTokenSource? cts = null;
        lock (_stateGate)
        {
            if (_running.Remove(entry.Id, out var c)) cts = c;
        }
        if (cts != null)
        {
            // 仅发出取消信号，绝不在此 Dispose：myCts 由 RunDownloadAsync 的 finally 统一释放，彻底杜绝 ObjectDisposedException
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        entry.State = OfflineState.Paused;
        Save();
        Changed?.Invoke();
    }

    public void Resume(OfflineEntry entry)
    {
        if (entry.IsExternalClientCache || entry.State == OfflineState.Completed) return;
        lock (_stateGate) { _removedIds.Remove(entry.Id); }
        StartDownload(entry);
    }

    public void Remove(OfflineEntry entry, bool deleteFile = true)
    {
        if (!entry.IsExternalClientCache)
        {
            CancellationTokenSource? cts = null;
            lock (_stateGate)
            {
                _removedIds.Add(entry.Id);
                if (_running.Remove(entry.Id, out var c)) cts = c;
            }
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            if (deleteFile) DeleteEntryFiles(entry.FilePath);
        }
        CoreHost.PostToUi(() =>
        {
            lock (_saveGate) { Items.Remove(entry); }
            Save();
            Changed?.Invoke();
        });
    }

    private static void DeleteEntryFiles(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        AtomicFile.TryDelete(filePath);
        AtomicFile.TryDelete(filePath + ".part");
        AtomicFile.TryDelete(filePath + ".v.part");
        AtomicFile.TryDelete(filePath + ".a.part");
        AtomicFile.TryDelete(filePath + ".mux.mp4");
    }

    private void StartDownload(OfflineEntry entry)
    {
        CancellationTokenSource cts;
        lock (_stateGate)
        {
            if (_running.ContainsKey(entry.Id)) return;
            _removedIds.Remove(entry.Id);
            cts = new CancellationTokenSource();
            _running[entry.Id] = cts;
        }
        _ = Task.Run(() => RunDownloadAsync(entry, cts));
    }

    private bool IsActiveRun(string id, CancellationTokenSource myCts)
    {
        lock (_stateGate)
        {
            return !_removedIds.Contains(id)
                && _running.TryGetValue(id, out var current)
                && ReferenceEquals(current, myCts);
        }
    }

    private bool IsRemoved(string id)
    {
        lock (_stateGate) { return _removedIds.Contains(id); }
    }

    private async Task RunDownloadAsync(OfflineEntry entry, CancellationTokenSource myCts)
    {
        var ct = myCts.Token;
        CoreHost.PostToUi(() =>
        {
            if (!IsActiveRun(entry.Id, myCts)) return;
            entry.State = OfflineState.Queued;
            entry.Error = "";
            entry.Notify();
            Changed?.Invoke();
        });

        var slotAcquired = false;
        var videoTmp = entry.FilePath + ".v.part";
        var audioTmp = entry.FilePath + ".a.part";
        var muxedTmp = entry.FilePath + ".mux.mp4";
        try
        {
            await _concurrencyGate.WaitAsync(ct);
            slotAcquired = true;
            ct.ThrowIfCancellationRequested();
            if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }

            CoreHost.PostToUi(() =>
            {
                if (!IsActiveRun(entry.Id, myCts)) return;
                entry.State = OfflineState.Downloading;
                entry.Error = "";
                entry.Notify();
                Changed?.Invoke();
            });

            using var progress = CoreSvc.DownloadProgress.Begin(entry.Title);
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
                ct.ThrowIfCancellationRequested();
                if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }
                File.Move(videoTmp, entry.FilePath, overwrite: true);
            }
            else
            {
                var src = await CoreSvc.Api.GetOfflineDownloadSourceAsync(entry.Bvid, entry.Cid, entry.Quality);
                ct.ThrowIfCancellationRequested();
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
                    if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }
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
                    ct.ThrowIfCancellationRequested();
                    if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }

                    if (!DashRemuxer.TryMerge(videoTmp, audioTmp, muxedTmp, out var muxErr))
                        throw new InvalidOperationException($"音视频混流失败: {muxErr ?? "未知错误"}");
                    if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }
                    File.Move(muxedTmp, entry.FilePath, overwrite: true);
                    AtomicFile.TryDelete(videoTmp);
                    AtomicFile.TryDelete(audioTmp);
                }
            }

            if (IsRemoved(entry.Id)) { DeleteEntryFiles(entry.FilePath); return; }
            var finalLen = new FileInfo(entry.FilePath).Length;
            CoreHost.PostToUi(() =>
            {
                if (IsRemoved(entry.Id)) return;
                entry.Done = finalLen;
                entry.Total = finalLen;
                entry.State = OfflineState.Completed;
                entry.Notify();
                Save();
                Changed?.Invoke();
                DownloadCompleted?.Invoke();
            });
        }
        catch (OperationCanceledException)
        {
            if (IsRemoved(entry.Id))
            {
                DeleteEntryFiles(entry.FilePath);
                return;
            }
            // 若用户刚 Pause 又立即 Resume 启动了新任务，绝不能把新任务状态覆写回 Paused
            bool superseded;
            lock (_stateGate)
            {
                superseded = _running.TryGetValue(entry.Id, out var cur) && !ReferenceEquals(cur, myCts);
            }
            if (!superseded)
            {
                CoreHost.PostToUi(() =>
                {
                    if (IsRemoved(entry.Id)) return;
                    entry.State = OfflineState.Paused;
                    entry.Notify();
                    Save();
                    Changed?.Invoke();
                });
            }
        }
        catch (Exception ex)
        {
            if (IsRemoved(entry.Id))
            {
                DeleteEntryFiles(entry.FilePath);
                return;
            }
            CoreHost.ReportError(ex);
            CoreHost.PostToUi(() =>
            {
                if (IsRemoved(entry.Id)) return;
                entry.State = OfflineState.Failed;
                entry.Error = ex.Message;
                entry.Notify();
                Save();
                Changed?.Invoke();
            });
        }
        finally
        {
            if (slotAcquired) _concurrencyGate.Release();
            // 仅当字典里仍是本次 myCts 时才从活跃表移除；myCts 一律由本次任务结束时统一释放
            lock (_stateGate)
            {
                if (_running.TryGetValue(entry.Id, out var cur) && ReferenceEquals(cur, myCts))
                    _running.Remove(entry.Id);
            }
            try { myCts.Dispose(); } catch { }
        }
    }

    private static async Task DownloadFileAsync(
        string url, string referer, string destPath, Action<long, long> onProgress, CancellationToken ct, bool allowRestartOn416 = true)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri(referer);
        long existing = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 仅当服务端 Content-Range 明确确认远端总长 == 本地已下长度时才视为已完成；
            // 否则本地残片已错位/损坏，必须删掉 .part 从 0 重下，绝不能静默改名为损坏 mp4！
            var remoteTotal = resp.Content.Headers.ContentRange?.Length;
            if (remoteTotal.HasValue && remoteTotal.Value > 0 && existing == remoteTotal.Value)
            {
                onProgress(existing, existing);
                return;
            }
            if (allowRestartOn416)
            {
                AtomicFile.TryDelete(destPath);
                await DownloadFileAsync(url, referer, destPath, onProgress, ct, allowRestartOn416: false);
                return;
            }
            throw new HttpRequestException("断点续传区间异常 (HTTP 416)");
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
