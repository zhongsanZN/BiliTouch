using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;

namespace BiliTouch.Services;

public sealed record CoreUpdateInfo(
    Version Version,
    string TagName,
    string Title,
    string Notes,
    string ReleaseUrl,
    string SetupUrl,
    long SetupSize,
    string? SetupSha256,
    long SetupAssetId,
    DateTimeOffset? PublishedAt = null,
    bool IsPrerelease = false)
{
    public bool HasSetup => !string.IsNullOrWhiteSpace(SetupUrl);
    public string SetupFileName =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? $"BiliTouch-{Version.Major}.{Version.Minor}.{Version.Build}-setup-arm64.exe"
            : $"BiliTouch-{Version.Major}.{Version.Minor}.{Version.Build}-setup.exe";

    public string DisplayLabel
    {
        get
        {
            var dateStr = PublishedAt.HasValue ? PublishedAt.Value.LocalDateTime.ToString("yyyy-MM-dd") : "";
            var sizeStr = SetupSize > 0 ? $" · {ByteSize.Format(SetupSize)}" : "";
            var pre = IsPrerelease ? " [预览版]" : "";
            var noPkg = HasSetup ? "" : " (仅网页下载)";
            return string.IsNullOrEmpty(dateStr)
                ? $"{TagName}{pre}{sizeStr}{noPkg}"
                : $"{TagName}{pre} ({dateStr}{sizeStr}){noPkg}";
        }
    }
}

/// <summary>
/// UI 无关的 GitHub Release 检查、历史版本回退列表拉取、504 自动重试与 SHA-256 校验静默安装服务（兼容 x64 与 ARM64）。
/// </summary>
public static class CoreUpdateService
{
    public const string RepoOwner = "zhongsanZN";
    public const string RepoName = "BiliTouch";
    public const string ReleasePageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
    public const string AllReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private static readonly Regex X64Pattern = new(@"^BiliTouch-\d+\.\d+\.\d+(?:[-.][A-Za-z0-9.]+)?-setup(?:-x64)?\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Arm64Pattern = new(@"^BiliTouch-\d+\.\d+\.\d+(?:[-.][A-Za-z0-9.]+)?-setup-arm64\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(12));
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(15));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var c = new HttpClient { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    public static async Task<CoreUpdateInfo?> CheckLatestAsync(string currentVersionText, CancellationToken ct = default)
    {
        using var resp = await ApiHttp.GetAsync($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest", ct);
        if ((int)resp.StatusCode == 404) return null;
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var info = ParseReleaseElement(doc.RootElement);
        if (info == null) return null;
        if (!TryParseVersion(currentVersionText, out var current)) current = new Version(0, 0, 0);
        return info.Version > current ? info : null;
    }

    /// <summary>
    /// 拉取 GitHub Releases 历史版本列表，供「设置 → 关于 → 版本回退」自选任意可回退历史版本。
    /// </summary>
    public static async Task<List<CoreUpdateInfo>> FetchReleasesAsync(int limit = 20, CancellationToken ct = default)
    {
        var count = Math.Clamp(limit, 1, 50);
        using var resp = await ApiHttp.GetAsync($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page={count}", ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<CoreUpdateInfo>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True)
                continue;
            var info = ParseReleaseElement(el);
            if (info != null) list.Add(info);
        }

        list.Sort((a, b) => b.Version.CompareTo(a.Version));
        return list;
    }

    private static CoreUpdateInfo? ParseReleaseElement(JsonElement root)
    {
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (!TryParseVersion(tag, out var ver)) return null;

        var title = root.TryGetProperty("name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString()) ? nm.GetString()! : tag;
        var notes = root.TryGetProperty("body", out var bd) ? bd.GetString() ?? "" : "";
        var htmlUrl = root.TryGetProperty("html_url", out var hu) ? hu.GetString() ?? ReleasePageUrl : ReleasePageUrl;
        var isPre = root.TryGetProperty("prerelease", out var pr) && pr.ValueKind == JsonValueKind.True;
        DateTimeOffset? pubAt = null;
        if (root.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pa.GetString(), out var parsedDate))
        {
            pubAt = parsedDate;
        }

        var isArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var pattern = isArm64 ? Arm64Pattern : X64Pattern;

        var setupUrl = "";
        long setupSize = 0;
        string? sha = null;
        long assetId = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                if (!pattern.IsMatch(name)) continue;
                setupUrl = asset.TryGetProperty("browser_download_url", out var du) ? du.GetString() ?? "" : "";
                setupSize = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
                assetId = asset.TryGetProperty("id", out var aid) && aid.TryGetInt64(out var id) ? id : 0;
                if (asset.TryGetProperty("digest", out var dig) && dig.ValueKind == JsonValueKind.String)
                {
                    var rawDig = dig.GetString() ?? "";
                    if (rawDig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha = rawDig[7..].Trim().ToLowerInvariant();
                }
                break;
            }
        }

        return new CoreUpdateInfo(ver, tag, title, notes, htmlUrl, setupUrl, setupSize, sha, assetId, pubAt, isPre);
    }

    public static async Task<string> DownloadInstallerAsync(CoreUpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (!info.HasSetup) throw new InvalidOperationException("当前 Release 未附带对应架构的自动安装包");
        var dir = Path.Combine(string.IsNullOrEmpty(AppPaths.DataDir) ? Path.Combine(Path.GetTempPath(), "BiliTouch") : AppPaths.DataDir, "updates");
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, info.SetupFileName);
        var tmpPath = finalPath + ".part";

        // 已有完整且哈希匹配的缓存包时直接复用，避免重复下载
        if (File.Exists(finalPath) && !string.IsNullOrEmpty(info.SetupSha256))
        {
            if (await VerifySha256Async(finalPath, info.SetupSha256, ct))
            {
                progress?.Report(1.0);
                return finalPath;
            }
        }

        // 1:1 复刻 WPF UpdateInstaller 的 504 容灾备选端点与指数重试策略
        var endpoints = new List<(string Url, bool UseApiOctet)> { (info.SetupUrl, false) };
        if (info.SetupAssetId > 0)
            endpoints.Add(($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/assets/{info.SetupAssetId}", true));

        Exception? lastErr = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (url, useOctet) = endpoints[attempt % endpoints.Count];
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (useOctet)
                {
                    req.Headers.Accept.Clear();
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                }

                using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
                    throw new HttpRequestException($"GitHub 下载节点临时超时 ({(int)resp.StatusCode})");
                resp.EnsureSuccessStatusCode();

                var total = resp.Content.Headers.ContentLength ?? info.SetupSize;
                long done = 0;

                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buf = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, read), ct);
                        done += read;
                        if (total > 0) progress?.Report(Math.Clamp((double)done / total, 0, 1));
                    }
                }

                if (!string.IsNullOrEmpty(info.SetupSha256) && !await VerifySha256Async(tmpPath, info.SetupSha256, ct))
                {
                    try { File.Delete(tmpPath); } catch { }
                    throw new InvalidOperationException("安装包 SHA-256 校验失败，文件可能已损坏");
                }

                File.Move(tmpPath, finalPath, overwrite: true);
                progress?.Report(1.0);
                return finalPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < 2)
            {
                lastErr = ex;
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                await Task.Delay(1000 * (attempt + 1), ct);
            }
        }

        throw lastErr ?? new InvalidOperationException("安装包下载失败");
    }

    private static async Task<bool> VerifySha256Async(string filePath, string expectedSha256, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        return string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 启动 Inno Setup 静默安装/回退并在安装结束后自动拉起目标主程序：
    /// - 先 ping 等待当前进程完全退出释放文件锁；
    /// - 回退至 v0.3.x 时优先拉起安装目录内的 BiliTouch.exe（若用户取消 UAC 则回落拉起当前 exe，绝不消失）。
    /// </summary>
    public static void LaunchSilentUpgradeAndExit(string installerPath, Action exitApp, bool isRollbackToLegacy = false)
    {
        var currentExe = Environment.ProcessPath ?? "";
        var currentDir = string.IsNullOrEmpty(currentExe) ? "" : (Path.GetDirectoryName(currentExe) ?? "");
        var programFilesExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BiliTouch", "BiliTouch.exe");
        var siblingLegacyExe = string.IsNullOrEmpty(currentDir) ? "" : Path.Combine(currentDir, "BiliTouch.exe");

        var preferredAfterExe = isRollbackToLegacy
            ? (File.Exists(programFilesExe) ? programFilesExe : (!string.IsNullOrEmpty(siblingLegacyExe) ? siblingLegacyExe : currentExe))
            : currentExe;

        var args = "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS /NORESTART /SP-";
        var launchClause = string.Equals(preferredAfterExe, currentExe, StringComparison.OrdinalIgnoreCase)
            ? $"if exist \"{currentExe}\" start \"\" \"{currentExe}\""
            : $"if exist \"{preferredAfterExe}\" (start \"\" \"{preferredAfterExe}\") else if exist \"{programFilesExe}\" (start \"\" \"{programFilesExe}\") else if exist \"{currentExe}\" (start \"\" \"{currentExe}\")";

        var cmd = $"/c ping -n 3 127.0.0.1 >nul & start \"\" /wait \"{installerPath}\" {args} & {launchClause}";
        Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false });
        exitApp();
    }

    public static bool TryParseVersion(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim().TrimStart('v', 'V');
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        return Version.TryParse(clean, out version!);
    }
}
