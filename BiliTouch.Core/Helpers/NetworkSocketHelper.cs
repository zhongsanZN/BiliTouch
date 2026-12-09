using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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
