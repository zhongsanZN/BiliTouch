using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
    public string SetupFileName
    {
        get
        {
            var build = Math.Max(0, Version.Build);
            var core = Version.Revision > 0
                ? $"{Version.Major}.{Version.Minor}.{build}.{Version.Revision}"
                : $"{Version.Major}.{Version.Minor}.{build}";
            var pre = CoreUpdateService.ExtractPrereleaseSuffix(TagName);
            var verPart = string.IsNullOrEmpty(pre) ? core : $"{core}-{pre}";
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? $"BiliTouch-{verPart}-setup-arm64.exe"
                : $"BiliTouch-{verPart}-setup.exe";
        }
    }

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

    public static readonly string[] BuiltInMirrorPrefixes =
    {
        "https://ghfast.top/",
        "https://gh-proxy.com/"
    };

    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(12), connectTimeoutSec: 8);
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(15), connectTimeoutSec: 12);

    private static HttpClient CreateClient(TimeSpan timeout, int connectTimeoutSec)
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSec),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }) { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    /// <summary>规范化镜像前缀：仅接受 https:// 绝对地址并补齐末尾斜杠，非法输入返回 null。</summary>
    public static string? NormalizeMirrorPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;
        return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : trimmed + "/";
    }

    /// <summary>
    /// 根据偏好与安全不变量构造有序下载端点列表：
    /// - 仅当 Release 附带官方 64 位 SHA-256 摘要时才允许使用公共加速镜像，杜绝无校验投毒风险；
    /// - preferMirror=true 时优先走镜像（自定义镜像 -> 内置镜像 -> GitHub 直连兜底）；
    /// - preferMirror=false 时优先 GitHub 直连，失败时仍自动回退到镜像兜底；
    /// - 历史无 SHA-256 版本（如旧 v0.3.x）强制只走 GitHub 官方端点。
    /// </summary>
    public static IReadOnlyList<(string Url, bool UseApiOctet, string Label)> BuildDownloadEndpoints(
        CoreUpdateInfo info,
        bool preferMirror,
        string? customMirrorPrefix = null)
    {
        var direct = new List<(string Url, bool UseApiOctet, string Label)>
        {
            (info.SetupUrl, false, "GitHub 直连")
        };
        if (info.SetupAssetId > 0)
            direct.Add(($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/assets/{info.SetupAssetId}", true, "GitHub API 节点"));

        var hasValidSha = !string.IsNullOrWhiteSpace(info.SetupSha256) && info.SetupSha256.Trim().Length == 64;
        var isGithubReleaseUrl = info.SetupUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase);
        if (!hasValidSha || !isGithubReleaseUrl)
            return direct;

        var mirrors = new List<(string Url, bool UseApiOctet, string Label)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddMirror(string? rawPrefix)
        {
            var prefix = NormalizeMirrorPrefix(rawPrefix);
            if (prefix == null || !seen.Add(prefix)) return;
            var host = Uri.TryCreate(prefix, UriKind.Absolute, out var u) ? u.Host : prefix;
            mirrors.Add((prefix + info.SetupUrl, false, $"镜像 {host}"));
        }

        AddMirror(customMirrorPrefix);
        foreach (var builtIn in BuiltInMirrorPrefixes)
            AddMirror(builtIn);

        var ordered = new List<(string Url, bool UseApiOctet, string Label)>(direct.Count + mirrors.Count);
        if (preferMirror)
        {
            ordered.AddRange(mirrors);
            ordered.AddRange(direct);
        }
        else
        {
            ordered.AddRange(direct);
            ordered.AddRange(mirrors);
        }
        return ordered;
    }

    public static async Task<CoreUpdateInfo?> CheckLatestAsync(string currentVersionText, CancellationToken ct = default)
    {
        using var resp = await ApiHttp.GetAsync($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest", ct);
        if ((int)resp.StatusCode == 404) return null;
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var info = ParseReleaseElement(doc.RootElement);
        if (info == null) return null;
        return CompareVersionStrings(info.TagName, currentVersionText) > 0 ? info : null;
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

        list.Sort((a, b) => CompareVersionStrings(b.TagName, a.TagName));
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

    public static async Task<string> DownloadInstallerAsync(
        CoreUpdateInfo info,
        IProgress<double>? progress,
        CancellationToken ct,
        bool? preferMirror = null,
        string? customMirrorPrefix = null,
        Action<string>? onEndpointChanged = null)
    {
        if (!info.HasSetup) throw new InvalidOperationException("当前 Release 未附带对应架构的自动安装包");
        var dir = Path.Combine(string.IsNullOrEmpty(AppPaths.DataDir) ? Path.Combine(Path.GetTempPath(), "BiliTouch") : AppPaths.DataDir, "updates");
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, info.SetupFileName);
        var tmpPath = AtomicFile.BuildTempPath(finalPath);

        // 已有完整且哈希匹配的缓存包时直接复用，避免重复下载
        if (File.Exists(finalPath) && !string.IsNullOrEmpty(info.SetupSha256))
        {
            if (await VerifySha256Async(finalPath, info.SetupSha256, ct))
            {
                progress?.Report(1.0);
                return finalPath;
            }
        }

        var useMirror = preferMirror ?? SettingsStore.Instance.PreferUpdateMirror;
        var mirrorPrefix = customMirrorPrefix ?? SettingsStore.Instance.CustomUpdateMirrorPrefix;
        var endpoints = BuildDownloadEndpoints(info, useMirror, mirrorPrefix);
        var totalAttempts = Math.Max(3, endpoints.Count);

        Exception? lastErr = null;
        var committed = false;
        try
        {
            for (var attempt = 0; attempt < totalAttempts; attempt++)
            {
                var (url, useOctet, label) = endpoints[attempt % endpoints.Count];
                try
                {
                    onEndpointChanged?.Invoke(label);
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (useOctet)
                    {
                        req.Headers.Accept.Clear();
                        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                    }

                    using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (resp.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
                        throw new HttpRequestException($"{label} 临时超时 ({(int)resp.StatusCode})");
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
                        AtomicFile.TryDelete(tmpPath);
                        throw new InvalidOperationException($"{label} 安装包 SHA-256 校验失败，已拒绝并自动切换下一节点");
                    }

                    File.Move(tmpPath, finalPath, overwrite: true);
                    committed = true;
                    progress?.Report(1.0);
                    return finalPath;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && attempt + 1 < totalAttempts)
                {
                    lastErr = ex;
                    AtomicFile.TryDelete(tmpPath);
                    await Task.Delay(Math.Min(1500, 400 * (attempt + 1)), ct);
                }
            }

            throw lastErr ?? new InvalidOperationException("安装包下载失败");
        }
        finally
        {
            if (!committed) AtomicFile.TryDelete(tmpPath);
        }
    }

    private static async Task<bool> VerifySha256Async(string filePath, string expectedSha256, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        return string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 启动 Inno Setup 静默安装/回退并在安装结束后自动拉起目标主程序：
    /// - 通过 PowerShell -EncodedCommand 传递参数，彻底规避 cmd.exe 环境变量展开与特殊字符引号注入；
    /// - 精确等待当前进程 PID 退出后再执行安装器，避免文件锁冲突，并移除冗余的 /RESTARTAPPLICATIONS 防双开；
    /// - 回退至 v0.3.x 时在安装完成后再按 ProgramFiles → 同目录 → 当前进程回落判定，兼容便携路径回退。
    /// </summary>
    public static void LaunchSilentUpgradeAndExit(string installerPath, Action exitApp, bool isRollbackToLegacy = false)
    {
        var currentExe = Environment.ProcessPath ?? "";
        var currentDir = string.IsNullOrEmpty(currentExe) ? "" : (Path.GetDirectoryName(currentExe) ?? "");
        var programFilesExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BiliTouch", "BiliTouch.exe");
        var siblingLegacyExe = string.IsNullOrEmpty(currentDir) ? "" : Path.Combine(currentDir, "BiliTouch.exe");

        static string PsQuote(string value) => "'" + (value ?? "").Replace("'", "''") + "'";

        var script = string.Join("\n", new[]
        {
            $"$pidToWait = {Environment.ProcessId}",
            $"$installer = {PsQuote(installerPath)}",
            "$installerArgs = @('/SILENT','/SUPPRESSMSGBOXES','/CLOSEAPPLICATIONS','/NORESTART','/SP-')",
            $"$currentExe = {PsQuote(currentExe)}",
            $"$programFilesExe = {PsQuote(programFilesExe)}",
            $"$siblingLegacyExe = {PsQuote(siblingLegacyExe)}",
            $"$isLegacy = {(isRollbackToLegacy ? "$true" : "$false")}",
            "try { Wait-Process -Id $pidToWait -Timeout 30 -ErrorAction SilentlyContinue } catch {}",
            "Start-Sleep -Milliseconds 400",
            "if ($installer -and (Test-Path -LiteralPath $installer)) {",
            "    try {",
            "        $p = Start-Process -FilePath $installer -ArgumentList $installerArgs -Wait -PassThru",
            "        # 便携版或未安装 .NET 10 运行时环境在 /SILENT 下会返回非 0 退出码：改为交互式启动让用户看到运行库引导",
            "        if ($p -and $p.ExitCode -ne 0) {",
            "            Start-Process -FilePath $installer -Wait",
            "        }",
            "    } catch {}",
            "}",
            "$candidates = if ($isLegacy) {",
            "    @($programFilesExe, $siblingLegacyExe, $currentExe)",
            "} else {",
            "    # 优先启动刚写入的最新可执行文件（兼容便携版自动更新到标准安装目录后不会又拉起旧便携版）",
            "    @($programFilesExe, $currentExe) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Sort-Object { (Get-Item -LiteralPath $_).LastWriteTimeUtc } -Descending",
            "}",
            "foreach ($exe in $candidates) {",
            "    if ($exe -and (Test-Path -LiteralPath $exe)) {",
            "        try { Start-Process -FilePath $exe; break } catch {}",
            "    }",
            "}"
        });

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        Process.Start(new ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        exitApp();
    }

    public static bool TryParseVersion(string raw, out Version version)
        => TryParseSemVer(raw, out version, out _);

    public static bool TryParseSemVer(string? raw, out Version normalizedVersion, out string prerelease)
    {
        normalizedVersion = new Version(0, 0, 0);
        prerelease = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var clean = raw.Trim().TrimStart('v', 'V');
        var plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];

        var dash = clean.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = clean[(dash + 1)..].Trim();
            clean = clean[..dash];
        }

        if (!Version.TryParse(clean, out var parsed) || parsed == null)
            return false;

        var build = Math.Max(0, parsed.Build);
        normalizedVersion = parsed.Revision > 0
            ? new Version(parsed.Major, parsed.Minor, build, parsed.Revision)
            : new Version(parsed.Major, parsed.Minor, build);
        return true;
    }

    public static int CompareVersionStrings(string? left, string? right)
    {
        var lOk = TryParseSemVer(left, out var lv, out var lPre);
        var rOk = TryParseSemVer(right, out var rv, out var rPre);
        if (!lOk && !rOk) return 0;
        if (!lOk) return -1;
        if (!rOk) return 1;

        var cmp = lv.CompareTo(rv);
        if (cmp != 0) return cmp;

        var lFix = TryParseHotfixNumber(lPre);
        var rFix = TryParseHotfixNumber(rPre);
        var lStable = string.IsNullOrEmpty(lPre);
        var rStable = string.IsNullOrEmpty(rPre);

        // 约定：-fixN（如 0.4.5-fix1）为同版本的正式热修补丁，优先级高于基础稳定版（fix2 > fix1 > stable > beta/rc）
        if (lFix > 0 || rFix > 0)
        {
            if (lFix > 0 && rFix > 0) return lFix.CompareTo(rFix);
            return lFix > 0 ? 1 : -1;
        }

        if (lStable && rStable) return 0;
        if (lStable) return 1;
        if (rStable) return -1;

        var lParts = lPre.Split('.');
        var rParts = rPre.Split('.');
        var len = Math.Min(lParts.Length, rParts.Length);
        for (var i = 0; i < len; i++)
        {
            var lNumOk = int.TryParse(lParts[i], out var lNum);
            var rNumOk = int.TryParse(rParts[i], out var rNum);
            if (lNumOk && rNumOk)
            {
                cmp = lNum.CompareTo(rNum);
                if (cmp != 0) return cmp;
            }
            else if (lNumOk != rNumOk)
            {
                return lNumOk ? -1 : 1;
            }
            else
            {
                cmp = StringComparer.OrdinalIgnoreCase.Compare(lParts[i], rParts[i]);
                if (cmp != 0) return cmp;
            }
        }
        return lParts.Length.CompareTo(rParts.Length);
    }

    private static int TryParseHotfixNumber(string? prerelease)
    {
        if (string.IsNullOrWhiteSpace(prerelease)) return 0;
        var s = prerelease.Trim();
        if (s.StartsWith("fix", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(s[3..], out var n) && n > 0)
            return n;
        return 0;
    }

    internal static string ExtractPrereleaseSuffix(string? raw)
    {
        if (!TryParseSemVer(raw, out _, out var pre) || string.IsNullOrEmpty(pre)) return "";
        var sb = new StringBuilder(pre.Length);
        foreach (var c in pre)
        {
            if (char.IsLetterOrDigit(c) || c == '.' || c == '-') sb.Append(c);
        }
        return sb.ToString();
    }
}
