using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;

namespace BiliTouch.Services;

public enum DiagnosticStatus
{
    Pass,
    Warn,
    Fail,
    Info
}

public sealed record DiagnosticCheckItem(
    string Key,
    string Name,
    DiagnosticStatus Status,
    long LatencyMs,
    string Summary,
    string? Detail = null,
    string? Suggestion = null);

public sealed record NetworkDiagnosticReport(
    DateTimeOffset Timestamp,
    string? TargetBvid,
    long TargetEpId,
    string? TargetTitle,
    string? LastError,
    IReadOnlyList<DiagnosticCheckItem> Checks,
    string OverallTitle,
    string OverallConclusion,
    IReadOnlyList<string> Suggestions)
{
    public string ToPlainTextReport(string? appVersion = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== BiliTouch 网络环境诊断报告 ===");
        sb.AppendLine($"时间: {Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (!string.IsNullOrWhiteSpace(appVersion))
            sb.AppendLine($"版本: {appVersion}");
        sb.AppendLine($"系统: {Environment.OSVersion}");
        if (!string.IsNullOrWhiteSpace(TargetBvid) || TargetEpId > 0)
        {
            var id = !string.IsNullOrWhiteSpace(TargetBvid) ? TargetBvid : $"ep{TargetEpId}";
            sb.AppendLine($"排查对象: {id}{(string.IsNullOrWhiteSpace(TargetTitle) ? "" : $" ({TargetTitle})")}");
        }
        if (!string.IsNullOrWhiteSpace(LastError))
            sb.AppendLine($"触发错误: {LastError}");
        sb.AppendLine($"总体结论: [{OverallTitle}] {OverallConclusion}");
        sb.AppendLine();
        foreach (var c in Checks)
        {
            var tag = c.Status switch
            {
                DiagnosticStatus.Pass => "[正常]",
                DiagnosticStatus.Warn => "[警告]",
                DiagnosticStatus.Fail => "[失败]",
                _ => "[信息]"
            };
            var ms = c.LatencyMs >= 0 ? $" ({c.LatencyMs} ms)" : "";
            sb.AppendLine($"{tag} {c.Name}{ms}: {c.Summary}");
            if (!string.IsNullOrWhiteSpace(c.Detail))
                sb.AppendLine($"    详情: {c.Detail}");
            if (!string.IsNullOrWhiteSpace(c.Suggestion))
                sb.AppendLine($"    建议: {c.Suggestion}");
        }
        if (Suggestions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("建议操作:");
            for (var i = 0; i < Suggestions.Count; i++)
                sb.AppendLine($"  {i + 1}. {Suggestions[i]}");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// 内置网络环境与稿件播放故障排查服务：
/// 依次检查本机网卡与系统代理、DNS 解析 (IPv4/IPv6)、主站 API/TLS/登录态、设备指纹 buvid3、
/// 视频 CDN 节点可达性，以及可选的目标稿件 view/playurl 专项检测。
/// </summary>
public static class NetworkDiagnosticService
{
    private const string ProbeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static async Task<NetworkDiagnosticReport> RunAsync(
        ApiClient api,
        SettingsStore settings,
        string? targetBvid = null,
        long targetCid = 0,
        long targetEpId = 0,
        string? targetTitle = null,
        string? lastError = null,
        Action<DiagnosticCheckItem>? onItemCompleted = null,
        CancellationToken ct = default)
    {
        var checks = new List<DiagnosticCheckItem>(6);
        void Emit(DiagnosticCheckItem item)
        {
            checks.Add(item);
            onItemCompleted?.Invoke(item);
        }

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = (ctx, token) => NetworkSocketHelper.ConnectWithFixedPreferenceAsync(ctx, settings.PreferIpv4, token)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProbeUa);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");

        // 1. 本机网络与系统代理
        var (hasProxy, proxyAddr) = ApiErrorFormatter.DescribeSystemProxy(new Uri("https://api.bilibili.com/"));
        Emit(await CheckLocalNetworkAndProxyAsync(hasProxy, proxyAddr, ct).ConfigureAwait(false));

        // 2. DNS 解析与双栈 IPv4/IPv6 实测（api.bilibili.com）
        Emit(await CheckDnsAsync("api.bilibili.com", hasProxy, proxyAddr, settings.PreferIpv4, ct).ConfigureAwait(false));

        // 3. 主站 API / TLS / 登录与风控状态（/x/web-interface/nav）
        Emit(await CheckBiliNavApiAsync(http, ct).ConfigureAwait(false));

        // 4. 设备指纹（buvid3 / spi）
        Emit(await CheckFingerprintAsync(http, ct).ConfigureAwait(false));

        // 5. 封面图床 CDN（i0.hdslb.com）与本地图片缓存状态
        Emit(await CheckCoverCdnAsync(http, ct).ConfigureAwait(false));

        // 6. 视频 CDN 节点可达性与拉流延迟
        Emit(await CheckCdnAsync(api, http, settings, ct).ConfigureAwait(false));

        // 7. 目标稿件专项检测（播放器错误页点击「排查原因」时执行）
        if (!string.IsNullOrWhiteSpace(targetBvid) || targetEpId > 0)
            Emit(await CheckTargetVideoAsync(api, targetBvid, targetCid, targetEpId, ct).ConfigureAwait(false));

        if (CoreHost.VideoCovers is { } covers) Emit(covers.Snapshot());

        var (title, conclusion, suggestions) = BuildConclusion(checks, hasProxy ? proxyAddr : null, targetBvid, targetEpId, lastError);
        return new NetworkDiagnosticReport(
            DateTimeOffset.Now,
            targetBvid,
            targetEpId,
            targetTitle,
            lastError,
            checks,
            title,
            conclusion,
            suggestions);
    }

    private static async Task<DiagnosticCheckItem> CheckLocalNetworkAndProxyAsync(bool hasProxy, string? proxyAddr, CancellationToken ct)
    {
        var netUp = false;
        try { netUp = NetworkInterface.GetIsNetworkAvailable(); } catch { }
        if (!netUp)
        {
            return new DiagnosticCheckItem(
                "net",
                "本机网络与系统代理",
                DiagnosticStatus.Fail,
                -1,
                "未检测到可用网络连接",
                "NetworkInterface.GetIsNetworkAvailable() 返回 false",
                "请检查 Wi-Fi / 网线 / 飞行模式设置，确认设备已联网。");
        }

        if (!hasProxy || string.IsNullOrWhiteSpace(proxyAddr))
        {
            var tunAdapters = DetectActiveVirtualTunnelAdapters();
            var detail = tunAdapters.Count > 0
                ? $"api.bilibili.com 未命中系统 HTTP/PAC 代理；检测到虚拟网卡（{string.Join("、", tunAdapters)}），如开启了 TUN 代理或加速器请确认 B 站直连"
                : "api.bilibili.com 未命中系统 HTTP/PAC 代理";
            return new DiagnosticCheckItem(
                "net",
                "本机网络与系统代理",
                DiagnosticStatus.Pass,
                -1,
                "已联网 · 直连（未启用系统代理）",
                detail);
        }

        // 若启用了系统代理，尝试做一次轻量 TCP 端口探测确认代理服务本身是否存活
        var sw = Stopwatch.StartNew();
        try
        {
            var pUri = new Uri(proxyAddr);
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(pUri.Host, pUri.Port, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return new DiagnosticCheckItem(
                "net",
                "本机网络与系统代理",
                DiagnosticStatus.Warn,
                sw.ElapsedMilliseconds,
                $"已启用系统代理 {proxyAddr}（端口可达）",
                "若代理将 B 站流量转发至海外节点或规则异常，易导致超时、-352/-412 风控或版权受限",
                "建议在代理规则中将 bilibili.com、bilivideo.com、hdslb.com 设为直连 (DIRECT)。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "net",
                "本机网络与系统代理",
                DiagnosticStatus.Fail,
                sw.ElapsedMilliseconds,
                $"系统代理 {proxyAddr} 无法连接",
                ex.Message,
                "常见于代理软件异常退出后残留 Windows 系统代理设置；请重启代理软件，或在「Windows 设置 → 网络和 Internet → 代理」中关闭代理。");
        }
    }

    private static readonly string[] VirtualTunnelKeywords =
    [
        "wintun", "clash", "mihomo", "sing-box", "singbox", "flclash",
        "nekobox", "nekoray", "wireguard", "tailscale", "tap-windows",
        "shadowsocks", "v2ray", "utun", "leigod"
    ];

    public static IReadOnlyList<string> DetectVirtualTunnelAdapters(IEnumerable<(string Name, string Description)> activeAdapters)
    {
        var hits = new List<string>();
        foreach (var (name, desc) in activeAdapters)
        {
            var combined = $"{name} {desc}";
            if (VirtualTunnelKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                var label = !string.IsNullOrWhiteSpace(name) ? name.Trim() : desc.Trim();
                if (!string.IsNullOrEmpty(label) && !hits.Contains(label, StringComparer.OrdinalIgnoreCase))
                    hits.Add(label);
            }
        }
        return hits;
    }

    private static IReadOnlyList<string> DetectActiveVirtualTunnelAdapters()
    {
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => (n.Name ?? "", n.Description ?? ""));
            return DetectVirtualTunnelAdapters(up);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static async Task<(bool Ok, long Ms)> ProbeTcp443Async(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            await sock.ConnectAsync(ip, 443, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return (true, sw.ElapsedMilliseconds);
        }
        catch
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds);
        }
    }

    private static async Task<DiagnosticCheckItem> CheckDnsAsync(
        string host, bool hasProxy, string? proxyAddr, bool preferIpv4, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var addrs = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            sw.Stop();

            var v4List = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
            var v6List = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToList();
            var v4 = v4List.Count;
            var v6 = v6List.Count;
            var preview = string.Join(", ", addrs.Take(3).Select(a => a.ToString()));
            var policyTag = preferIpv4 ? "策略：优先 IPv4" : "策略：双栈自动竞速";

            if (addrs.Length == 0)
            {
                return new DiagnosticCheckItem(
                    "dns", "DNS 域名解析", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    $"未解析到 {host} 的任何 IP 记录", null,
                    "请更换可靠 DNS（如 223.5.5.5 / 119.29.29.29）或刷新 DNS 缓存。");
            }
            if (v4 == 0 && v6 > 0)
            {
                return new DiagnosticCheckItem(
                    "dns", "DNS 域名解析", DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                    $"仅返回 IPv6 地址（{v6} 条）",
                    $"{host} -> {preview}",
                    "若当前网络 IPv6 出口不稳定，可能引起连接超时。");
            }

            // 双栈直连环境下顺带实测 IPv4 与 IPv6 的 443 握手耗时，一眼揪出移动/校园网 IPv6 黑洞或高延迟出口
            string tcpDetail = "";
            if (v4 > 0 && v6 > 0 && !hasProxy)
            {
                var t4 = ProbeTcp443Async(v4List[0], 1500, ct);
                var t6 = ProbeTcp443Async(v6List[0], 1500, ct);
                await Task.WhenAll(t4, t6).ConfigureAwait(false);
                var r4 = t4.Result;
                var r6 = t6.Result;
                var s4 = r4.Ok ? $"{r4.Ms} ms" : "超时/不可达";
                var s6 = r6.Ok ? $"{r6.Ms} ms" : "超时/不可达";
                tcpDetail = $" · TCP 443 实测 IPv4 {s4} / IPv6 {s6}（{policyTag}）";

                if (r4.Ok && !r6.Ok)
                {
                    return new DiagnosticCheckItem(
                        "dns", "DNS 域名解析", preferIpv4 ? DiagnosticStatus.Pass : DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                        preferIpv4
                            ? $"解析正常（IPv4: {v4} / IPv6: {v6}，已避开异常 IPv6）"
                            : $"解析正常，但 IPv6 出口不可达（IPv4 {r4.Ms} ms 正常）",
                        $"{host} -> {preview}{tcpDetail}",
                        preferIpv4 ? null : "建议在「设置 → 播放」开启「优先使用 IPv4」，避免移动/校园网 IPv6 出口引发超时或黑屏。");
                }
                if (r4.Ok && r6.Ok && r6.Ms >= 400 && r6.Ms > r4.Ms * 3 && !preferIpv4)
                {
                    return new DiagnosticCheckItem(
                        "dns", "DNS 域名解析", DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                        $"解析正常，但 IPv6 延迟明显偏高（IPv4 {r4.Ms} ms / IPv6 {r6.Ms} ms）",
                        $"{host} -> {preview}{tcpDetail}",
                        "建议在「设置 → 播放」开启「优先使用 IPv4」，可显著减少请求超时与缓冲卡顿。");
                }
            }

            if (sw.ElapsedMilliseconds > 1500)
            {
                return new DiagnosticCheckItem(
                    "dns", "DNS 域名解析", DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                    $"解析较慢（IPv4: {v4} / IPv6: {v6}）",
                    $"{host} -> {preview}{tcpDetail}",
                    "DNS 响应超过 1.5 秒，建议切换更快的本地/公共 DNS。");
            }
            return new DiagnosticCheckItem(
                "dns", "DNS 域名解析", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                $"解析正常（IPv4: {v4} / IPv6: {v6}）",
                $"{host} -> {preview}{(string.IsNullOrEmpty(tcpDetail) ? $"（{policyTag}）" : tcpDetail)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "dns", "DNS 域名解析", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                $"无法解析 {host}",
                ApiErrorFormatter.DescribeException(ex, new Uri($"https://{host}/"), hasProxy ? proxyAddr : ""),
                "请检查路由器 DNS、校园网认证或关闭代理软件的 Fake-IP / DNS 劫持后重试。");
        }
    }

    private static async Task<DiagnosticCheckItem> CheckBiliNavApiAsync(HttpClient http, CancellationToken ct)
    {
        var uri = new Uri("https://api.bilibili.com/x/web-interface/nav");
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            var cookie = SessionManager.Instance.BuildCookieHeader();
            if (!string.IsNullOrEmpty(cookie))
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DiagnosticCheckItem(
                    "api", "主站 API 与 HTTPS 连通性", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    ApiErrorFormatter.DescribeHttpStatus(resp.StatusCode),
                    $"GET {uri.AbsolutePath} -> HTTP {(int)resp.StatusCode}",
                    (int)resp.StatusCode == 412 ? "当前出口 IP 触发 B 站限流，请等待 1~3 分钟或切换网络/关闭共享代理节点。" : "请检查网络代理或稍后重试。");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var ce) && ce.TryGetInt32(out var c) ? c : -999;
            var msg = root.TryGetProperty("message", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() : "";
            var hasWbi = root.TryGetProperty("data", out var de) && de.ValueKind == JsonValueKind.Object
                && de.TryGetProperty("wbi_img", out var wi) && wi.ValueKind == JsonValueKind.Object
                && wi.TryGetProperty("img_url", out _);

            if (code == 0)
            {
                var uname = de.TryGetProperty("uname", out var ue) ? ue.GetString() : "";
                var slow = sw.ElapsedMilliseconds > 2500;
                return new DiagnosticCheckItem(
                    "api", "主站 API 与 HTTPS 连通性", slow ? DiagnosticStatus.Warn : DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                    slow ? $"连通正常但延迟偏高 · 已登录 ({uname})" : $"连通正常 · 已登录 ({uname})",
                    $"HTTP 200 · WBI 签名密钥{(hasWbi ? "正常" : "缺失")}",
                    slow ? "API 响应超过 2.5 秒，弱网或绕路代理容易触发播放详情超时。" : null);
            }
            if (code == -101)
            {
                return new DiagnosticCheckItem(
                    "api", "主站 API 与 HTTPS 连通性", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                    "连通正常 · 当前未登录（游客态）",
                    $"HTTP 200 · WBI 签名密钥{(hasWbi ? "正常" : "缺失")}",
                    SessionManager.Instance.HasLogin ? "本地 Cookie 可能已失效，建议重新登录账号。" : "登录账号可显著降低风控概率并解锁更高清晰度。");
            }
            return new DiagnosticCheckItem(
                "api", "主站 API 与 HTTPS 连通性", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                ApiErrorFormatter.DescribeBiliCode(code, msg),
                $"HTTP 200 · code={code}",
                code is -352 or -412 ? "建议等待片刻、登录账号或切换直连网络。" : null);
        }
        catch (JsonException)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "api", "主站 API 与 HTTPS 连通性", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                "主站接口返回了非 JSON 内容",
                "可能被校园网/公共 Wi-Fi 登录页重定向或触发风控页面",
                "请在浏览器中打开 bilibili.com 确认是否需要网络认证或人机验证。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "api", "主站 API 与 HTTPS 连通性", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                ApiErrorFormatter.DescribeException(ex, uri),
                ex.GetType().Name + ": " + ex.Message,
                "若平板刚从休眠唤醒可先重试；若持续超时请重点检查代理分流、防火墙或切换手机热点对比。");
        }
    }

    private static async Task<DiagnosticCheckItem> CheckFingerprintAsync(HttpClient http, CancellationToken ct)
    {
        var cur = SessionManager.Instance.Current;
        var hasLocal = !string.IsNullOrWhiteSpace(cur.Buvid3);
        var uri = new Uri("https://api.bilibili.com/x/frontend/finger/spi");
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await http.GetAsync(uri, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            sw.Stop();
            if (!resp.IsSuccessStatusCode)
            {
                return new DiagnosticCheckItem(
                    "spi", "设备指纹 (buvid)", hasLocal ? DiagnosticStatus.Warn : DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    $"spi 接口返回 HTTP {(int)resp.StatusCode}（本地指纹{(hasLocal ? "已缓存" : "缺失")}）",
                    null,
                    hasLocal ? null : "未获取到 buvid3 时部分详情与取流接口会被拦截。");
            }
            using var doc = JsonDocument.Parse(text);
            var code = doc.RootElement.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            if (code == 0)
            {
                return new DiagnosticCheckItem(
                    "spi", "设备指纹 (buvid)", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                    hasLocal ? "正常（本地已持久化 buvid3）" : "spi 下发正常",
                    hasLocal ? $"buvid3 长度 {cur.Buvid3!.Length}" : "首次请求将自动写入指纹");
            }
            return new DiagnosticCheckItem(
                "spi", "设备指纹 (buvid)", DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                ApiErrorFormatter.DescribeBiliCode(code),
                $"本地指纹{(hasLocal ? "存在" : "缺失")}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "spi", "设备指纹 (buvid)", hasLocal ? DiagnosticStatus.Warn : DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                hasLocal ? "spi 探测失败（本地已有缓存指纹）" : "spi 探测失败且本地无指纹",
                ApiErrorFormatter.DescribeException(ex, uri));
        }
    }

    private static async Task<DiagnosticCheckItem> CheckCoverCdnAsync(HttpClient http, CancellationToken ct)
    {
        var uri = new Uri("https://i0.hdslb.com/bfs/face/member/noface.jpg@160w.jpg");
        var cacheDiag = "";
        try { cacheDiag = CoreHost.ImageCacheDiagnosticsProvider?.Invoke() ?? ""; } catch { }

        var dnsTag = "";
        try
        {
            var resolved = await Dns.GetHostAddressesAsync(uri.Host, ct).ConfigureAwait(false);
            if (resolved.Length > 0)
            {
                var hasFake = resolved.Any(NetworkSocketHelper.IsClashFakeIp);
                var preview = string.Join(", ", resolved.Take(2).Select(a => a.ToString()));
                dnsTag = hasFake ? $"系统DNS={preview}(疑似代理Fake-IP)" : $"系统DNS={preview}";
            }
        }
        catch { }

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/*,*/*;q=0.8");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DiagnosticCheckItem(
                    "imgcdn", "图床连通性 · 固定样图", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    $"图床返回 HTTP {(int)resp.StatusCode}",
                    JoinDiagParts($"GET {uri.Host}{uri.AbsolutePath}", dnsTag, cacheDiag),
                    "封面图床被拦截或异常，请检查代理软件对 hdslb.com 的分流规则或尝试切换直连。");
            }

            var fmt = BiliImageUrlHelper.DetectFormat(bytes);
            if (fmt is not (ImageBytesFormat.Jpeg or ImageBytesFormat.Png or ImageBytesFormat.Gif or ImageBytesFormat.Bmp))
            {
                return new DiagnosticCheckItem(
                    "imgcdn", "图床连通性 · 固定样图", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    $"返回内容异常（非原生图片格式: {fmt}, {bytes.Length}B）",
                    JoinDiagParts($"GET {uri.Host}", dnsTag, cacheDiag),
                    "图床可能被校园网认证页、安全软件或代理节点劫持，请在浏览器打开 i0.hdslb.com 核实。");
            }

            var slow = sw.ElapsedMilliseconds > 2500;
            var detail = JoinDiagParts($"HTTP 200 · {fmt} {bytes.Length}B", dnsTag, cacheDiag);
            return new DiagnosticCheckItem(
                "imgcdn", "图床连通性 · 固定样图", slow ? DiagnosticStatus.Warn : DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                slow ? "连通正常但延迟偏高" : "默认头像下载与格式检查通过",
                detail,
                slow ? "封面图床响应超过 2.5 秒，若开启了代理建议将 hdslb.com 设为直连（DIRECT）。" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            var primaryErr = ApiErrorFormatter.DescribeException(ex, uri);

            // 主通道超时/失败时自动加测纯 IP DoH (223.5.5.5 / 1.12.12.12) 直连 IPv4，快速定位代理分流或 DNS 异常
            var dohProbe = await ProbeCoverCdnViaDohAsync(uri, ct).ConfigureAwait(false);
            if (dohProbe.Ok)
            {
                return new DiagnosticCheckItem(
                    "imgcdn", "图床连通性 · 固定样图", DiagnosticStatus.Warn, dohProbe.Ms,
                    "默认通道连接失败，但 DoH 直连国内 IPv4 可达（客户端将自动容灾）",
                    JoinDiagParts($"主通道失败: {primaryErr}", dnsTag, $"DoH直连正常({dohProbe.Ms} ms, {dohProbe.IpPreview})", cacheDiag),
                    "建议在代理规则（如 Clash）中添加 DOMAIN-SUFFIX,hdslb.com,DIRECT，或检查本机 DNS / hosts；客户端已自动启用封面 DoH 直连兜底。");
            }

            return new DiagnosticCheckItem(
                "imgcdn", "图床连通性 · 固定样图", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                "封面图床连接失败",
                JoinDiagParts(primaryErr, dnsTag, string.IsNullOrEmpty(dohProbe.Err) ? "" : $"DoH直连亦失败: {dohProbe.Err}", cacheDiag),
                "视频封面与头像均托管在 hdslb.com；请检查代理分流规则（建议 hdslb.com 走 DIRECT）、防火墙或 DNS。");
        }
    }

    private static string JoinDiagParts(params string[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static async Task<(bool Ok, long Ms, string IpPreview, string? Err)> ProbeCoverCdnViaDohAsync(Uri uri, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var ips = await NetworkSocketHelper.ResolveIpv4ViaDohAsync(uri.Host, ct).ConfigureAwait(false);
            if (ips.Length == 0)
            {
                sw.Stop();
                return (false, sw.ElapsedMilliseconds, "", "DoH 无 IPv4 返回");
            }

            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                ConnectCallback = NetworkSocketHelper.ConnectViaDohIpv4Async
            };
            using var dohClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
            dohClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProbeUa);
            dohClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            dohClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/*,*/*;q=0.8");

            using var resp = await dohClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            sw.Stop();
            var fmt = BiliImageUrlHelper.DetectFormat(bytes);
            if (resp.IsSuccessStatusCode && fmt is ImageBytesFormat.Jpeg or ImageBytesFormat.Png or ImageBytesFormat.Gif or ImageBytesFormat.Bmp)
                return (true, sw.ElapsedMilliseconds, ips[0].ToString(), null);
            return (false, sw.ElapsedMilliseconds, ips[0].ToString(), $"HTTP {(int)resp.StatusCode} ({fmt})");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, "", ex.GetType().Name);
        }
    }

    private static async Task<DiagnosticCheckItem> CheckCdnAsync(ApiClient api, HttpClient http, SettingsStore settings, CancellationToken ct)
    {
        var modeLabel = settings.CdnMode switch
        {
            CdnSelectMode.Manual => $"手动指定 ({settings.CdnManualId})",
            CdnSelectMode.ServerDefault => "跟随服务端",
            _ => "自动测速"
        };
        var pcdnLabel = settings.BlockPcdn ? "已屏蔽 PCDN" : "未屏蔽 PCDN";
        var sw = Stopwatch.StartNew();
        try
        {
            var (samples, sampleErr, sampleBvid, sampleCid) = await api.ResolveCdnSampleUrlsAsync().ConfigureAwait(false);
            if (samples.Count == 0)
            {
                sw.Stop();
                var isRiskOrHardFail = !string.IsNullOrWhiteSpace(sampleErr)
                    && (sampleErr.Contains("-352", StringComparison.Ordinal)
                        || sampleErr.Contains("-412", StringComparison.Ordinal)
                        || sampleErr.Contains("风控", StringComparison.Ordinal)
                        || sampleErr.Contains("限流", StringComparison.Ordinal)
                        || sampleErr.Contains("超时", StringComparison.Ordinal));
                var sampleTag = !string.IsNullOrWhiteSpace(sampleBvid)
                    ? $"（样本 {sampleBvid} / cid={sampleCid}）"
                    : "";
                return new DiagnosticCheckItem(
                    "cdn", "视频 CDN 拉流节点", isRiskOrHardFail ? DiagnosticStatus.Fail : DiagnosticStatus.Warn, sw.ElapsedMilliseconds,
                    $"未能获取样本流地址（策略：{modeLabel} · {pcdnLabel}）",
                    $"{sampleErr ?? "取流接口未返回可用流"}{sampleTag}",
                    isRiskOrHardFail
                        ? "当前账号或出口 IP 可能触发了 B 站 Web 取流接口风控/超时，建议开启「优先使用 IPv4」、在浏览器打开 bilibili.com 过一次验证，或切换网络对比。"
                        : "请先确认「主站 API」正常，或在设置中尝试切换线路策略 / 开启「优先使用 IPv4」。");
            }

            var probeUrl = await CdnService.Instance.SelectUrlAsync(samples[0], samples).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(probeUrl)) probeUrl = samples[0];
            var host = Uri.TryCreate(probeUrl, UriKind.Absolute, out var pu) ? pu.Host : "unknown";
            var dlSw = Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Get, probeUrl);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 65535);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            dlSw.Stop();
            sw.Stop();

            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
            {
                return new DiagnosticCheckItem(
                    "cdn", "视频 CDN 拉流节点", DiagnosticStatus.Fail, dlSw.ElapsedMilliseconds,
                    $"节点 {host} 返回 HTTP {(int)resp.StatusCode}",
                    $"策略：{modeLabel} · {pcdnLabel} · 样本 {sampleBvid}",
                    "建议在「设置 → 播放 → 线路选择」点击「重新测速」或切换手动 CDN 节点。");
            }

            var kbps = dlSw.ElapsedMilliseconds > 0
                ? (long)(bytes.Length / 1024.0 / (dlSw.ElapsedMilliseconds / 1000.0))
                : 0;
            var speedLabel = kbps >= 1024 ? $"{kbps / 1024.0:F1} MB/s" : $"{kbps} KB/s";
            var slow = dlSw.ElapsedMilliseconds > 2500;
            return new DiagnosticCheckItem(
                "cdn", "视频 CDN 拉流节点", slow ? DiagnosticStatus.Warn : DiagnosticStatus.Pass, dlSw.ElapsedMilliseconds,
                slow ? $"可达但首包偏慢 · {host} ({speedLabel})" : $"拉流正常 · {host} ({speedLabel})",
                $"策略：{modeLabel} · {pcdnLabel} · 探测 {bytes.Length / 1024.0:F0} KB（样本 {sampleBvid}）",
                slow ? "建议在设置页重新测速挑选更快的 CDN 节点，并确保开启「屏蔽 PCDN」或「优先使用 IPv4」。" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "cdn", "视频 CDN 拉流节点", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                "视频 CDN 节点探测失败",
                ApiErrorFormatter.DescribeException(ex),
                "建议在「设置 → 播放 → 线路选择」切换为「手动指定」或检查代理对 bilivideo.com 的分流。");
        }
    }

    private static async Task<DiagnosticCheckItem> CheckTargetVideoAsync(
        ApiClient api, string? bvid, long cid, long epId, CancellationToken ct)
    {
        _ = ct;
        var label = !string.IsNullOrWhiteSpace(bvid) ? bvid : $"ep{epId}";
        var sw = Stopwatch.StartNew();
        try
        {
            if (epId > 0 && string.IsNullOrWhiteSpace(bvid))
            {
                var pgc = await api.GetPgcPlayUrlAsync(epId, cid).ConfigureAwait(false);
                sw.Stop();
                return pgc.ok
                    ? new DiagnosticCheckItem("target", $"目标剧集探测 ({label})", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                        "本次重新探测可正常获取播放流", "先前失败很可能是瞬时网络抖动或休眠连接超时，返回点击「重试」即可。")
                    : new DiagnosticCheckItem("target", $"目标剧集探测 ({label})", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                        pgc.err ?? "番剧取流失败", null,
                        "若提示 DRM / 大会员 / 地区版权限制，可点击「在浏览器中打开」确认权限。");
            }

            var view = await api.GetVideoAsync(bvid!).ConfigureAwait(false);
            if (!view.ok || view.data == null)
            {
                sw.Stop();
                return new DiagnosticCheckItem(
                    "target", $"目标稿件探测 ({label})", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                    $"获取稿件详情失败：{view.err ?? "未知原因"}",
                    "接口：/x/web-interface/view",
                    view.err?.Contains("超时", StringComparison.Ordinal) == true
                        ? "当前仍超时，请结合上方代理与主站 API 检查结果排查。"
                        : "若为稿件下架/私密/不存在（-404 / 62002），属服务端状态而非客户端故障。");
            }

            var detail = view.data;
            var useCid = cid > 0 ? cid : detail.Cid;
            if (detail.RedirectEpId > 0)
            {
                var pgc = await api.GetPgcPlayUrlAsync(detail.RedirectEpId, useCid).ConfigureAwait(false);
                sw.Stop();
                return pgc.ok
                    ? new DiagnosticCheckItem("target", $"目标稿件探测 ({label})", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                        $"详情与番剧流 (ep{detail.RedirectEpId}) 均已恢复正常", "先前多为瞬时网络波动，点击「重试」即可。")
                    : new DiagnosticCheckItem("target", $"目标稿件探测 ({label})", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                        $"详情正常（重定向至番剧 ep{detail.RedirectEpId}），但取流失败：{pgc.err}",
                        $"标题：{detail.Title}",
                        "番剧/影视可能受大会员、地区版权或 DRM 加密限制，建议在浏览器中核实。");
            }

            var play = await api.GetPlayUrlAsync(bvid!, useCid).ConfigureAwait(false);
            sw.Stop();
            if (play.ok)
            {
                var host = Uri.TryCreate(play.url, UriKind.Absolute, out var u) ? u.Host : "";
                return new DiagnosticCheckItem(
                    "target", $"目标稿件探测 ({label})", DiagnosticStatus.Pass, sw.ElapsedMilliseconds,
                    "稿件详情与播放地址均已正常获取",
                    $"实际清晰度 qn={play.actualQn}{(string.IsNullOrEmpty(host) ? "" : $" · 节点 {host}")}",
                    "先前失败很可能是瞬时超时或休眠后旧连接失效，现在可以关闭弹窗点击「重试」。");
            }
            return new DiagnosticCheckItem(
                "target", $"目标稿件探测 ({label})", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                $"详情正常，但无法获取播放地址：{play.err ?? "未知原因"}",
                $"标题：{detail.Title} · cid={useCid}",
                "若该稿件为充电专属、互动视频、付费课程或地区受限，可点击「在浏览器中打开」确认。");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DiagnosticCheckItem(
                "target", $"目标稿件探测 ({label})", DiagnosticStatus.Fail, sw.ElapsedMilliseconds,
                ApiErrorFormatter.DescribeException(ex));
        }
    }

    /// <summary>根据各项检测结果生成总体中文结论与可执行排查建议（纯函数，便于单元测试）。</summary>
    public static (string Title, string Conclusion, IReadOnlyList<string> Suggestions) BuildConclusion(
        IReadOnlyList<DiagnosticCheckItem> checks,
        string? activeProxy,
        string? targetBvid = null,
        long targetEpId = 0,
        string? lastError = null)
    {
        DiagnosticCheckItem? Find(string key) => checks.FirstOrDefault(c => c.Key == key);
        var net = Find("net");
        var dns = Find("dns");
        var api = Find("api");
        var imgCdn = Find("imgcdn");
        var cdn = Find("cdn");
        var target = Find("target");

        var tips = new List<string>();
        foreach (var c in checks)
        {
            if (c.Status is DiagnosticStatus.Fail or DiagnosticStatus.Warn && !string.IsNullOrWhiteSpace(c.Suggestion))
            {
                if (!tips.Contains(c.Suggestion, StringComparer.Ordinal))
                    tips.Add(c.Suggestion);
            }
        }

        if (net?.Status == DiagnosticStatus.Fail)
        {
            var isProxyDead = !string.IsNullOrWhiteSpace(activeProxy);
            return (
                isProxyDead ? "系统代理不可达" : "本机未联网",
                isProxyDead
                    ? $"已配置系统代理 {activeProxy} 但端口无法连接，所有 B 站接口均会失败或超时。"
                    : "当前设备未检测到有效网络连接，请先恢复 Wi-Fi 或移动网络。",
                tips);
        }

        if (dns?.Status == DiagnosticStatus.Fail)
        {
            return (
                "DNS 解析异常",
                "本机已联网，但无法解析 api.bilibili.com 域名，导致所有稿件都无法加载。",
                tips);
        }

        if (api?.Status == DiagnosticStatus.Fail)
        {
            var proxyHint = !string.IsNullOrWhiteSpace(activeProxy)
                ? $"（当前正经由系统代理 {activeProxy} 访问，高概率为代理节点或分流规则问题）"
                : "";
            return (
                "主站接口不可达",
                $"DNS 正常，但无法正常访问 B 站主站 API：{api.Summary}{proxyHint}。",
                tips);
        }

        if (target != null && target.Status == DiagnosticStatus.Fail)
        {
            return (
                "网络正常 · 该稿件受限或异常",
                $"你的 B 站基础网络连通正常，但目标稿件 ({targetBvid ?? $"ep{targetEpId}"}) 仍加载失败：{target.Summary}。",
                tips);
        }

        if (cdn?.Status == DiagnosticStatus.Fail)
        {
            return (
                "主站正常 · 视频 CDN 异常",
                $"能拿到稿件信息，但视频流 CDN 节点探测失败：{cdn.Summary}，可能导致黑屏转圈或起播失败。",
                tips);
        }

        if (imgCdn?.Status == DiagnosticStatus.Fail)
        {
            return (
                "主站正常 · 封面图床异常",
                $"主站接口正常，但封面图床 hdslb.com 探测失败：{imgCdn.Summary}，会导致视频封面与头像无法显示。",
                tips);
        }

        if (Find("covers") is { Status: DiagnosticStatus.Fail or DiagnosticStatus.Warn } covers)
        {
            var title = covers.Status == DiagnosticStatus.Fail ? "视频封面加载失败" : "视频封面有异常记录";
            return (title, covers.Summary + "。固定样图的检测结果仅代表该地址的连通性。", tips);
        }

        if (target?.Status == DiagnosticStatus.Pass && !string.IsNullOrWhiteSpace(lastError))
        {
            if (tips.Count == 0)
                tips.Add("请关闭本弹窗后点击「重试」重新起播当前视频。");
            return (
                "当前已恢复正常",
                "本轮网络与目标稿件探测全部通过；先前失败多为瞬时网络波动、代理抖动或设备休眠唤醒后的旧连接超时。",
                tips);
        }

        if (checks.Any(c => c.Status == DiagnosticStatus.Warn))
        {
            return (
                "网络可用 · 存在潜在风险",
                "B 站接口与视频流目前均可访问，但检测到代理、延迟偏高或 IPv6 等注意事项。",
                tips);
        }

        return (
            "网络环境良好",
            "本机网络、DNS、主站 API、设备指纹与视频 CDN 节点均工作正常。",
            tips);
    }
}
