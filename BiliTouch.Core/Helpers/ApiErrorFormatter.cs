using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;

namespace BiliTouch.Helpers;

/// <summary>
/// 统一的网络异常与 B 站业务错误码归因格式化器：
/// 将底层 Socket / TLS / HTTP / 超时 / 系统代理 / B 站风控与稿件状态码转为清晰、可操作的中文提示。
/// </summary>
public static class ApiErrorFormatter
{
    private static readonly Uri DefaultProbeUri = new("https://api.bilibili.com/");

    /// <summary>探测系统默认代理是否对目标域名生效。</summary>
    public static (bool HasProxy, string? ProxyAddress) DescribeSystemProxy(Uri? targetUri = null)
    {
        try
        {
            var uri = targetUri ?? DefaultProbeUri;
            var proxy = WebRequest.DefaultWebProxy;
            if (proxy == null || proxy.IsBypassed(uri)) return (false, null);
            var proxyUri = proxy.GetProxy(uri);
            if (proxyUri == null || string.Equals(proxyUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                return (false, null);
            var portPart = proxyUri.IsDefaultPort ? "" : $":{proxyUri.Port}";
            return (true, $"{proxyUri.Scheme}://{proxyUri.Host}{portPart}");
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>判断异常是否属于可快速重试一次的瞬时连接/超时故障（如平板休眠唤醒后的半开连接）。</summary>
    public static bool IsTransientNetworkException(Exception ex)
    {
        if (ex is TaskCanceledException or TimeoutException) return true;
        if (FindInner<SocketException>(ex) is { } sock)
        {
            return sock.SocketErrorCode is SocketError.TimedOut
                or SocketError.ConnectionReset
                or SocketError.ConnectionAborted
                or SocketError.Shutdown
                or SocketError.TryAgain
                or SocketError.Interrupted;
        }
        if (ex is HttpRequestException hre)
        {
            if (hre.StatusCode is HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout
                or HttpStatusCode.RequestTimeout)
                return true;
            if (hre.StatusCode == null && FindInner<AuthenticationException>(ex) == null)
                return ex.InnerException is System.IO.IOException;
        }
        return false;
    }

    /// <summary>将网络层异常转换为带明确根因的中文提示。</summary>
    public static string DescribeException(Exception ex, Uri? requestUri = null, string? proxyOverride = null)
    {
        string? proxyAddr = proxyOverride;
        bool hasProxy = !string.IsNullOrWhiteSpace(proxyAddr);
        if (!hasProxy && proxyOverride == null)
            (hasProxy, proxyAddr) = DescribeSystemProxy(requestUri);

        if (FindInner<AuthenticationException>(ex) != null)
            return hasProxy
                ? $"HTTPS/TLS 握手失败（请检查系统时间或系统代理 {proxyAddr} 证书拦截）"
                : "HTTPS/TLS 证书握手失败（请检查系统时间或安全软件拦截）";

        if (FindInner<SocketException>(ex) is { } sock)
        {
            return sock.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain
                    => hasProxy
                        ? $"DNS 解析失败（无法解析目标域名，请检查网络或代理 {proxyAddr} DNS 设置）"
                        : "DNS 解析失败（无法解析 B 站域名，请检查网络连接或 DNS）",
                SocketError.ConnectionRefused
                    => hasProxy
                        ? $"连接被系统代理拒绝（{proxyAddr}），请检查代理软件是否正在运行"
                        : "连接被服务器拒绝，请稍后重试或点击「排查原因」",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown
                    => "当前网络不可达（请检查 Wi-Fi / 移动网络是否已连接）",
                SocketError.ConnectionReset or SocketError.ConnectionAborted
                    => hasProxy
                        ? $"网络连接被中断/重置（系统代理 {proxyAddr} 可能断流或分流异常）"
                        : "网络连接被中断/重置（网络波动或休眠后连接失效，请重试）",
                SocketError.TimedOut
                    => hasProxy
                        ? $"TCP 连接超时（检测到系统代理 {proxyAddr}，建议将 B 站设为直连）"
                        : "TCP 连接超时（可能受网络波动、防火墙或 IPv6 异常影响）",
                _ => $"网络套接字异常 ({sock.SocketErrorCode})：{sock.Message}"
            };
        }

        if (ex is HttpRequestException hre && hre.StatusCode.HasValue)
            return DescribeHttpStatus(hre.StatusCode.Value);

        if (ex is TaskCanceledException or TimeoutException)
        {
            var isConnectPhase = (ex.Message?.Contains("ConnectTimeout", StringComparison.OrdinalIgnoreCase) == true)
                || (ex.InnerException?.Message?.Contains("connect", StringComparison.OrdinalIgnoreCase) == true);
            var phase = isConnectPhase ? "建立连接超时" : "等待服务器响应超时";
            return hasProxy
                ? $"网络请求超时（{phase} · 已检测到系统代理 {proxyAddr}，建议排查代理分流）"
                : $"网络请求超时（{phase} · 可重试或点击「排查原因」检测网络）";
        }

        return hasProxy
            ? $"网络请求失败（代理 {proxyAddr}）：{ex.Message}"
            : $"网络请求失败：{ex.Message}";
    }

    /// <summary>解释非 200 或返回 HTML/非 JSON 响应体时的 HTTP 状态原因。</summary>
    public static string DescribeHttpNonJson(HttpStatusCode statusCode, string? bodyPreview = null)
    {
        if (statusCode != HttpStatusCode.OK)
            return DescribeHttpStatus(statusCode);
        if (!string.IsNullOrEmpty(bodyPreview) &&
            (bodyPreview.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
             bodyPreview.Contains("<!doctype", StringComparison.OrdinalIgnoreCase)))
        {
            return "服务端返回了网页而非 JSON（可能触发风控验证或被网关/校园网劫持）";
        }
        return "接口响应解析失败（HTTP 200，非标准 JSON）";
    }

    /// <summary>将 HTTP 状态码转为简洁中文原因。</summary>
    public static string DescribeHttpStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code switch
        {
            403 => "HTTP 403 访问被拒绝（可能缺少权限或触发防盗链/风控）",
            404 => "HTTP 404 接口或资源不存在",
            412 => "HTTP 412 请求过于频繁，已被 B 站 IP 限流，请稍候再试",
            429 => "HTTP 429 请求过于频繁，请稍候再试",
            502 => "HTTP 502 网关异常（服务端或代理节点暂时不可用）",
            503 => "HTTP 503 服务暂时不可用，请稍后重试",
            504 => "HTTP 504 网关超时（服务端或代理响应过慢）",
            _ => $"HTTP {code} 请求异常 ({statusCode})"
        };
    }

    /// <summary>将 B 站业务错误码映射为清晰可读的中文说明。</summary>
    public static string DescribeBiliCode(int code, string? rawMessage = null)
    {
        var cleanMsg = rawMessage?.Trim();
        return code switch
        {
            0 => "正常",
            -1 or -2 => !string.IsNullOrEmpty(cleanMsg) ? cleanMsg : "网络或响应异常",
            -101 => "需要登录 B 站账号后观看 (-101)",
            -352 => "触发 B 站风控校验 (-352)，建议登录账号或暂停代理节点后重试",
            -400 => !string.IsNullOrEmpty(cleanMsg) ? $"请求参数错误：{cleanMsg} (-400)" : "请求参数错误 (-400)",
            -403 => !string.IsNullOrEmpty(cleanMsg) ? $"访问权限不足：{cleanMsg} (-403)" : "访问权限不足 (-403)",
            -404 => "稿件不存在或已被删除 (-404)",
            -412 => "当前网络请求过于频繁，已被 B 站 IP 限流 (-412)，请稍候再试",
            -10403 => "受地区版权限制，当前地区/节点无法观看 (-10403)",
            62002 => "稿件不可见（可能已下架、锁定或设为私密）(62002)",
            62004 => "稿件正在审核中，暂不可观看 (62004)",
            62012 => "稿件仅 UP 主本人可见 (62012)",
            87007 or 87008 => !string.IsNullOrEmpty(cleanMsg) ? $"{cleanMsg} (充电专属/付费受限 {code})" : $"该内容为充电专属或付费受限 ({code})",
            _ => !string.IsNullOrEmpty(cleanMsg) ? $"{cleanMsg} (code {code})" : $"接口返回异常 (code {code})"
        };
    }

    private static T? FindInner<T>(Exception? ex) where T : Exception
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is T hit) return hit;
        }
        return null;
    }
}
