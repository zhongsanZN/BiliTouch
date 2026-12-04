using System;
using System.Collections.Generic;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;
using BiliTouch.Utils;

/// <summary>
/// v0.4.3 全面审查 P0/P1 与功能补全回归测试（--v043-fixes，并纳入 --ci）：
/// 覆盖 WBI 32 位 mixin_key 官方测试向量、HTML 实体解码（&amp;quot; 等）、
/// SponsorBlock 按分 P cid 与分类过滤、高能弹幕突发不丢弃、LinkLauncher URL 白名单防命令注入、
/// UrlParser 全形态深链解析（AV/ep/ss/live/dynamic/b23）、SRT/VTT 本地字幕解析。
/// </summary>
internal static class V043AuditFixesTests
{
    public static void Run(Action<bool, string> check)
    {
        TestWbiMixinKey32Chars(check);
        TestStripHtmlEntityDecoding(check);
        TestSponsorBlockSelectCidAndCategories(check);
        TestDanmakuBurstNoDrop(check);
        TestLinkLauncherSchemeWhitelist(check);
        TestUrlParserDeepLinks(check);
        TestSubtitleParserSrtAndVtt(check);
    }

    private static void TestWbiMixinKey32Chars(Action<bool, string> check)
    {
        // B 站 WBI 签名规范官方测试向量（SocialSisterYi/bilibili-API-collect）
        const string img = "7cd084941338484aae1ad9425b84077c";
        const string sub = "4932caff0ff746eab6f01bf08b70ac45";
        const string expected = "ea1db124af3c7062474693fa704f4ff8";

        var actual = ApiClient.ComputeMixinKey(img, sub);
        check(actual != null && actual.Length == 32,
            $"WBI mixin_key truncated to exact 32 chars (actual len={actual?.Length ?? -1})");
        check(string.Equals(actual, expected, StringComparison.Ordinal),
            $"WBI mixin_key matches official Bilibili test vector (actual={actual})");
    }

    private static void TestStripHtmlEntityDecoding(Action<bool, string> check)
    {
        var raw = "《吉星派对》 &quot;龙星的试炼&quot;版本 <em class=\"keyword\">OST</em> &#39;A &amp; B&#39; &lt;1&gt;";
        var decoded = raw.StripHtml();
        const string expected = "《吉星派对》 \"龙星的试炼\"版本 OST 'A & B' <1>";
        check(string.Equals(decoded, expected, StringComparison.Ordinal),
            $"StripHtml decodes HTML entities and strips keyword tags (actual={decoded})");

        check("".StripHtml() == "", "StripHtml handles empty string");
        check("普通标题".StripHtml() == "普通标题", "StripHtml keeps plain text untouched");
    }

    private static void TestSponsorBlockSelectCidAndCategories(Action<bool, string> check)
    {
        var raw = new List<SponsorSegment>
        {
            new() { Uuid = "s1", Cid = 1001, Category = "sponsor", ActionType = "skip", Votes = 2, StartSec = 10, EndSec = 25 },
            new() { Uuid = "s2", Cid = 1002, Category = "sponsor", ActionType = "skip", Votes = 5, StartSec = 5, EndSec = 15 },
            new() { Uuid = "s3", Cid = 1001, Category = "intro", ActionType = "skip", Votes = 1, StartSec = 0, EndSec = 8 },
            new() { Uuid = "s4", Cid = 1001, Category = "sponsor", ActionType = "full", Votes = 3, StartSec = 0, EndSec = 0 },
            new() { Uuid = "s5", Cid = 1001, Category = "sponsor", ActionType = "skip", Votes = -1, StartSec = 40, EndSec = 50 },
            new() { Uuid = "s6", Cid = 0, Category = "outro", ActionType = "skip", Votes = 0, StartSec = 120, EndSec = 140 }
        };

        var selected = SponsorBlockService.Select(raw, cid: 1001, categoriesCsv: "sponsor,outro");
        check(selected.Count == 2 && selected[0].Uuid == "s1" && selected[1].Uuid == "s6",
            $"SponsorBlock.Select filters by cid/categories/actionType/votes (count={selected.Count})");
    }

    private static void TestDanmakuBurstNoDrop(Action<bool, string> check)
    {
        var engine = new DanmakuEngine { MaxActiveItems = 120, AreaFraction = 1.0f, BaseFontSize = 20f, AllowFixed = true, AllowColorful = true };
        var list = new List<RawDanmaku>();
        for (var i = 0; i < 24; i++)
            list.Add(new RawDanmaku(10.0, $"高能弹幕-{i}", 1, 0xFFFFFF));

        engine.LoadTimeline(list, currentMediaTime: 9.8);

        // 1080p 满屏约 39 条滚动泳道：第一帧命中单帧 16 条上限，剩余 8 条绝不能被递增索引静默丢弃
        var frame1 = engine.Step(10.05, 0.016, 1920, 1080, isPlaying: true);
        check(frame1.Count == 16, $"DanmakuEngine caps single-frame burst to 16 (frame1={frame1.Count})");

        // 第二帧（16ms 后，未超 1.2s 陈旧阈值）应顺延发射剩余 8 条，总计 24 条零丢失
        var frame2 = engine.Step(10.07, 0.016, 1920, 1080, isPlaying: true);
        check(frame2.Count == 24, $"DanmakuEngine retains deferred burst danmaku on next frame without dropping (frame2={frame2.Count})");
    }

    private static void TestLinkLauncherSchemeWhitelist(Action<bool, string> check)
    {
        check(LinkLauncher.IsWebUrl("https://www.bilibili.com/video/BV1xx411c7mD"), "LinkLauncher accepts https");
        check(LinkLauncher.IsWebUrl("http://bilibili.com"), "LinkLauncher accepts http");
        check(!LinkLauncher.IsWebUrl("file:///C:/Windows/System32/calc.exe"), "LinkLauncher rejects file://");
        check(!LinkLauncher.IsWebUrl("javascript:alert(1)"), "LinkLauncher rejects javascript:");
        check(!LinkLauncher.IsWebUrl("ms-settings:display"), "LinkLauncher rejects ms-settings:");
        check(!LinkLauncher.IsWebUrl("cmd.exe /c calc"), "LinkLauncher rejects raw shell command");
        check(!LinkLauncher.IsWebUrl(""), "LinkLauncher rejects empty string");
    }

    private static void TestUrlParserDeepLinks(Action<bool, string> check)
    {
        check(UrlParser.ExtractAvid("av170001") == 170001, "UrlParser extracts bare av170001");
        check(UrlParser.ExtractAvid("https://www.bilibili.com/video/av170001?p=2") == 170001, "UrlParser extracts URL av170001");
        check(UrlParser.ExtractEpId("ep285014") == 285014, "UrlParser extracts bare ep285014");
        check(UrlParser.ExtractEpId("https://www.bilibili.com/bangumi/play/ep285014") == 285014, "UrlParser extracts URL ep285014");
        check(UrlParser.ExtractSeasonId("ss28281") == 28281, "UrlParser extracts bare ss28281");
        check(UrlParser.ExtractSeasonId("https://www.bilibili.com/bangumi/play/ss28281") == 28281, "UrlParser extracts URL ss28281");
        check(UrlParser.ExtractLiveRoomId("https://live.bilibili.com/21452505") == 21452505, "UrlParser extracts live room id");
        check(UrlParser.ExtractLiveRoomId("https://www.bilibili.com/21452505") == null, "UrlParser rejects non-live host for live room id");
        check(UrlParser.ExtractDynamicId("https://t.bilibili.com/987654321012345678") == "987654321012345678", "UrlParser extracts t.bilibili dynamic id");
        check(UrlParser.IsB23ShortUrl("https://b23.tv/abcXYZ"), "UrlParser recognizes b23.tv short link");
        check(!UrlParser.IsB23ShortUrl("https://evil.example/b23.tv"), "UrlParser rejects spoofed b23.tv path");
    }

    private static void TestSubtitleParserSrtAndVtt(Action<bool, string> check)
    {
        const string srt = """
        1
        00:00:01,500 --> 00:00:04,000
        <i>第一行字幕</i>
        第二行字幕

        2
        00:00:05,000 --> 00:00:08,250
        第二段
        """;
        var srtCues = SubtitleParser.ParseSrtOrVtt(srt);
        check(srtCues.Count == 2 && srtCues[0].Content == "第一行字幕\n第二行字幕",
            $"SubtitleParser parses SRT with HTML strip (count={srtCues.Count})");
        check(SubtitleParser.FindActiveText(srtCues, 2.0) == "第一行字幕\n第二行字幕",
            "SubtitleParser.FindActiveText matches cue at 2.0s");
        check(SubtitleParser.FindActiveText(srtCues, 4.5) == "",
            "SubtitleParser.FindActiveText returns empty between cues");

        const string vtt = """
        WEBVTT

        00:01.000 --> 00:03.500
        Hello VTT
        """;
        var vttCues = SubtitleParser.ParseSrtOrVtt(vtt);
        check(vttCues.Count == 1 && vttCues[0].Content == "Hello VTT" && Math.Abs(vttCues[0].FromSec - 1.0) < 0.01,
            $"SubtitleParser parses WebVTT mm:ss.mmm timestamps (count={vttCues.Count})");
    }
}
