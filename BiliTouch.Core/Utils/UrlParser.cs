using System;
using System.Text.RegularExpressions;

namespace BiliTouch.Utils;

/// <summary>B 站 URL 解析器: 提取 bvid / uid / keyword 等参数</summary>
public static class UrlParser
{
    private static readonly Regex BvidRegex = new(@"/(BV[0-9A-Za-z]{10})", RegexOptions.Compiled);
    private static readonly Regex AvidRegex = new(@"(?:/|^)av(\d+)(?:/|\?|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EpRegex = new(@"(?:/|^)ep(\d+)(?:/|\?|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonRegex = new(@"(?:/|^)ss(\d+)(?:/|\?|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LiveRoomRegex = new(@"^/(?:blanc/|h5/)?(\d+)(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DynamicIdRegex = new(@"^/(\d{10,})(?:/|$)", RegexOptions.Compiled);
    private static readonly Regex UidRegex = new(@"/space/(\d+)", RegexOptions.Compiled);
    private static readonly Regex SpaceHostUidRegex = new(@"^/(\d+)(?:/|$)", RegexOptions.Compiled);
    private static readonly Regex CvRegex = new(@"/read/cv(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OpusRegex = new(@"/opus/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 把"可能是完整 URL、也可能是不带协议的裸路径"的串解析成 <see cref="Uri"/>。
    ///
    /// 三个提取方法(视频/UP/关键词)面对的是同一批输入 —— 剪贴板里粘来的、网页版复制的、
    /// 只带了 `//` 的 —— 所以容错规则只该有一份, 否则迟早出现"BV 号能提取、关键词却提取不到"。
    /// 解析不出来就让调用方返回 null(降级), 不抛异常。
    /// </summary>
    private static bool TryParseUri(string urlOrUri, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(urlOrUri)) return false;
        var trimmed = urlOrUri.Trim();
        try
        {
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                uri = new Uri(trimmed);
            else if (trimmed.StartsWith("//", StringComparison.Ordinal))
                uri = new Uri("https:" + trimmed);
            else if (trimmed.StartsWith("/", StringComparison.Ordinal))
                uri = new Uri("https://www.bilibili.com" + trimmed);
            else
                uri = new Uri("https://" + trimmed);
            return true;
        }
        catch
        {
            // 空串 / 只给了相对路径 / 协议名非法 —— 都算"不是链接", 交给调用方降级
            return false;
        }
    }

    /// <summary>提取视频 BV 号</summary>
    public static string? ExtractBvid(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        var m = BvidRegex.Match(uri.AbsolutePath);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>提取 UP 主 uid(space.bilibili.com/{mid} 或 /space/{mid})</summary>
    public static string? ExtractUid(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        if (uri.Host.Equals("space.bilibili.com", StringComparison.OrdinalIgnoreCase))
        {
            var hostMatch = SpaceHostUidRegex.Match(uri.AbsolutePath);
            if (hostMatch.Success) return hostMatch.Groups[1].Value;
        }
        var m = UidRegex.Match(uri.AbsolutePath);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>提取专栏 cv 号(www.bilibili.com/read/cv123456)</summary>
    public static string? ExtractArticleId(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        var m = CvRegex.Match(uri.AbsolutePath);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>提取图文动态 Opus 号(www.bilibili.com/opus/123456)</summary>
    public static string? ExtractOpusId(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        var m = OpusRegex.Match(uri.AbsolutePath);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>提取 AV 号（如 av170001 或 https://www.bilibili.com/video/av170001）。</summary>
    public static long? ExtractAvid(string urlOrUri)
    {
        if (string.IsNullOrWhiteSpace(urlOrUri)) return null;
        var trimmed = urlOrUri.Trim();
        var bare = AvidRegex.Match(trimmed);
        if (bare.Success && long.TryParse(bare.Groups[1].Value, out var bareAid) && bareAid > 0)
            return bareAid;
        if (!TryParseUri(trimmed, out var uri)) return null;
        var m = AvidRegex.Match(uri.AbsolutePath);
        return m.Success && long.TryParse(m.Groups[1].Value, out var aid) && aid > 0 ? aid : null;
    }

    /// <summary>提取番剧剧集 ep 号（如 ep123456 或 /bangumi/play/ep123456）。</summary>
    public static long? ExtractEpId(string urlOrUri)
    {
        if (string.IsNullOrWhiteSpace(urlOrUri)) return null;
        var trimmed = urlOrUri.Trim();
        if (Regex.IsMatch(trimmed, @"^ep\d+$", RegexOptions.IgnoreCase) && long.TryParse(trimmed[2..], out var bareEp) && bareEp > 0)
            return bareEp;
        if (!TryParseUri(trimmed, out var uri)) return null;
        var m = EpRegex.Match(uri.AbsolutePath);
        return m.Success && long.TryParse(m.Groups[1].Value, out var ep) && ep > 0 ? ep : null;
    }

    /// <summary>提取番剧季 ss 号（如 ss12345 或 /bangumi/play/ss12345）。</summary>
    public static long? ExtractSeasonId(string urlOrUri)
    {
        if (string.IsNullOrWhiteSpace(urlOrUri)) return null;
        var trimmed = urlOrUri.Trim();
        if (Regex.IsMatch(trimmed, @"^ss\d+$", RegexOptions.IgnoreCase) && long.TryParse(trimmed[2..], out var bareSs) && bareSs > 0)
            return bareSs;
        if (!TryParseUri(trimmed, out var uri)) return null;
        var m = SeasonRegex.Match(uri.AbsolutePath);
        return m.Success && long.TryParse(m.Groups[1].Value, out var ss) && ss > 0 ? ss : null;
    }

    /// <summary>提取直播间房号（live.bilibili.com/123456）。</summary>
    public static long? ExtractLiveRoomId(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        if (!uri.Host.Equals("live.bilibili.com", StringComparison.OrdinalIgnoreCase)) return null;
        var m = LiveRoomRegex.Match(uri.AbsolutePath);
        return m.Success && long.TryParse(m.Groups[1].Value, out var room) && room > 0 ? room : null;
    }

    /// <summary>提取动态 ID（t.bilibili.com/1234567890123 或 m.bilibili.com/dynamic/1234567890123）。</summary>
    public static string? ExtractDynamicId(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        if (uri.Host.Equals("t.bilibili.com", StringComparison.OrdinalIgnoreCase))
        {
            var m = DynamicIdRegex.Match(uri.AbsolutePath);
            if (m.Success) return m.Groups[1].Value;
        }
        var m2 = Regex.Match(uri.AbsolutePath, @"^/dynamic/(\d{10,})(?:/|$)", RegexOptions.IgnoreCase);
        return m2.Success ? m2.Groups[1].Value : null;
    }

    /// <summary>判断是否为 b23.tv / b22.top / bili2233.cn 短链。</summary>
    public static bool IsB23ShortUrl(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return false;
        return uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("b22.top", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("bili2233.cn", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从 /search?... 中提取 keyword(手动解析, 不依赖 System.Web)</summary>
    public static string? ExtractKeyword(string urlOrUri)
    {
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        try
        {
            var q = uri.Query.TrimStart('?');
            foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq < 0) continue;
                var key = Uri.UnescapeDataString(pair[..eq]);
                if (key != "keyword") continue;
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
            return null;
        }
        catch
        {
            // 查询串里的转义是坏的(非法百分号编码): 当作"没提取到关键词", 让调用方走普通搜索
            return null;
        }
    }

    /// <summary>
    /// 从完整 URL(或带 <c>//</c> 的 URL)的查询串中读取一个整数参数(例如 playurl 的 <c>deadline</c>)。
    /// 找不到、格式无效或 URL 解析失败一律返回 null。
    /// </summary>
    public static long? ExtractQueryLong(string? urlOrUri, string paramName)
    {
        if (string.IsNullOrEmpty(urlOrUri) || string.IsNullOrEmpty(paramName)) return null;
        if (!TryParseUri(urlOrUri, out var uri)) return null;
        try
        {
            var q = uri.Query.TrimStart('?');
            foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq < 0) continue;
                var key = Uri.UnescapeDataString(pair[..eq]);
                if (!string.Equals(key, paramName, StringComparison.Ordinal)) continue;
                var raw = Uri.UnescapeDataString(pair[(eq + 1)..]);
                return long.TryParse(raw, out var value) ? value : null;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}