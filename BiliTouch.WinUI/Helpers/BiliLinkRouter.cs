using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.Utils;
using BiliTouch.WinUI.Services;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 全站统一站内深链路由器：
/// 支持裸 BV/AV/ep/ss/cv/uid/live 以及完整 bilibili.com 与 b23.tv 短链接自动解析，
/// 直接路由到原生播放器、直播间、番剧页、专栏页、动态详情或 UP 主空间，减少跳转内置浏览器。
/// </summary>
public static class BiliLinkRouter
{
    private static readonly Regex BareBvidRegex = new(@"^BV[0-9A-Za-z]{10}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BareCvRegex = new(@"^cv(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BareLiveRegex = new(@"^live[:：]\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BareUidRegex = new(@"^uid[:：]\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, long> MentionMidCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 点击 @用户名 蓝链时跳转到对应 UP 主主页：
    /// 优先使用接口附带的精确 <paramref name="knownMid"/> 或进程内缓存；
    /// 缺失时通过用户搜索接口精确匹配昵称，找不到则平滑回落到搜索页。
    /// </summary>
    public static async Task OpenMentionAsync(string? rawName, long knownMid = 0)
    {
        var name = (rawName ?? "").Trim().TrimStart('@').Trim();
        if (string.IsNullOrEmpty(name)) return;

        if (knownMid > 0)
        {
            MentionMidCache[name] = knownMid;
            AppShell.OpenUserSpace(knownMid, name);
            return;
        }

        if (MentionMidCache.TryGetValue(name, out var cachedMid) && cachedMid > 0)
        {
            AppShell.OpenUserSpace(cachedMid, name);
            return;
        }

        try
        {
            var data = await CoreSvc.Api.SearchAsync(name, 1, ContentKind.User);
            if (data.Ok && data.UserItems.Count > 0)
            {
                var exact = data.UserItems.FirstOrDefault(u =>
                    u.Mid > 0 && string.Equals(u.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                {
                    if (MentionMidCache.Count > 512) MentionMidCache.Clear();
                    MentionMidCache[name] = exact.Mid;
                    AppShell.OpenUserSpace(exact.Mid, exact.Name);
                    return;
                }
            }
        }
        catch { }

        AppShell.OpenSearch(name);
    }

    /// <summary>
    /// 尝试把任意用户输入或站内超链接路由到原生页面。
    /// 若识别成功（或在 <paramref name="fallbackBrowser"/>=true 且是合法网页 URL 时）返回 true；
    /// 若为普通搜索词则返回 false，由调用方继续正常搜索。
    /// </summary>
    public static Task<bool> TryOpenAsync(string? rawInput, string? title = null, bool fallbackBrowser = false)
        => TryOpenCoreAsync(rawInput, title, fallbackBrowser, depth: 0);

    private static async Task<bool> TryOpenCoreAsync(string? rawInput, string? title, bool fallbackBrowser, int depth)
    {
        var text = (rawInput ?? "").Trim();
        if (string.IsNullOrEmpty(text)) return false;

        // 1. 本地视频文件直开
        if (depth == 0 && File.Exists(text))
        {
            AppShell.OpenLocalVideo(text, Path.GetFileName(text));
            return true;
        }

        // 2. b23.tv / b22.top / bili2233.cn 短链接展开后再路由（最多展开 1 层防止环）
        if (depth == 0 && UrlParser.IsB23ShortUrl(text))
        {
            var resolved = await CoreSvc.Api.ResolveShortUrlAsync(text);
            if (!string.IsNullOrWhiteSpace(resolved) && !string.Equals(resolved, text, StringComparison.OrdinalIgnoreCase))
            {
                if (await TryOpenCoreAsync(resolved, title, fallbackBrowser, depth + 1))
                    return true;
            }
            if (fallbackBrowser && LinkLauncher.IsWebUrl(text))
            {
                AppShell.OpenBrowser(text, title);
                return true;
            }
            return false;
        }

        // 3. BV 号（裸号或 URL 内含 BV）
        if (BareBvidRegex.IsMatch(text))
        {
            AppShell.OpenBvid(text, title);
            return true;
        }
        var bvid = UrlParser.ExtractBvid(text);
        if (!string.IsNullOrWhiteSpace(bvid))
        {
            AppShell.OpenBvid(bvid, title);
            return true;
        }

        // 4. 旧版 AV 号（av170001 或 /video/av170001）
        var aid = UrlParser.ExtractAvid(text);
        if (aid is > 0)
        {
            var (ok, resolvedBv, resolvedTitle) = await CoreSvc.Api.ResolveAidToBvidAsync(aid.Value);
            if (ok && !string.IsNullOrWhiteSpace(resolvedBv))
            {
                AppShell.OpenBvid(resolvedBv, string.IsNullOrWhiteSpace(title) ? resolvedTitle : title);
                return true;
            }
        }

        // 5. 番剧剧集 ep / 季 ss
        var epId = UrlParser.ExtractEpId(text);
        if (epId is > 0)
        {
            AppShell.OpenBangumi(0, epId.Value);
            return true;
        }
        var seasonId = UrlParser.ExtractSeasonId(text);
        if (seasonId is > 0)
        {
            AppShell.OpenBangumi(seasonId.Value, 0);
            return true;
        }

        // 6. 直播间（live.bilibili.com/12345 或 live:12345）
        var liveMatch = BareLiveRegex.Match(text);
        if (liveMatch.Success && long.TryParse(liveMatch.Groups[1].Value, out var bareRoom) && bareRoom > 0)
        {
            AppShell.OpenLiveRoom(bareRoom, title);
            return true;
        }
        var roomId = UrlParser.ExtractLiveRoomId(text);
        if (roomId is > 0)
        {
            AppShell.OpenLiveRoom(roomId.Value, title);
            return true;
        }

        // 7. 专栏 cv / 图文 Opus
        var cvMatch = BareCvRegex.Match(text);
        if (cvMatch.Success)
        {
            AppShell.OpenArticle("cv" + cvMatch.Groups[1].Value, title);
            return true;
        }
        var cvId = UrlParser.ExtractArticleId(text);
        if (!string.IsNullOrWhiteSpace(cvId))
        {
            AppShell.OpenArticle("cv" + cvId, title);
            return true;
        }
        var opusId = UrlParser.ExtractOpusId(text);
        if (!string.IsNullOrWhiteSpace(opusId))
        {
            AppShell.OpenArticle(opusId, title);
            return true;
        }

        // 8. 动态详情（t.bilibili.com/1234567890...）
        var dynId = UrlParser.ExtractDynamicId(text);
        if (!string.IsNullOrWhiteSpace(dynId))
        {
            AppShell.OpenDynamicDetail(new DynamicItem { Id = dynId, DetailUrl = $"https://t.bilibili.com/{dynId}" });
            return true;
        }

        // 9. UP 主空间（uid:12345 或 space.bilibili.com/12345）
        var uidMatch = BareUidRegex.Match(text);
        if (uidMatch.Success && long.TryParse(uidMatch.Groups[1].Value, out var bareUid) && bareUid > 0)
        {
            AppShell.OpenUserSpace(bareUid, title);
            return true;
        }
        var uidStr = UrlParser.ExtractUid(text);
        if (!string.IsNullOrWhiteSpace(uidStr) && long.TryParse(uidStr, out var uid) && uid > 0)
        {
            AppShell.OpenUserSpace(uid, title);
            return true;
        }

        // 10. 兜底内置浏览器（仅在点击外链/通知链接等明确为链接的场景启用）
        if (fallbackBrowser && LinkLauncher.IsWebUrl(text))
        {
            AppShell.OpenBrowser(text, title);
            return true;
        }
        return false;
    }
}
