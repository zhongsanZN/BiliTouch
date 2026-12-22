using System;
using System.IO;

namespace BiliTouch.Helpers;

/// <summary>图片二进制头部魔数识别结果。</summary>
public enum ImageBytesFormat
{
    Unknown = 0,
    Jpeg,
    Png,
    Gif,
    Bmp,
    Webp,
    Avif
}

/// <summary>
/// B 站图片 URL 规范化、格式魔数嗅探与跨系统 WIC 兼容降级纯函数工具：
/// - 在缺少 Microsoft Store「WebP 图像扩展」的 Windows 10 LTSC 2021 / Server / 精简版系统上，
///   系统 WIC 仅内置 JPEG / PNG / GIF / BMP 解码器，无法解码任何 WebP / AVIF；
/// - 本工具根据运行期 WIC 探测能力统一决定 BFS 缩略图后缀与已带 @webp/@avif URL 的服务端实时转码策略，
///   确保所有封面、头像、番剧海报、动态图、评论表情与原图预览在无 WebP 扩展的机器上均可正常加载。
/// </summary>
public static class BiliImageUrlHelper
{
    /// <summary>最小合法 1×1 无损 WebP（VP8L，38 字节），供 WIC 实证解码探测使用。</summary>
    public static ReadOnlySpan<byte> MinimalValidWebpBytes => new byte[]
    {
        0x52, 0x49, 0x46, 0x46, 0x1E, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x4C,
        0x11, 0x00, 0x00, 0x00, 0x2F, 0x00, 0x00, 0x00,
        0x00, 0x07, 0xD0, 0xFF, 0xFE, 0xF7, 0xBF, 0xFF,
        0x81, 0x88, 0xE8, 0x7F, 0x00, 0x00
    };

    /// <summary>最小合法 2×2 有损 WebP（VP8，60 字节），供 Win11+ WIC 双模实证解码探测使用。</summary>
    public static ReadOnlySpan<byte> MinimalValidLossyWebpBytes => new byte[]
    {
        0x52, 0x49, 0x46, 0x46, 0x34, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x20,
        0x28, 0x00, 0x00, 0x00, 0x70, 0x01, 0x00, 0x9D,
        0x01, 0x2A, 0x02, 0x00, 0x02, 0x00, 0x01, 0x40,
        0x26, 0x25, 0xA0, 0x02, 0x74, 0x01, 0x75, 0x00,
        0x00, 0xFE, 0xED, 0xEC, 0xBF, 0xDE, 0xFF, 0xEC,
        0xAC, 0x7F, 0xFE, 0x95, 0x8F, 0xFF, 0xD2, 0xB1,
        0xFB, 0x94, 0x00, 0x00
    };

    /// <summary>
    /// Windows 10 全系（含 LTSC 2021 Build 19044 / 22H2 Build 19045，Build &lt; 22000）默认跳过 WebP/AVIF，
    /// 统一使用原生内置 WIC 的 JPEG/PNG，彻底规避精简版系统缺失或半残 WebP 扩展造成的封面空白。
    /// Windows 11（Build &gt;= 22000）保留实证探测通过后的 WebP 支持。
    /// </summary>
    public static bool ShouldDefaultDisableWebpForOsBuild(int osBuild) => osBuild > 0 && osBuild < 22000;

    /// <summary>
    /// 判断 URL 是否已由 B 站 BFS 服务端按宽度缩略（例如 @480w.jpg / @160w.png / @672w_378h_1c.jpg）。
    /// 对此类已缩略的小图无需再给 WinUI BitmapImage 传 DecodePixelWidth，可直接走与本地皮肤图完全一致的原生解码路径。
    /// </summary>
    public static bool IsServerDownscaledBfsUrl(string? url)
    {
        if (!IsBiliBfsUrl(url)) return false;
        SplitPathAndSuffix(url!, out var pathPart, out _);
        var lastSlash = pathPart.LastIndexOf('/');
        var atIdx = lastSlash >= 0 ? pathPart.IndexOf('@', lastSlash + 1) : -1;
        if (atIdx < 0 || atIdx + 1 >= pathPart.Length) return false;

        var transform = pathPart.AsSpan(atIdx + 1);
        var i = 0;
        while (i < transform.Length)
        {
            if (char.IsDigit(transform[i]))
            {
                var start = i;
                while (i < transform.Length && char.IsDigit(transform[i])) i++;
                if (i < transform.Length && (transform[i] == 'w' || transform[i] == 'W'))
                {
                    if (int.TryParse(transform[start..i], out var width) && width > 0 && width <= 1024)
                        return true;
                }
            }
            else
            {
                i++;
            }
        }
        return false;
    }

    /// <summary>通过前 16~32 字节魔数识别常见图片容器格式（同时过滤 HTML/JSON 等非图片脏响应）。</summary>
    public static ImageBytesFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ImageBytesFormat.Jpeg;

        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return ImageBytesFormat.Png;

        if (data.Length >= 6 &&
            data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
            data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') &&
            data[5] == (byte)'a')
            return ImageBytesFormat.Gif;

        if (data.Length >= 12 &&
            data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
            return ImageBytesFormat.Webp;

        if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
            return ImageBytesFormat.Bmp;

        if (data.Length >= 12 &&
            data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p')
        {
            if (MatchesFourCc(data.Slice(8, 4), "avif") || MatchesFourCc(data.Slice(8, 4), "avis"))
                return ImageBytesFormat.Avif;

            // ISOBMFF 兼容品牌列表（从 offset 16 起每 4 字节一个品牌），识别 major_brand=mif1/msf1 的 AVIF
            var boxSize = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
            var limit = Math.Min(data.Length, boxSize > 16 && boxSize <= 64 ? boxSize : data.Length);
            for (var off = 16; off + 4 <= limit; off += 4)
            {
                if (MatchesFourCc(data.Slice(off, 4), "avif") || MatchesFourCc(data.Slice(off, 4), "avis"))
                    return ImageBytesFormat.Avif;
            }
        }

        return ImageBytesFormat.Unknown;
    }

    private static bool MatchesFourCc(ReadOnlySpan<byte> slice, string fourCc) =>
        slice.Length >= 4 &&
        slice[0] == (byte)fourCc[0] &&
        slice[1] == (byte)fourCc[1] &&
        slice[2] == (byte)fourCc[2] &&
        slice[3] == (byte)fourCc[3];

    /// <summary>只读文件前 32 字节判断本地图片真实格式（安全吞掉 I/O 异常）。</summary>
    public static ImageBytesFormat DetectFileFormat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return ImageBytesFormat.Unknown;
        try
        {
            if (!File.Exists(path)) return ImageBytesFormat.Unknown;
            Span<byte> header = stackalloc byte[32];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = fs.Read(header);
            return read > 0 ? DetectFormat(header[..read]) : ImageBytesFormat.Unknown;
        }
        catch
        {
            return ImageBytesFormat.Unknown;
        }
    }

    /// <summary>当前系统 WIC 能力组合下该图片格式是否可直接由 BitmapImage 解码。</summary>
    public static bool IsSupportedFormat(ImageBytesFormat format, bool supportsWebp, bool supportsAvif = false) =>
        format switch
        {
            ImageBytesFormat.Jpeg or ImageBytesFormat.Png or ImageBytesFormat.Gif or ImageBytesFormat.Bmp => true,
            ImageBytesFormat.Webp => supportsWebp,
            ImageBytesFormat.Avif => supportsAvif,
            _ => false
        };

    /// <summary>按真实格式返回标准本地缓存扩展名。</summary>
    public static string ExtensionForFormat(ImageBytesFormat format) =>
        format switch
        {
            ImageBytesFormat.Png => ".png",
            ImageBytesFormat.Gif => ".gif",
            ImageBytesFormat.Webp => ".webp",
            ImageBytesFormat.Avif => ".avif",
            ImageBytesFormat.Bmp => ".bmp",
            _ => ".jpg"
        };

    /// <summary>判断是否为 B 站 BFS 图片服务地址（支持 @宽w.格式 服务端实时缩略与转码）。</summary>
    public static bool IsBiliBfsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;
        var host = uri.Host;
        var isHdslb = host.Equals("hdslb.com", StringComparison.OrdinalIgnoreCase) ||
                      host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase);
        return isHdslb && uri.AbsolutePath.StartsWith("/bfs/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 规范化图片地址，并根据 WIC 解码能力决定 B 站 BFS 的缩略与转码格式：
    /// 1) 协议统一升级为 https://（本地路径原样保留）；
    /// 2) 仅对 B 站 BFS 原始图片（decodeWidth ∈ [1, 640] 且非 .gif）追加轻量缩略后缀：
    ///    - 系统支持 WebP 时继续使用 @160w.webp / @480w.webp；
    ///    - 系统不支持 WebP（如 Win10 LTSC 2021）时自动切为 @160w.jpg / @480w.jpg，
    ///      且对需要透明通道的小尺寸 PNG / 表情 / 头像保留 @160w.png；
    /// 3) 若原始 BFS URL 本身就带有 .webp / .avif 或 @...webp / @...avif，且系统不支持对应解码器，
    ///    自动改写为 BFS 实时转码的 .jpg / .png 地址（包括原图预览 decodeWidth=0）。
    /// </summary>
    public static string NormalizeImageUrl(string? url, int decodeWidth, bool allowWebp, bool allowAvif = false)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return "";
        if (u.StartsWith("//", StringComparison.Ordinal)) u = "https:" + u;
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) u = "https://" + u[7..];

        if (!u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !IsBiliBfsUrl(u))
            return u;

        SplitPathAndSuffix(u, out var pathPart, out var suffixPart);
        var lastSlash = pathPart.LastIndexOf('/');
        var atIdx = lastSlash >= 0 ? pathPart.IndexOf('@', lastSlash + 1) : -1;

        if (atIdx > 0)
        {
            // URL 已经带有 BFS 处理参数（如 foo.jpg@672w_378h_1c.webp 或 foo.png@120w.avif）
            var originPath = pathPart[..atIdx];
            var transform = pathPart[(atIdx + 1)..];
            if (!allowWebp && transform.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                var safeExt = ResolveCompatibleExtension(originPath, decodeWidth);
                return originPath + "@" + transform[..^5] + safeExt + suffixPart;
            }
            if (!allowAvif && transform.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
            {
                var safeExt = ResolveCompatibleExtension(originPath, decodeWidth);
                return originPath + "@" + transform[..^5] + safeExt + suffixPart;
            }
            return u;
        }

        // 不带 @ 的原始 BFS 路径：动图 GIF 保持原样以免丢失动画帧
        if (pathPart.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            return u;

        if (decodeWidth > 0 && decodeWidth <= 640)
        {
            var targetW = decodeWidth <= 140 ? 160 : 480;
            var ext = allowWebp ? ".webp" : ResolveCompatibleExtension(pathPart, decodeWidth);
            return pathPart + $"@{targetW}w{ext}" + suffixPart;
        }

        // 大图/原图预览（decodeWidth <= 0 或 > 640）：若源文件本身是 .webp / .avif 且系统无法解码，
        // 交由 BFS 原尺寸实时转码（@.jpg / @.png）
        if ((!allowWebp && pathPart.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) ||
            (!allowAvif && pathPart.EndsWith(".avif", StringComparison.OrdinalIgnoreCase)))
        {
            var safeExt = ResolveCompatibleExtension(pathPart, decodeWidth);
            return pathPart + "@" + safeExt + suffixPart;
        }

        return u;
    }

    /// <summary>
    /// 在不支持 WebP/AVIF 的系统上选择最合适的原生 WIC 输出扩展名：
    /// - 对可能携带透明通道的 PNG（原图预览、小尺寸头像/表情、emote/garb/face 等目录）保留 .png；
    /// - 对视频封面、番剧大海报、专栏大封面、动态图及非 PNG 源文件输出 .jpg（体积极小且全平台原生硬/软解）。
    /// </summary>
    public static string ResolveCompatibleExtension(string originPath, int decodeWidth)
    {
        if (originPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            if (decodeWidth <= 180 ||
                originPath.Contains("/bfs/emote/", StringComparison.OrdinalIgnoreCase) ||
                originPath.Contains("/bfs/garb/", StringComparison.OrdinalIgnoreCase) ||
                originPath.Contains("/bfs/activity-plat/", StringComparison.OrdinalIgnoreCase) ||
                originPath.Contains("/bfs/face/", StringComparison.OrdinalIgnoreCase) ||
                originPath.Contains("/bfs/sycp/", StringComparison.OrdinalIgnoreCase))
            {
                return ".png";
            }
        }
        return ".jpg";
    }

    /// <summary>
    /// 构造强制 BFS 服务端输出原生 JPEG/PNG 的回退地址：
    /// 用于“URL 后缀写着 .jpg 但实际内容是 WebP/AVIF”或 WIC 解码失败后的二次自愈。
    /// </summary>
    public static string? BuildCompatibleFallbackUrl(string? url, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var u = url.Trim();
        if (u.StartsWith("//", StringComparison.Ordinal)) u = "https:" + u;
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) u = "https://" + u[7..];
        if (!IsBiliBfsUrl(u)) return null;

        // 1) 若原本允许了 WebP/AVIF 或自带 @...webp/@...avif，先按严格兼容模式规范化
        var strict = NormalizeImageUrl(u, decodeWidth, allowWebp: false, allowAvif: false);
        if (!strict.Equals(u, StringComparison.OrdinalIgnoreCase))
            return strict;

        SplitPathAndSuffix(u, out var pathPart, out var suffixPart);
        var lastSlash = pathPart.LastIndexOf('/');
        var atIdx = lastSlash >= 0 ? pathPart.IndexOf('@', lastSlash + 1) : -1;

        if (atIdx < 0)
        {
            // 裸 BFS URL（例如 decodeWidth=720 或 0 的 .jpg），但实际字节是 WebP/AVIF：强制追加 @.jpg / @.png 让 BFS 重编码
            if (pathPart.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return null;
            var safeExt = ResolveCompatibleExtension(pathPart, decodeWidth);
            return pathPart + "@" + safeExt + suffixPart;
        }

        // 若已经带了 @...jpg / @...png 依然解码失败，最后尝试剥离 @ 参数回到原始非 WebP/AVIF 地址
        var originPath = pathPart[..atIdx];
        if (!originPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) &&
            !originPath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
        {
            return originPath + suffixPart;
        }

        return null;
    }

    /// <summary>
    /// 根据 URL 路径末段（忽略 ?query 与 #fragment）确定磁盘缓存扩展名，
    /// 避免 foo.png@480w.jpg 或 foo.webp@480w.jpg 被 Contains() 误判成原扩展名。
    /// </summary>
    public static string ResolveCacheExtension(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return ".jpg";
        SplitPathAndSuffix(url, out var pathPart, out _);
        if (pathPart.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return ".webp";
        if (pathPart.EndsWith(".avif", StringComparison.OrdinalIgnoreCase)) return ".avif";
        if (pathPart.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return ".png";
        if (pathPart.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return ".gif";
        if (pathPart.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)) return ".bmp";
        return ".jpg";
    }

    private static void SplitPathAndSuffix(string url, out string pathPart, out string suffixPart)
    {
        var q = url.IndexOf('?');
        var h = url.IndexOf('#');
        var cut = -1;
        if (q >= 0 && h >= 0) cut = Math.Min(q, h);
        else if (q >= 0) cut = q;
        else if (h >= 0) cut = h;

        if (cut >= 0)
        {
            pathPart = url[..cut];
            suffixPart = url[cut..];
        }
        else
        {
            pathPart = url;
            suffixPart = "";
        }
    }
}
