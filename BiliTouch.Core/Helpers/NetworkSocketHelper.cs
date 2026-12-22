using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Services;

namespace BiliTouch.Helpers;

/// <summary>
/// 统一双栈网络建连助手（RFC 8305 Happy Eyeballs 250ms 竞速回退 + 可选「优先使用 IPv4」）：
/// - 默认模式：保留系统首地址族并交错排列 IPv6/IPv4，首路 250ms 未连通或即时失败时自动并行发起另一地址族，
///   消除移动宽带/校园网 IPv6 黑洞导致的 6~12 秒死等超时；
/// - 优先 IPv4 模式（SettingsStore.PreferIpv4）：严格优先连接 IPv4（仅当域名无 IPv4 或全部 IPv4 失败时兜底 IPv6），
///   用于解决 IPv6 三次握手能通、但大包因 PMTUD/MTU 黑洞卡死的网络环境。
/// </summary>
public static class NetworkSocketHelper
{
    public const int DefaultStaggerDelayMs = 250;

    private static int _preferenceVersion;

    public static int PreferenceVersion => Volatile.Read(ref _preferenceVersion);

    public static void NotifyPreferenceChanged() => Interlocked.Increment(ref _preferenceVersion);

    /// <summary>按 RFC 8305 或「优先 IPv4」策略排列去重后的候选连接地址。</summary>
    public static IReadOnlyList<IPAddress> OrderCandidates(
        IReadOnlyList<IPAddress> addresses,
        bool preferIpv4,
        int maxCandidates = 6)
    {
        if (addresses == null || addresses.Count == 0 || maxCandidates <= 0)
            return Array.Empty<IPAddress>();

        var v4 = new List<IPAddress>();
        var v6 = new List<IPAddress>();
        var seen = new HashSet<IPAddress>();
        var firstIsV6 = false;
        var hasFirst = false;

        foreach (var addr in addresses)
        {
            if (addr == null || !seen.Add(addr)) continue;
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                if (!hasFirst) { hasFirst = true; firstIsV6 = false; }
                v4.Add(addr);
            }
            else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (!hasFirst) { hasFirst = true; firstIsV6 = true; }
                v6.Add(addr);
            }
        }

        var result = new List<IPAddress>(Math.Min(maxCandidates, v4.Count + v6.Count));
        if (preferIpv4)
        {
            // 优先放满 IPv4；若同时有 IPv6，在末尾预留 1 个兜底槽位防止纯 IPv4 全挂时无退路
            var v4Limit = v6.Count > 0 && maxCandidates > 1 ? maxCandidates - 1 : maxCandidates;
            for (var i = 0; i < v4.Count && result.Count < v4Limit; i++)
                result.Add(v4[i]);
            for (var i = 0; i < v6.Count && result.Count < maxCandidates; i++)
                result.Add(v6[i]);
            return result;
        }

        // RFC 8305 交错排布：保留首地址族优先，紧随其后交替另一地址族
        var primary = firstIsV6 ? v6 : v4;
        var secondary = firstIsV6 ? v4 : v6;
        var p = 0;
        var s = 0;
        while (result.Count < maxCandidates && (p < primary.Count || s < secondary.Count))
        {
            if (p < primary.Count && result.Count < maxCandidates)
                result.Add(primary[p++]);
            if (s < secondary.Count && result.Count < maxCandidates)
                result.Add(secondary[s++]);
        }
        return result;
    }

    public static ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct) =>
        ConnectWithHappyEyeballsAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            () => SettingsStore.Instance.PreferIpv4,
            ct);

    public static ValueTask<Stream> ConnectWithFixedPreferenceAsync(
        SocketsHttpConnectionContext context,
        bool preferIpv4,
        CancellationToken ct) =>
        ConnectWithHappyEyeballsAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            () => preferIpv4,
            ct);

    private static readonly ConcurrentDictionary<string, (IPAddress[] Addrs, long ExpireTicks)> DohCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<HttpClient> DohHttp = new(() =>
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        }) { Timeout = TimeSpan.FromSeconds(4) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/dns-json,application/json");
        return c;
    });

    private static readonly string[] DohJsonEndpoints =
    {
        "https://223.5.5.5/resolve",
        "https://1.12.12.12/resolve"
    };

    /// <summary>识别 Clash Fake-IP (198.18.0.0/15)、回环及内网保留 IPv4，供诊断标识与 DoH 过滤使用。</summary>
    public static bool IsFakeOrNonPublicIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 0
            || b[0] == 10
            || b[0] == 127
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 198 && (b[1] == 18 || b[1] == 19));
    }

    public static bool IsClashFakeIp(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 198 && (b[1] == 18 || b[1] == 19);
        }
        // Clash Fake-IPv6 默认段 2001:2::/48 或 fc00::/7
        var s = ip.ToString();
        return s.StartsWith("2001:2::", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("fc", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("fd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 直接向纯 IP 国内公共 DoH（阿里 223.5.5.5 / 腾讯 1.12.12.12）查询真实公网 IPv4，
    /// 不依赖系统 DNS，用于常规代理规则漏配 / TUN Fake-IP / 校园网 IPv6 黑洞时的直连容灾。
    /// </summary>
    public static async Task<IPAddress[]> ResolveIpv4ViaDohAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return Array.Empty<IPAddress>();
        if (IPAddress.TryParse(host, out var literal))
            return literal.AddressFamily == AddressFamily.InterNetwork ? new[] { literal } : Array.Empty<IPAddress>();

        var now = Environment.TickCount64;
        if (DohCache.TryGetValue(host, out var cached) && now < cached.ExpireTicks && cached.Addrs.Length > 0)
            return cached.Addrs;

        foreach (var endpoint in DohJsonEndpoints)
        {
            try
            {
                var url = $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A";
                using var resp = await DohHttp.Value.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var parsed = ParseDohIpv4Answers(json);
                if (parsed.Length > 0)
                {
                    DohCache[host] = (parsed, Environment.TickCount64 + 10 * 60 * 1000);
                    return parsed;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 当前 DoH 不可达则顺延尝试下一节点
            }
        }
        return Array.Empty<IPAddress>();
    }

    public static IPAddress[] ParseDohIpv4Answers(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<IPAddress>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                return Array.Empty<IPAddress>();

            var list = new List<IPAddress>();
            var seen = new HashSet<IPAddress>();
            foreach (var item in answers.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeEl) || !typeEl.TryGetInt32(out var recType) || recType != 1)
                    continue;
                if (!item.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.String)
                    continue;
                if (IPAddress.TryParse(dataEl.GetString(), out var ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork &&
                    !IsFakeOrNonPublicIpv4(ip) &&
                    seen.Add(ip))
                {
                    list.Add(ip);
                }
            }
            return list.ToArray();
        }
        catch
        {
            return Array.Empty<IPAddress>();
        }
    }

    /// <summary>
    /// 通过 DoH 解析的真实公网 IPv4 建立 TCP 连接（保留 SocketsHttpHandler 原始主机名 SNI 与完整 TLS 证书链校验）。
    /// </summary>
    public static async ValueTask<Stream> ConnectViaDohIpv4Async(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var addrs = await ResolveIpv4ViaDohAsync(host, ct).ConfigureAwait(false);
        if (addrs.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var candidates = OrderCandidates(addrs, preferIpv4: true, maxCandidates: 4);
        return await ConnectCandidatesWithHappyEyeballsAsync(candidates, port, ct, DefaultStaggerDelayMs).ConfigureAwait(false);
    }

    public static async ValueTask<Stream> ConnectWithHappyEyeballsAsync(
        string host,
        int port,
        Func<bool> preferIpv4Provider,
        CancellationToken ct,
        int staggerDelayMs = DefaultStaggerDelayMs)
    {
        if (IPAddress.TryParse(host, out var literal))
            return await ConnectSingleAsync(literal, port, ct).ConfigureAwait(false);

        var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addrs == null || addrs.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var candidates = OrderCandidates(addrs, preferIpv4Provider());
        if (candidates.Count == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        return await ConnectCandidatesWithHappyEyeballsAsync(candidates, port, ct, staggerDelayMs).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> ConnectCandidatesWithHappyEyeballsAsync(
        IReadOnlyList<IPAddress> candidates,
        int port,
        CancellationToken ct,
        int staggerDelayMs)
    {
        if (candidates.Count == 1)
            return await ConnectSingleAsync(candidates[0], port, ct).ConfigureAwait(false);

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task<(Socket? Sock, Exception? Error)>>(candidates.Count);
        Exception? lastError = null;
        var nextIdx = 0;
        var delayMs = Math.Clamp(staggerDelayMs, 50, 2000);

        async Task<(Socket? Sock, Exception? Error)> TryOneAsync(IPAddress ip)
        {
            var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await sock.ConnectAsync(ip, port, raceCts.Token).ConfigureAwait(false);
                return (sock, null);
            }
            catch (Exception ex)
            {
                try { sock.Dispose(); } catch { }
                return (null, ex);
            }
        }

        try
        {
            while (nextIdx < candidates.Count || pending.Count > 0)
            {
                if (pending.Count == 0 && nextIdx < candidates.Count)
                    pending.Add(TryOneAsync(candidates[nextIdx++]));

                if (nextIdx < candidates.Count)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(raceCts.Token);
                    var delayTask = Task.Delay(delayMs, delayCts.Token);
                    var waitList = new List<Task>(pending.Count + 1);
                    waitList.AddRange(pending);
                    waitList.Add(delayTask);

                    var done = await Task.WhenAny(waitList).ConfigureAwait(false);
                    if (ReferenceEquals(done, delayTask))
                    {
                        if (ct.IsCancellationRequested) break;
                        if (nextIdx < candidates.Count)
                            pending.Add(TryOneAsync(candidates[nextIdx++]));
                        continue;
                    }

                    delayCts.Cancel();
                    var attempt = (Task<(Socket? Sock, Exception? Error)>)done;
                    pending.Remove(attempt);
                    var (sock, err) = await attempt.ConfigureAwait(false);
                    if (sock != null)
                    {
                        raceCts.Cancel();
                        DrainRemainingSockets(pending);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    if (err != null && err is not OperationCanceledException)
                        lastError = err;
                    // 当前候选快速失败时立刻切入下一候选，无需傻等 250ms
                    if (nextIdx < candidates.Count && !ct.IsCancellationRequested)
                        pending.Add(TryOneAsync(candidates[nextIdx++]));
                }
                else
                {
                    var done = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(done);
                    var (sock, err) = await done.ConfigureAwait(false);
                    if (sock != null)
                    {
                        raceCts.Cancel();
                        DrainRemainingSockets(pending);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    if (err != null && err is not OperationCanceledException)
                        lastError = err;
                }
            }
        }
        catch
        {
            raceCts.Cancel();
            DrainRemainingSockets(pending);
            throw;
        }

        raceCts.Cancel();
        DrainRemainingSockets(pending);
        ct.ThrowIfCancellationRequested();
        throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async ValueTask<Stream> ConnectSingleAsync(IPAddress ip, int port, CancellationToken ct)
    {
        var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            await sock.ConnectAsync(ip, port, ct).ConfigureAwait(false);
            return new NetworkStream(sock, ownsSocket: true);
        }
        catch
        {
            try { sock.Dispose(); } catch { }
            throw;
        }
    }

    private static void DrainRemainingSockets(List<Task<(Socket? Sock, Exception? Error)>> remaining)
    {
        if (remaining.Count == 0) return;
        var copy = remaining.ToArray();
        remaining.Clear();
        _ = Task.Run(async () =>
        {
            foreach (var t in copy)
            {
                try
                {
                    var (sock, _) = await t.ConfigureAwait(false);
                    sock?.Dispose();
                }
                catch { }
            }
        });
    }
}
