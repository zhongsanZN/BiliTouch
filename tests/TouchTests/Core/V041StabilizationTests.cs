using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BiliTouch;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;

/// <summary>
/// v0.4.x 全面审查修复回归测试（--v041-fixes，并纳入 --ci）：
/// 覆盖 SemVer 比较、备份/回滚与 FreezeForExit、WeakChannel 零泄漏 GC、
/// DanmakuEngine 时钟域隔离与过滤上限、DynamicParser opus 富文本保留、
/// CoreFilterService 空值防护与上限、ShortVideoCache 分P隔离、
/// CoreLiveDanmakuClient 代际保护、评论嵌套方括号表情匹配等关键不变量。
/// </summary>
internal static class V041StabilizationTests
{
    public static void Run(Action<bool, string> check)
    {
        TestSemVerComparison(check);
        TestBackupRestoreAndFreeze(check);
        TestUserStateBusWeakGc(check);
        TestDanmakuClockDomainAndFilter(check);
        TestDynamicParserPreservesOpusRichNodes(check);
        TestCoreFilterNullSafetyAndCap(check);
        TestShortVideoCacheCidIsolation(check);
        TestLiveDanmakuGenerationGuard(check);
        TestCommentNestedBracketEmote(check);
        TestDashRemuxerCo64Box(check);
        TestDecoupledHdrSuperResAudioPointerSettings(check);
        TestCommentHotReplyPreviewPriorityAndDanmakuMoving(check);
        TestPgcRedirectAndBackupStreamParsing(check);
    }

    private static void TestSemVerComparison(Action<bool, string> check)
    {
        check(CoreUpdateService.CompareVersionStrings("0.4.0-beta.1", "0.4.0") < 0,
            "SemVer: prerelease 0.4.0-beta.1 < stable 0.4.0");
        check(CoreUpdateService.CompareVersionStrings("v0.4.0-rc.2", "v0.4.0-rc.1") > 0,
            "SemVer: 0.4.0-rc.2 > 0.4.0-rc.1");
        check(CoreUpdateService.CompareVersionStrings("0.4", "0.4.0") == 0,
            "SemVer: 2-part 0.4 equals 3-part 0.4.0");
        check(CoreUpdateService.CompareVersionStrings("0.4.0.0", "0.4.0") == 0,
            "SemVer: 4-part 0.4.0.0 equals 3-part 0.4.0");
        check(CoreUpdateService.CompareVersionStrings("0.4.1", "0.4.0") > 0,
            "SemVer: 0.4.1 > 0.4.0");
        check(CoreUpdateService.CompareVersionStrings("v0.3.9", "0.4.0") < 0,
            "SemVer: v0.3.9 < 0.4.0");

        var preInfo = new CoreUpdateInfo(new Version(0, 4, 1), "v0.4.1-beta.2", "beta", "", "", "https://example.com/a.exe", 0, null, 0, null, true);
        var stableInfo = new CoreUpdateInfo(new Version(0, 4, 1), "v0.4.1", "stable", "", "", "https://example.com/b.exe", 0, null, 0, null, false);
        check(!string.Equals(preInfo.SetupFileName, stableInfo.SetupFileName, StringComparison.OrdinalIgnoreCase)
            && preInfo.SetupFileName.Contains("beta.2", StringComparison.OrdinalIgnoreCase),
            $"SemVer: prerelease SetupFileName isolated ({preInfo.SetupFileName} vs {stableInfo.SetupFileName})");
    }

    private static void TestBackupRestoreAndFreeze(Action<bool, string> check)
    {
        var origDataDir = AppPaths.DataDir;
        var origCacheRoot = AppPaths.CacheRoot;
        var tempRoot = Path.Combine(Path.GetTempPath(), "BiliTouch-v041-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, tempRoot);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, tempRoot);

            CoreSvc.Settings.Load();
            CoreSvc.Settings.UiScalePercent = 125;
            CoreSvc.Settings.Save();
            CoreSvc.Settings.Flush();

            CoreSvc.SearchHistory.Items.Clear();
            CoreSvc.SearchHistory.Add("测试备份词条");
            DynamicSeenStore.Set(888001L, "BV1backupTest1");
            DynamicSeenStore.Flush();

            var snap = MigrationBackupService.CreateBackup("0.4.0", "0.4.0", "test-roundtrip");
            check(snap != null && snap.Files.Count >= 2, $"MigrationBackupService created snapshot with {snap?.Files.Count ?? 0} files");

            // 篡改内存与磁盘，模拟恢复前用户改动
            CoreSvc.Settings.UiScalePercent = 90;
            CoreSvc.Settings.Save();
            CoreSvc.Settings.Flush();
            CoreSvc.SearchHistory.Add("污染词条");
            DynamicSeenStore.Set(888001L, "BV1afterBackup");
            DynamicSeenStore.Flush();

            var (ok, err, _) = MigrationBackupService.RestoreBackup(snap!.BackupId, "0.4.0", createSafetyBackup: false);
            check(ok, $"MigrationBackupService.RestoreBackup succeeded (err={err})");

            CoreSvc.Settings.ReloadFromDisk();
            CoreSvc.SearchHistory.Load();
            DynamicSeenStore.Reload();

            check(CoreSvc.Settings.UiScalePercent == 125,
                $"SettingsStore restored UiScalePercent=125 (actual={CoreSvc.Settings.UiScalePercent})");
            check(CoreSvc.SearchHistory.Items.Count == 1 && CoreSvc.SearchHistory.Items[0] == "测试备份词条",
                $"SearchHistoryService.Load cleared old entries without duplication (count={CoreSvc.SearchHistory.Items.Count})");
            check(DynamicSeenStore.TryGet(888001L, out var seenBv) && seenBv == "BV1backupTest1",
                $"DynamicSeenStore.Reload restored seen state cleanly (actual={seenBv})");

            // 验证 FreezeForExit 阻止后续退出写入覆盖回滚配置
            CoreSvc.Settings.FreezeForExit();
            CoreSvc.Settings.UiScalePercent = 77;
            CoreSvc.Settings.Save();
            CoreSvc.Settings.Flush();
            var rawJson = File.ReadAllText(Path.Combine(tempRoot, "settings.json"));
            check(rawJson.Contains("125") && !rawJson.Contains("77"),
                "SettingsStore.FreezeForExit prevents subsequent Save/Flush from clobbering restored settings.json");
        }
        finally
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, origDataDir);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, origCacheRoot);
            CoreSvc.Settings.Load(); // 解除 _frozenForExit 并恢复测试环境默认路径
            CoreSvc.SearchHistory.Load();
            DynamicSeenStore.Reload();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class EphemeralBusSubscriber
    {
        public int FollowCalls;
        public int FavCalls;
        public void OnFollow(FollowStateChange _) => FollowCalls++;
        public void OnFav(FavoriteStateChange _) => FavCalls++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeEphemeralAndVerifyDelivery(UserStateBus bus, Action<bool, string> check)
    {
        var sub = new EphemeralBusSubscriber();
        bus.SubscribeFollow(sub, sub.OnFollow);
        bus.SubscribeFavorite(sub, static (o, e) => o.OnFav(e));
        bus.PublishFollow(10001, true);
        bus.PublishFavorite(20002, "BV1test", true);
        // 测试运行器中 CoreHost.PostToUi 会直接或同步/派发执行；在无 UI Dispatcher 时 PostToUi 直接执行
        check(sub.FollowCalls == 1 && sub.FavCalls == 1,
            $"UserStateBus delivered follow={sub.FollowCalls}, fav={sub.FavCalls} while subscriber alive");
        return new WeakReference(sub);
    }

    private static void TestUserStateBusWeakGc(Action<bool, string> check)
    {
        var prevDispatcher = CoreHost.UiDispatcher;
        try
        {
            // 确保测试内 Publish 同步派发，避免 Dispatcher 队列持有临时闭包
            CoreHost.UiDispatcher = null;
            var bus = new UserStateBus();
            var weak = SubscribeEphemeralAndVerifyDelivery(bus, check);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            bus.PublishFollow(10001, false);
            bus.PublishFavorite(20002, "BV1test", false);
            check(!weak.IsAlive, "UserStateBus weak subscription allows instance-method owner to be GC'd (zero leak)");
        }
        finally
        {
            CoreHost.UiDispatcher = prevDispatcher;
        }
    }

    private static void TestDanmakuClockDomainAndFilter(Action<bool, string> check)
    {
        var engine = new DanmakuEngine { MaxActiveItems = 20 };
        engine.LoadTimeline(new List<RawDanmaku>
        {
            new(600.0, "时间轴顶部弹幕", 5, 0xFFFFFF)
        }, currentMediaTime: 599.5);
        // 播到 600.1s 发射时间轴顶部弹幕（占据时间轴 topLane[0] 至 media=604s）
        var f1 = engine.Step(600.1, 0.016, 1280, 720, isPlaying: true);
        check(f1.Count == 1 && f1[0].Lane == 0, "DanmakuEngine spawns timeline fixed danmaku on timeline lane 0");

        // 此时以独立 wall-clock (_liveClock ≈ 0.016s) 发送实时顶部弹幕，应命中独立直播泳道而不被 604s 时间轴锁死
        engine.EmitImmediate("实时顶部弹幕", 0xFFFFFF, 5, 1280, 720);
        var f2 = engine.Step(600.2, 0.016, 1280, 720, isPlaying: true);
        check(f2.Count == 2, $"DanmakuEngine isolates live fixed clock domain from media clock (count={f2.Count})");

        // 过滤开关与关键字对 EmitImmediate 生效，但 isSelf 豁免
        engine.ClearAll();
        var kwField = typeof(DanmakuEngine).GetField("_keywordFilter", BindingFlags.Instance | BindingFlags.NonPublic)!;
        engine.AllowFixed = false;
        engine.AllowColorful = false;
        kwField.SetValue(engine, DanmakuKeywordFilter.Build("违禁词"));
        engine.EmitImmediate("普通固定", 0xFFFFFF, 5, 1280, 720, isSelf: false);
        engine.EmitImmediate("彩色弹幕", 0xFB7299, 1, 1280, 720, isSelf: false);
        engine.EmitImmediate("包含违禁词的内容", 0xFFFFFF, 1, 1280, 720, isSelf: false);
        engine.EmitImmediate("自己发的彩色违禁词固定", 0xFB7299, 5, 1280, 720, isSelf: true);
        var f3 = engine.Step(1.0, 0.016, 1280, 720, isPlaying: true);
        check(f3.Count == 1 && f3[0].IsSelf,
            $"DanmakuEngine.EmitImmediate filters non-self fixed/color/keyword and exempts self (count={f3.Count})");

        // MaxActiveItems 上限保护
        engine.ClearAll();
        engine.AllowFixed = true;
        engine.AllowColorful = true;
        kwField.SetValue(engine, null);
        engine.MaxActiveItems = 15;
        for (var i = 0; i < 40; i++)
            engine.EmitImmediate($"burst-{i}", 0xFFFFFF, 1, 1280, 720);
        var f4 = engine.Step(1.1, 0.016, 1280, 720, isPlaying: true);
        check(f4.Count <= 15 && f4.Count > 0, $"DanmakuEngine enforces MaxActiveItems=15 on EmitImmediate (actual={f4.Count})");
    }

    private static void TestDynamicParserPreservesOpusRichNodes(Action<bool, string> check)
    {
        const string json = """
        {
          "id_str": "99887766",
          "type": "DYNAMIC_TYPE_DRAW",
          "modules": {
            "module_author": { "mid": 123, "name": "测试UP", "pub_ts": 1700000000 },
            "module_dynamic": {
              "desc": {},
              "major": {
                "type": "MAJOR_TYPE_OPUS",
                "opus": {
                  "title": "图文标题",
                  "summary": {
                    "text": "带表情正文[大笑]",
                    "rich_text_nodes": [
                      { "type": "RICH_TEXT_NODE_TYPE_TEXT", "text": "带表情正文" },
                      { "type": "RICH_TEXT_NODE_TYPE_EMOJI", "text": "[大笑]", "emoji": { "icon_url": "https://i0.hdslb.com/smile.png" } }
                    ]
                  }
                }
              }
            }
          }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var item = DynamicParser.Parse(doc.RootElement);
        check(item != null && item.RichNodes.Count == 2,
            $"DynamicParser preserves opus.summary RichNodes when module_dynamic.desc is empty (nodes={item?.RichNodes.Count ?? -1})");
    }

    private static void TestCoreFilterNullSafetyAndCap(Action<bool, string> check)
    {
        var filter = CoreFilterService.Instance;
        try
        {
            filter.ClearAll();
            filter.TitleKeyword = "广告";
            filter.UpKeyword = "营销号";

            var nullItem = new VideoItem { Title = null!, Author = null!, OwnerMid = 0 };
            var passed = filter.Matches(nullItem);
            check(passed, "CoreFilterService.Matches handles null Title/Author without NRE");

            var blockedItem = new VideoItem { Title = "这是一条广告视频", Author = "正常UP" };
            check(!filter.Matches(blockedItem), "CoreFilterService.Matches blocks matching title keyword");

            for (var i = 0; i < 510; i++)
                filter.BlockTitle($"spam-rule-{i}");
            check(CoreSvc.Settings.FilterBlockedTitles.Count <= 500,
                $"CoreFilterService caps blocked titles at 500 (actual={CoreSvc.Settings.FilterBlockedTitles.Count})");
        }
        finally
        {
            filter.ClearAll();
        }
    }

    private static void TestShortVideoCacheCidIsolation(Action<bool, string> check)
    {
        var dir = ShortVideoCache.Dir;
        Directory.CreateDirectory(dir);
        var keyMethod = typeof(ShortVideoCache).GetMethod("KeyOf", BindingFlags.Static | BindingFlags.NonPublic)!;
        var k1 = (string)keyMethod.Invoke(null, new object[] { "BV1cidTest", 1001L, 80, AudioQuality.Auto })!;
        var k2 = (string)keyMethod.Invoke(null, new object[] { "BV1cidTest", 1002L, 80, AudioQuality.Auto })!;
        var p1 = Path.Combine(dir, k1 + ".mp4");
        try
        {
            File.WriteAllBytes(p1, new byte[] { 1, 2, 3, 4 });
            var hit1 = ShortVideoCache.TryGet("BV1cidTest", 80, AudioQuality.Auto, cid: 1001L);
            var hit2 = ShortVideoCache.TryGet("BV1cidTest", 80, AudioQuality.Auto, cid: 1002L);
            check(hit1 == p1 && hit2 == null,
                $"ShortVideoCache isolates different cid parts ({k1} != {k2})");
        }
        finally
        {
            try { if (File.Exists(p1)) File.Delete(p1); } catch { }
        }
    }

    private static void TestLiveDanmakuGenerationGuard(Action<bool, string> check)
    {
        using var client = new CoreLiveDanmakuClient();
        var genField = typeof(CoreLiveDanmakuClient).GetField("_generation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var authField = typeof(CoreLiveDanmakuClient).GetField("_authenticated", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var raiseMethod = typeof(CoreLiveDanmakuClient).GetMethod("RaiseConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;

        genField.SetValue(client, 5);
        authField.SetValue(client, true);

        var fired = 0;
        client.ConnectionChanged += _ => fired++;

        // 旧代际 (gen=4) 回调不应触发事件或清空新代际认证态
        raiseMethod.Invoke(client, new object[] { false, 4 });
        check(fired == 0 && (bool)authField.GetValue(client)!,
            "CoreLiveDanmakuClient ignores stale generation RaiseConnection");

        // 当前代际 (gen=5) 回调正常触发
        raiseMethod.Invoke(client, new object[] { false, 5 });
        check(fired == 1, "CoreLiveDanmakuClient accepts current generation RaiseConnection");
    }

    private static void TestCommentNestedBracketEmote(Action<bool, string> check)
    {
        var api = new ApiClient();
        var lookupField = typeof(ApiClient).GetField("_cachedEmoteLookup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        lookupField.SetValue(api, new Dictionary<string, CommentEmote>(StringComparer.Ordinal)
        {
            ["[大笑]"] = new CommentEmote { Url = "https://i0.hdslb.com/laugh.png", Size = 1 }
        });

        var comment = new CommentItem { Content = "嵌套测试 [前缀 [大笑] 结尾" };
        api.PopulateKnownEmotes(comment);
        check(comment.Emotes.ContainsKey("[大笑]"),
            "ApiClient.PopulateKnownEmotes resolves nested bracket emote '[前缀 [大笑]'");
    }

    private static void TestDashRemuxerCo64Box(Action<bool, string> check)
    {
        var remuxerType = typeof(DashRemuxer);
        var trackType = remuxerType.GetNestedType("SourceTrack", BindingFlags.NonPublic)!;
        var fragType = remuxerType.GetNestedType("Frag", BindingFlags.NonPublic)!;
        var sampleType = remuxerType.GetNestedType("Sample", BindingFlags.NonPublic)!;
        var track = Activator.CreateInstance(trackType)!;
        trackType.GetField("TrackId")!.SetValue(track, 1);
        trackType.GetField("Stsd")!.SetValue(track, new byte[] { 0, 0, 0, 8, (byte)'s', (byte)'t', (byte)'s', (byte)'d' });
        var frag = Activator.CreateInstance(fragType)!;
        var samples = fragType.GetField("Samples")!.GetValue(frag)!;
        var s = Activator.CreateInstance(sampleType)!;
        sampleType.GetField("Duration")!.SetValue(s, 1000L);
        sampleType.GetField("Size")!.SetValue(s, 512);
        samples.GetType().GetMethod("Add")!.Invoke(samples, new[] { s });
        var frags = trackType.GetField("Frags")!.GetValue(track)!;
        frags.GetType().GetMethod("Add")!.Invoke(frags, new[] { frag });

        var buildStbl = remuxerType.GetMethod("BuildStbl", BindingFlags.Static | BindingFlags.NonPublic)!;
        var stbl64 = (byte[])buildStbl.Invoke(null, new object[] { track, 5_000_000_000L, true })!;
        var hasCo64 = false;
        for (var i = 4; i <= stbl64.Length - 4; i++)
        {
            if (stbl64[i] == (byte)'c' && stbl64[i + 1] == (byte)'o' && stbl64[i + 2] == (byte)'6' && stbl64[i + 3] == (byte)'4')
            {
                hasCo64 = true;
                break;
            }
        }
        check(hasCo64, "DashRemuxer.BuildStbl emits 64-bit co64 box for >4GB offsets");
    }

    private static void TestDecoupledHdrSuperResAudioPointerSettings(Action<bool, string> check)
    {
        var origDataDir = AppPaths.DataDir;
        var origCacheRoot = AppPaths.CacheRoot;
        var tempRoot = Path.Combine(Path.GetTempPath(), "BiliTouch-v041-settings-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, tempRoot);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, tempRoot);

            var s = CoreSvc.Settings;
            s.Load();
            // 单一超分与 HDR 独立设置持久化往返
            s.UpdateVideoEnhancement(experimental: true, active: true, mode: "仅EWA超分", scaler: "lanczos", casSharpen: false, deband: false);
            s.UpdateColorSettings(hdrOutputMode: "Passthrough", toneMapAlgo: "st2094-40", computePeak: true, targetPeakNits: 721, iccMode: "Custom", iccPath: @"C:\Windows\System32\spool\drivers\color\EDO4503_HDR.icc");
            s.UpdateAudioOutputSettings(mode: "Multichannel51", device: "wasapi/test");
            s.UpdatePlayerPointerPreferences(touchpadWebStyle: true, mouseClickTogglesControls: true);
            s.Flush();

            s.ReloadFromDisk();
            check(s.VideoEnhancementMode == "仅EWA超分" && s.VideoScalerAlgorithm == "lanczos" && !s.VideoCasSharpen && !s.VideoDeband,
                "SettingsStore persists standalone single super-res and custom scaler flags");
            check(s.HdrOutputMode == "Passthrough" && s.HdrToneMappingAlgorithm == "st2094-40" && s.HdrTargetPeakNits == 721
                && s.IccProfileMode == "Custom" && s.IccProfilePath.EndsWith("EDO4503_HDR.icc", StringComparison.OrdinalIgnoreCase),
                "SettingsStore persists decoupled HDR/ICC settings independently of super-resolution");
            check(s.AudioOutputMode == "Multichannel51" && s.AudioOutputDevice == "wasapi/test",
                "SettingsStore persists Dolby Atmos / multichannel audio output mode");
            check(s.PlayerTouchpadWebStyle && s.PlayerMouseClickTogglesControls,
                "SettingsStore persists touchpad web-style and click behavior toggles");

            // 硬件厂商 VSR（NVIDIA RTX VSR / Intel VSR / 自动显卡 VSR）与独立 RTX Video HDR 往返与边界归一化
            check(SettingsStore.NormalizeVideoEnhancementMode("NVIDIA_VSR") == "NVIDIA_VSR"
                && SettingsStore.NormalizeVideoEnhancementMode("INTEL_VSR") == "INTEL_VSR"
                && SettingsStore.NormalizeVideoEnhancementMode("显卡硬件VSR") == "显卡硬件VSR",
                "SettingsStore accepts NVIDIA_VSR, INTEL_VSR, and 显卡硬件VSR modes");
            check(Math.Abs(SettingsStore.NormalizeHardwareVsrScale(1.5) - 1.5) < 0.001
                && Math.Abs(SettingsStore.NormalizeHardwareVsrScale(2.0) - 2.0) < 0.001
                && Math.Abs(SettingsStore.NormalizeHardwareVsrScale(9.0) - 2.0) < 0.001
                && Math.Abs(SettingsStore.NormalizeHardwareVsrScale(0.0) - 2.0) < 0.001
                && Math.Abs(SettingsStore.NormalizeHardwareVsrScale(double.NaN) - 2.0) < 0.001,
                "SettingsStore validates and falls back invalid HardwareVsrScale to 2.0");

            s.UpdateVideoEnhancement(experimental: true, active: true, mode: "NVIDIA_VSR", hardwareVsrScale: 1.5);
            s.UpdateColorSettings(nvidiaTrueHdr: true);
            s.Flush();
            s.ReloadFromDisk();
            check(s.VideoEnhancementMode == "NVIDIA_VSR"
                && Math.Abs(s.HardwareVsrScale - 1.5) < 0.001
                && s.NvidiaTrueHdrEnabled,
                "SettingsStore persists NVIDIA_VSR, HardwareVsrScale=1.5, and NvidiaTrueHdrEnabled across reload");
        }
        finally
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, origDataDir);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, origCacheRoot);
            CoreSvc.Settings.Load();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestCommentHotReplyPreviewPriorityAndDanmakuMoving(Action<bool, string> check)
    {
        // 1. 验证楼中楼预览热门推送优先级：UP主回复 > UP主觉得很赞 > 高赞热门回复 > 时间倒序
        var root = new CommentItem { Rpid = 1, ReplyCount = 5 };
        root.Replies.Add(new CommentItem { Rpid = 10, LikeCount = 12, Ctime = 1000, UserName = "普通路人" });
        root.Replies.Add(new CommentItem { Rpid = 11, LikeCount = 2400, Ctime = 1001, UserName = "高赞热评" });
        root.Replies.Add(new CommentItem { Rpid = 12, LikeCount = 35, Ctime = 1002, UserName = "被UP赞过", IsUpLiked = true });
        root.Replies.Add(new CommentItem { Rpid = 13, LikeCount = 5, Ctime = 1003, UserName = "作者本人", IsUp = true });
        root.Replies.Add(new CommentItem { Rpid = 14, LikeCount = 880, Ctime = 1004, UserName = "次热回复" });

        root.SyncPreviewReplies(max: 3, prioritizeHot: true);
        check(root.PreviewReplies.Count == 3
            && root.PreviewReplies[0].Rpid == 13
            && root.PreviewReplies[1].Rpid == 12
            && root.PreviewReplies[2].Rpid == 11,
            $"CommentItem.SyncPreviewReplies prioritizes UP > UP-liked > high-like hot replies ({string.Join(",", root.PreviewReplies.Select(x => x.Rpid))})");

        root.SyncPreviewReplies(max: 3, prioritizeHot: false);
        check(root.PreviewReplies.Count == 3 && root.PreviewReplies[0].Rpid == 10,
            "CommentItem.SyncPreviewReplies preserves source order when prioritizeHot=false");

        // 2. 验证弹幕引擎暂停态静止时间轴弹幕不空转，但实时/自发弹幕继续驱动高帧率刷新
        var dm = new DanmakuEngine();
        dm.LoadTimeline(new List<RawDanmaku> { new(1.0, "普通时间轴弹幕", 1, 0xFFFFFF) }, currentMediaTime: 0.5);
        dm.Step(1.1, 0.016, 1280, 720, isPlaying: true);
        check(dm.HasMovingItems(isPlaying: true), "DanmakuEngine.HasMovingItems returns true while playing with active timeline danmaku");
        check(!dm.HasMovingItems(isPlaying: false), "DanmakuEngine.HasMovingItems returns false while paused with only timeline danmaku");

        dm.EmitImmediate("自发弹幕", 0xFB7299, mode: 1, viewportWidth: 1280, viewportHeight: 720, isSelf: true);
        check(dm.HasMovingItems(isPlaying: false), "DanmakuEngine.HasMovingItems stays true while paused when live/self danmaku is active");
    }

    private static void TestPgcRedirectAndBackupStreamParsing(Action<bool, string> check)
    {
        // 1. redirect_url 提取番剧 ep_id
        check(ApiClient.TryExtractEpId("https://www.bilibili.com/bangumi/play/ep323085") == 323085,
            "ApiClient.TryExtractEpId extracts ep323085 from standard bangumi redirect_url");
        check(ApiClient.TryExtractEpId("https://www.bilibili.com/bangumi/play/ep789012?from_spmid=666.25") == 789012,
            "ApiClient.TryExtractEpId extracts ep_id when query parameters are present");
        check(ApiClient.TryExtractEpId("https://www.bilibili.com/video/BV1xx411c7mD") == 0
            && ApiClient.TryExtractEpId(null) == 0
            && ApiClient.TryExtractEpId("") == 0,
            "ApiClient.TryExtractEpId returns 0 for non-PGC or empty URLs");

        // 2. PGC v2 durls 与标准 durl 单流及备用线路提取
        const string pgcDurlsJson = """
        {
          "quality": 64,
          "timelength": 1440000,
          "accept_quality": [80, 64, 32],
          "durls": [
            {
              "quality": 80,
              "durl": [
                {
                  "url": "https://cdn-primary.example/ep.mp4",
                  "backup_url": [
                    "https://cdn-b1.example/ep.mp4",
                    "https://cdn-b2.example/ep.mp4",
                    "https://cdn-primary.example/ep.mp4"
                  ]
                }
              ]
            }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(pgcDurlsJson))
        {
            var ok = ApiClient.TryParseSingleDurlPayload(doc.RootElement, out var url, out var backups, out var qn, out var quals, out var dur);
            check(ok && url == "https://cdn-primary.example/ep.mp4" && qn == 80 && dur == 1440000
                && backups.Count == 2 && backups[0] == "https://cdn-b1.example/ep.mp4" && quals.Count == 3,
                $"TryParseSingleDurlPayload parses PGC v2 durls with deduplicated backups (backups={backups.Count}, qn={qn})");
        }

        const string multiSegJson = """
        {
          "quality": 64,
          "durl": [
            { "url": "https://cdn.example/part1.flv" },
            { "url": "https://cdn.example/part2.flv" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(multiSegJson))
        {
            var ok = ApiClient.TryParseSingleDurlPayload(doc.RootElement, out _, out _, out _, out _, out _);
            check(!ok, "TryParseSingleDurlPayload rejects multi-segment durl payloads");
        }

        // 3. DASH 视频/音频备用 CDN 线路提取（含 HEVC 优先 + 音频 BackupUrls）
        const string dashJson = """
        {
          "timelength": 120000,
          "dash": {
            "video": [
              {
                "id": 80,
                "codecs": "avc1.640032",
                "baseUrl": "https://v-avc.example/main.m4s",
                "backupUrl": ["https://v-avc.example/b1.m4s"]
              },
              {
                "id": 80,
                "codecs": "hev1.1.6.L120.90",
                "base_url": "https://v-hevc.example/main.m4s",
                "backup_url": ["https://v-hevc.example/b1.m4s", "https://v-hevc.example/b2.m4s"]
              }
            ],
            "audio": [
              {
                "id": 30280,
                "bandwidth": 192000,
                "codecs": "mp4a.40.2",
                "base_url": "https://a-high.example/main.m4s",
                "backup_url": ["https://a-high.example/b1.m4s", "https://a-high.example/b2.m4s"]
              }
            ]
          }
        }
        """;
        using (var doc = JsonDocument.Parse(dashJson))
        {
            var api = new ApiClient();
            var parsed = api.ParseDashPayloadAsync(doc.RootElement, 80, AudioQuality.Auto, allowRemux: false).GetAwaiter().GetResult();
            check(parsed.ok
                && parsed.actualQn == 80
                && !string.IsNullOrEmpty(parsed.url) && parsed.url.Contains("v-hevc", StringComparison.Ordinal)
                && parsed.backups.Count == 2
                && parsed.audioTracks.Count == 1
                && parsed.audioTracks[0].BackupUrls.Count == 2,
                $"ParseDashPayloadAsync selects HEVC and preserves video/audio backup URLs (vBackups={parsed.backups.Count}, aBackups={parsed.audioTracks.FirstOrDefault()?.BackupUrls.Count ?? 0})");
        }
    }
}
