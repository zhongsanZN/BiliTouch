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
        TestMigrationBoundary(check);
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
        TestLiveEmotesRichDanmuAndSendStylePersistence(check);
        TestLiveChatAutoScrollAndStreamWatchdog(check);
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

    private static void TestMigrationBoundary(Action<bool, string> check)
    {
        var dataDir = typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!;
        var original = AppPaths.DataDir;
        var root = Directory.CreateTempSubdirectory("BiliTouch-migration-");
        const string current = "0.5.0-fix3";
        try
        {
            void Profile(string name, string? previous = null)
            {
                var dir = root.CreateSubdirectory(name).FullName;
                dataDir.SetValue(null, dir);
                if (name != "clean") File.WriteAllText(Path.Combine(dir, "settings.json"), "{}");
                if (previous != null)
                    File.WriteAllText(Path.Combine(dir, "migration-state.json"),
                        JsonSerializer.Serialize(new MigrationStateRecord { LastLaunchedVersion = previous }));
            }
            Profile("clean");
            check(!MigrationBackupService.RunStartupMigrationCheck(current).ShouldShowMigrationPrompt, "Fresh install skips legacy warning");
            foreach (var version in new[] { "0.4.0", "0.4.6-fix2", "0.5.0", "0.5.0-fix1", "0.5.0-fix2", "malformed" })
            {
                Profile(version, version);
                var update = MigrationBackupService.RunStartupMigrationCheck(current);
                check(!update.ShouldShowMigrationPrompt && !update.UpgradedTo040, $"No migration warning from {version}");
            }
            Profile("legacy");
            var first = MigrationBackupService.RunStartupMigrationCheck("0.4.0");
            check(first.ShouldShowMigrationPrompt && first.CreatedBackup != null, "WPF profile backed up before migration");
            MigrationBackupService.MarkMigrationPromptDismissed("0.4.0");
            foreach (var version in new[] { "0.4.6-fix2", "0.5.0", current })
                check(!MigrationBackupService.RunStartupMigrationCheck(version).ShouldShowMigrationPrompt,
                    $"Prior WPF backup does not re-arm warning on {version}");
            check(MigrationBackupService.ListBackups().Single().BackupId == first.CreatedBackup?.BackupId, "Original migration backup retained");
            Profile("direct", "0.3.16");
            check(MigrationBackupService.RunStartupMigrationCheck(current).ShouldShowMigrationPrompt, "Direct WPF upgrade prompts once");
            check(!MigrationBackupService.RunStartupMigrationCheck(current).ShouldShowMigrationPrompt, "Relaunch skips warning even without dismissal");
        }
        finally
        {
            dataDir.SetValue(null, original);
            root.Delete(recursive: true);
        }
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
            check(rawJson.Contains("\"UiScalePercent\": 125") && !rawJson.Contains("\"UiScalePercent\": 77"),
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
              { "id": 120, "codecid": 13, "baseUrl": "https://v-av1.example/4k.m4s" },
              { "id": 80, "codecs": "av01.0", "baseUrl": "https://v-av1.example/main.m4s" },
              { "id": 80, "codecs": "hvc1" },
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
            foreach (var codec in new[] { VideoCodecPreference.HEVC, VideoCodecPreference.AVC, VideoCodecPreference.AV1 })
            {
                var selected = api.ParseDashPayloadAsync(doc.RootElement, 80, AudioQuality.Auto, false, codec).GetAwaiter().GetResult();
                check(selected.ok && selected.actualCodec == codec && selected.actualQn == 80 &&
                    selected.url!.Contains("v-" + codec.ToString().ToLowerInvariant()) && selected.audioUrl == parsed.audioUrl,
                    "DASH respects selected codec without changing quality or audio: " + codec);
            }
            var fallback = api.ParseDashPayloadAsync(doc.RootElement, 0, AudioQuality.Auto, true, VideoCodecPreference.HEVC).GetAwaiter().GetResult();
            check(fallback.ok && fallback.actualQn == 120 && fallback.actualCodec == VideoCodecPreference.AV1,
                "missing preferred codec falls back at highest requested quality, using codecid");
            var floor = api.ParseDashPayloadAsync(doc.RootElement, 16, AudioQuality.Auto, false).GetAwaiter().GetResult();
            check(floor.ok && floor.actualQn == 80, "unavailable low quality never escalates to the highest stream");
            check(parsed.ok
                && parsed.actualQn == 80
                && !string.IsNullOrEmpty(parsed.url) && parsed.url.Contains("v-hevc", StringComparison.Ordinal)
                && parsed.backups.Count == 2
                && parsed.audioTracks.Count == 1
                && parsed.audioTracks[0].BackupUrls.Count == 2,
                $"ParseDashPayloadAsync selects HEVC and preserves video/audio backup URLs (vBackups={parsed.backups.Count}, aBackups={parsed.audioTracks.FirstOrDefault()?.BackupUrls.Count ?? 0})");
        }
    }

    private static void TestLiveEmotesRichDanmuAndSendStylePersistence(Action<bool, string> check)
    {
        // 1. 解析直播表情包（通用小表情 + 房间专属大表情 + 收藏集装扮表情与解锁态）
        const string liveEmotesJson = """
        {
          "data": [
            {
              "pkg_id": 100,
              "pkg_name": "通用表情",
              "pkg_type": 3,
              "pkg_perm": 1,
              "current_cover": "http://i0.hdslb.com/bfs/live/cover_inline.png",
              "emoticons": [
                {
                  "emoticon_id": 208,
                  "emoji": "[花]",
                  "descript": "花",
                  "url": "http://i0.hdslb.com/bfs/live/flower.png",
                  "emoticon_unique": "emoji_208",
                  "perm": 1,
                  "bulge_display": 0
                }
              ]
            },
            {
              "pkg_id": 200,
              "pkg_name": "房间专属",
              "pkg_type": 2,
              "pkg_perm": 1,
              "emoticons": [
                {
                  "emoticon_id": 9001,
                  "emoji": "打call",
                  "descript": "打call",
                  "url": "http://i0.hdslb.com/bfs/live/call.png",
                  "emoticon_unique": "room_12345_9001",
                  "perm": 1,
                  "bulge_display": 1,
                  "width": 162,
                  "height": 162
                }
              ]
            },
            {
              "pkg_id": 300,
              "pkg_name": "吉星派对收藏集",
              "pkg_type": 5,
              "pkg_perm": 0,
              "emoticons": [
                {
                  "emoticon_id": 777,
                  "emoji": "干杯",
                  "descript": "干杯",
                  "url": "http://i0.hdslb.com/bfs/live/cheers.gif",
                  "emoticon_unique": "upower_777",
                  "perm": 0,
                  "bulge_display": 1,
                  "is_dynamic": 1,
                  "unlock_show_text": "需拥有该收藏集装扮"
                }
              ]
            }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(liveEmotesJson))
        {
            var (pkgs, inlineLookup) = ApiClient.ParseLiveEmoticonsJson(doc.RootElement);
            check(pkgs.Count == 3
                && pkgs[0].IsInlinePackage && pkgs[0].Emotes[0].IsInlineText
                && pkgs[1].IsRoomExclusive && !pkgs[1].Emotes[0].IsInlineText && pkgs[1].Emotes[0].EmoticonUnique == "room_12345_9001"
                && pkgs[2].IsCollection && !pkgs[2].Emotes[0].Unlocked && pkgs[2].Emotes[0].IsDynamic
                && inlineLookup.ContainsKey("[花]"),
                $"ParseLiveEmoticonsJson parses inline/room/collection packs and unlock flags (pkgs={pkgs.Count}, inline={inlineLookup.Count})");
        }

        // 2. 解析 WS DANMU_MSG（大表情 info[0][13]、内联 extra.emots、@回复、房管徽章、模式与颜色）
        const string danmuStickerInfo = """
        [
          [
            0, 5, 25, 16478873, 1733000000000, 0, 0, "", 0, 0, 0, "", 0,
            {
              "url": "http://i0.hdslb.com/bfs/live/sticker_big.png",
              "width": 162,
              "height": 162,
              "emoticon_unique": "room_12345_9001"
            },
            "{}",
            {
              "extra": "{\"reply_mid\":42,\"reply_uname\":\"主播大大\",\"emots\":{\"[花]\":{\"url\":\"http://i0.hdslb.com/bfs/live/flower.png\",\"width\":20,\"height\":20}}}"
            }
          ],
          "打call [花]",
          [10086, "测试房管", 1],
          [18, "星牌"],
          [], [], [], 3
        ]
        """;
        using (var doc = JsonDocument.Parse(danmuStickerInfo))
        {
            var parsed = CoreLiveDanmakuClient.ParseDanmuMsg(doc.RootElement);
            check(parsed != null
                && parsed.IsSticker
                && parsed.EmoticonUrl == "https://i0.hdslb.com/bfs/live/sticker_big.png"
                && parsed.EmoticonUnique == "room_12345_9001"
                && parsed.Emotes.ContainsKey("[花]")
                && parsed.IsAdmin && parsed.Badge == "房管"
                && parsed.GuardLevel == 3
                && parsed.Medal == "星牌 18"
                && parsed.Mode == 5 && parsed.Color == 16478873
                && parsed.ReplyMid == 42 && parsed.ReplyUserName == "主播大大",
                $"CoreLiveDanmakuClient.ParseDanmuMsg extracts sticker, inline emots, admin/guard, color/mode and reply target");
        }

        // 3. 直播用户弹幕配置解析与软拦截错误友好映射
        const string userCfgJson = """
        {
          "info": { "is_room_admin": 1 },
          "property": { "danmu": { "length": 30, "color": 16478873, "mode": 5 } },
          "medal": { "curr_weared": { "medal_name": "影刃", "level": 21, "guard_level": 3 } }
        }
        """;
        using (var doc = JsonDocument.Parse(userCfgJson))
        {
            var cfg = ApiClient.ParseLiveUserDanmakuConfig(doc.RootElement);
            check(cfg.MaxLength == 30 && cfg.CurrentColor == 16478873 && cfg.CurrentMode == 5 && cfg.IsRoomAdmin && cfg.MedalName == "影刃" && cfg.MedalLevel == 21,
                $"ApiClient.ParseLiveUserDanmakuConfig parses room danmu length/color/mode/medal (max={cfg.MaxLength})");
        }
        check(ApiClient.MapLiveSendError("f").Contains("屏蔽词")
            && ApiClient.MapLiveSendError("msg in 1s").Contains("频繁")
            && ApiClient.MapLiveSendError("msg repeat").Contains("重复"),
            "ApiClient.MapLiveSendError maps Bilibili live soft-reject codes to friendly Chinese hints");

        // 4. 发弹幕样式设置持久化与非法值归一化
        var origDataDir = AppPaths.DataDir;
        var origCacheRoot = AppPaths.CacheRoot;
        var tempRoot = Path.Combine(Path.GetTempPath(), "BiliTouch-dmstyle-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, tempRoot);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, tempRoot);
            var s = CoreSvc.Settings;
            s.Load();
            s.UpdateDanmakuSendStyle(color: 0xFB7299u, mode: 5, fontSize: 36);
            s.Flush();
            s.ReloadFromDisk();
            check(s.DanmakuSendColor == 0xFB7299u && s.DanmakuSendMode == 5 && s.DanmakuSendFontSize == 36,
                "SettingsStore persists DanmakuSendColor/Mode/FontSize across reload");

            s.UpdateDanmakuSendStyle(color: 0x123456u, mode: 99, fontSize: 999);
            check(s.DanmakuSendMode == 1 && s.DanmakuSendFontSize == 25,
                "SettingsStore normalizes invalid DanmakuSendMode/FontSize back to defaults");
        }
        finally
        {
            typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!.SetValue(null, origDataDir);
            typeof(AppPaths).GetProperty(nameof(AppPaths.CacheRoot))!.SetValue(null, origCacheRoot);
            CoreSvc.Settings.Load();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestLiveChatAutoScrollAndStreamWatchdog(Action<bool, string> check)
    {
        // 1. 直播间弹幕自动滚动：布局撑高/新消息/窗口缩小时绝不误停自动跟随，仅在用户主动向上翻看时暂停
        var ctrl = new LiveChatAutoScrollController();
        check(ctrl.FollowLatest && ctrl.UnreadCount == 0,
            "LiveChatAutoScrollController starts in FollowLatest=true");

        // 新消息撑高 ScrollableHeight（用户未触碰滚轮）-> 保持跟随并请求贴底
        var snap1 = ctrl.OnViewChanged(verticalOffset: 400, scrollableHeight: 520, nowTick: 10000);
        check(ctrl.FollowLatest && snap1,
            "LiveChatAutoScrollController keeps FollowLatest=true and requests snap on non-user height growth");
        check(ctrl.ShouldSnapOnLayout(400, 520, 10050),
            "LiveChatAutoScrollController.ShouldSnapOnLayout snaps after async sticker/layout growth");

        // 用户滚轮向上翻看 -> 立刻暂停自动滚动，后续新消息计入未读
        var paused = ctrl.OnUserWheel(delta: 120, scrollableHeight: 520, nowTick: 11000);
        check(paused && !ctrl.FollowLatest,
            "LiveChatAutoScrollController pauses FollowLatest immediately on upward mouse wheel");
        var snap2 = ctrl.OnViewChanged(verticalOffset: 440, scrollableHeight: 520, nowTick: 11040);
        check(!ctrl.FollowLatest && !snap2,
            "LiveChatAutoScrollController does not snap back after user wheels up");
        var (shouldScroll, unread) = ctrl.OnMessageAppended();
        check(!shouldScroll && unread == 1,
            "LiveChatAutoScrollController increments unread count when paused");

        // 短列表向上滚 1 格（gap=16 < 28）在 180ms 窗口内不会被立刻吸回底部
        var shortCtrl = new LiveChatAutoScrollController();
        shortCtrl.OnUserWheel(delta: 120, scrollableHeight: 40, nowTick: 20000);
        shortCtrl.OnViewChanged(verticalOffset: 24, scrollableHeight: 40, nowTick: 20040);
        check(!shortCtrl.FollowLatest,
            "LiveChatAutoScrollController does not immediately re-latch after upward wheel on short list");

        // 用户滚回底部 -> 恢复 FollowLatest 并清零未读
        ctrl.OnUserWheel(delta: -120, scrollableHeight: 580, nowTick: 12500);
        var snap3 = ctrl.OnViewChanged(verticalOffset: 565, scrollableHeight: 580, nowTick: 12540);
        check(ctrl.FollowLatest && ctrl.UnreadCount == 0 && !snap3,
            "LiveChatAutoScrollController re-latches FollowLatest and clears unread when scrolled back to bottom");

        // 拖拽滚动条向上 -> 暂停跟随；点击回到最新 -> 立即恢复
        ctrl.OnScrollbarPointerState(true, 15000);
        ctrl.OnViewChanged(verticalOffset: 300, scrollableHeight: 580, nowTick: 15050);
        ctrl.OnScrollbarPointerState(false, 15100);
        check(!ctrl.FollowLatest,
            "LiveChatAutoScrollController pauses FollowLatest on scrollbar upward drag");
        ctrl.ResumeFollowLatest();
        check(ctrl.FollowLatest && ctrl.UnreadCount == 0,
            "LiveChatAutoScrollController.ResumeFollowLatest restores bottom tracking");

        // 2. 直播流断流/缓冲/僵死看门狗与退避重连
        var wd = new LiveStreamWatchdog();
        check(wd.Tick(PlaybackState.Ended, 100, isUserPaused: false, isLiveOnline: true, reconnectPending: false) == LiveWatchdogAction.TriggerRecoveryEnded,
            "LiveStreamWatchdog triggers recovery on unexpected live Ended state");
        check(wd.Tick(PlaybackState.Ended, 100, isUserPaused: true, isLiveOnline: true, reconnectPending: false) == LiveWatchdogAction.None,
            "LiveStreamWatchdog never triggers recovery when user intentionally paused");
        check(wd.Tick(PlaybackState.Ended, 100, isUserPaused: false, isLiveOnline: false, reconnectPending: false) == LiveWatchdogAction.None,
            "LiveStreamWatchdog never triggers recovery when anchor is offline");

        // 连续缓冲 12 秒才触发超时重连（前 11 秒不误触发）
        LiveWatchdogAction bufAct = LiveWatchdogAction.None;
        for (var i = 1; i <= 11; i++)
            bufAct = wd.Tick(PlaybackState.Buffering, 0, false, true, false);
        check(bufAct == LiveWatchdogAction.None,
            "LiveStreamWatchdog waits full 12s buffering threshold before triggering recovery");
        bufAct = wd.Tick(PlaybackState.Buffering, 0, false, true, false);
        check(bufAct == LiveWatchdogAction.TriggerRecoveryBufferingTimeout,
            "LiveStreamWatchdog triggers TriggerRecoveryBufferingTimeout at 12s");

        // 画面帧数僵死 12 秒触发恢复
        wd.ResetCountersForNewStream();
        wd.Tick(PlaybackState.Playing, 50, false, true, false);
        LiveWatchdogAction freezeAct = LiveWatchdogAction.None;
        for (var i = 1; i <= 11; i++)
            freezeAct = wd.Tick(PlaybackState.Playing, 50, false, true, false);
        check(freezeAct == LiveWatchdogAction.None,
            "LiveStreamWatchdog does not false-trigger frozen recovery before 12s");
        freezeAct = wd.Tick(PlaybackState.Playing, 50, false, true, false);
        check(freezeAct == LiveWatchdogAction.TriggerRecoveryFrozenFrame,
            "LiveStreamWatchdog triggers TriggerRecoveryFrozenFrame after 12s stagnant frames");

        // 退避重连上限 + 稳定播放 10 秒后自动清零重试计数
        var delays = new List<int>();
        while (wd.TryScheduleFreshReconnect(out var att, out var delayMs))
        {
            delays.Add(delayMs);
            if (att == 1) check(!LiveStreamWatchdog.ShouldVerifyLiveStatusBeforeReconnect(att), "Watchdog skips extra room metadata query on 1st fast reconnect");
            if (att == 2) check(LiveStreamWatchdog.ShouldVerifyLiveStatusBeforeReconnect(att), "Watchdog verifies live status before 2nd+ reconnect");
        }
        check(delays.Count == wd.MaxAutoReconnectAttempts && delays[0] < delays[^1],
            $"LiveStreamWatchdog backoff yields {delays.Count} ascending delays ({string.Join(",", delays)})");
        check(!wd.TryScheduleFreshReconnect(out _, out _),
            "LiveStreamWatchdog stops auto-reconnecting after max attempts");

        wd.ResetCountersForNewStream();
        LiveWatchdogAction stableAct = LiveWatchdogAction.None;
        for (var i = 1; i <= 10; i++)
            stableAct = wd.Tick(PlaybackState.Playing, 100 + i * 60, false, true, false);
        check(stableAct == LiveWatchdogAction.RecoveredStable && wd.AutoReconnectAttempts == 0,
            "LiveStreamWatchdog resets AutoReconnectAttempts after 10s of stable frame playback");

        // 3. 直播流备用节点解析：主线保留 HTTP-FLV，备用追加同协议多 CDN 与 HLS 分片流兜底
        const string playInfoJson = """
        {
          "playurl_info": {
            "playurl": {
              "stream": [
                {
                  "protocol_name": "http_stream",
                  "format": [{
                    "format_name": "flv",
                    "codec": [{
                      "current_qn": 10000,
                      "base_url": "/live-bvc/room.flv",
                      "url_info": [
                        { "host": "https://d1.bilivideo.com", "extra": "?a=1" },
                        { "host": "https://d2.bilivideo.com", "extra": "?a=2" }
                      ]
                    }]
                  }]
                },
                {
                  "protocol_name": "http_hls",
                  "format": [{
                    "format_name": "fmp4",
                    "codec": [{
                      "current_qn": 10000,
                      "base_url": "/live-bvc/room.m3u8",
                      "url_info": [
                        { "host": "https://hls1.bilivideo.com", "extra": "?h=1" }
                      ]
                    }]
                  }]
                }
              ]
            }
          }
        }
        """;
        using (var doc = JsonDocument.Parse(playInfoJson))
        {
            var mi = typeof(ApiClient).GetMethod("PickLiveUrlWithBackups", BindingFlags.NonPublic | BindingFlags.Static)!;
            var tup = ((string? url, List<string> backups, int actualQn))mi.Invoke(null, new object[] { doc.RootElement })!;
            check(tup.url == "https://d1.bilivideo.com/live-bvc/room.flv?a=1"
                && tup.backups.Count == 2
                && tup.backups[0].Contains("d2.bilivideo.com")
                && tup.backups[1].Contains("hls1.bilivideo.com/live-bvc/room.m3u8"),
                $"PickLiveUrlWithBackups prioritizes FLV primary and appends FLV CDN + HLS backups (count={tup.backups.Count})");
        }

        // 4. 直播间可选线路解析、排序、节点标签格式化与偏好匹配
        const string multiRouteJson = """
        {
          "playurl_info": {
            "playurl": {
              "stream": [
                {
                  "protocol_name": "http_hls",
                  "format": [
                    {
                      "format_name": "ts",
                      "codec": [{
                        "codec_name": "avc",
                        "current_qn": 10000,
                        "base_url": "/live/room.m3u8",
                        "url_info": [{ "host": "https://d0--cn-sh-ct.bilivideo.com", "extra": "?ts=1" }]
                      }]
                    },
                    {
                      "format_name": "fmp4",
                      "codec": [{
                        "codec_name": "avc",
                        "current_qn": 10000,
                        "base_url": "/live/room_fmp4.m3u8",
                        "url_info": [{ "host": "https://d1--cn-gotcha208.bilivideo.com", "extra": "?f=1" }]
                      }]
                    }
                  ]
                },
                {
                  "protocol_name": "http_stream",
                  "format": [{
                    "format_name": "flv",
                    "codec": [
                      {
                        "codec_name": "hevc",
                        "current_qn": 10000,
                        "base_url": "/live/room_hevc.flv",
                        "url_info": [{ "host": "https://d1--cn-gotcha209.bilivideo.com", "extra": "?h=1" }]
                      },
                      {
                        "codec_name": "avc",
                        "current_qn": 10000,
                        "base_url": "/live/room_avc.flv",
                        "url_info": [
                          { "host": "https://d1--cn-gotcha208.bilivideo.com", "extra": "?a=1" },
                          { "host": "https://cn-bj-cu-01.bilivideo.com", "extra": "?a=2" }
                        ]
                      }
                    ]
                  }]
                }
              ]
            }
          }
        }
        """;
        using (var doc = JsonDocument.Parse(multiRouteJson))
        {
            var lines = ApiClient.ParseLiveStreamLines(doc.RootElement);
            check(lines.Count == 5
                && lines[0].Key == "http_stream:flv:avc:0" && lines[0].ShortLabel == "线路 1" && lines[0].HostTag == "gotcha208" && lines[0].DisplayLabel.Contains("FLV 低延迟")
                && lines[1].Key == "http_stream:flv:avc:1" && lines[1].HostTag == "bj-cu-01"
                && lines[2].Key == "http_stream:flv:hevc:0" && lines[2].DisplayLabel.Contains("HEVC")
                && lines[3].Key == "http_hls:fmp4:avc:0" && lines[3].IsHls && lines[3].DisplayLabel.Contains("HLS 抗弱网")
                && lines[4].Key == "http_hls:ts:avc:0" && lines[4].IsHls,
                $"ParseLiveStreamLines sorts FLV(AVC)->FLV(HEVC)->HLS(fMP4)->HLS(TS) with readable host tags (count={lines.Count})");

            check(LiveStreamLine.MatchPreferredIndex(lines, "http_hls:fmp4:avc:0") == 3,
                "LiveStreamLine.MatchPreferredIndex matches exact user-selected route key");
            check(LiveStreamLine.MatchPreferredIndex(lines, "http_hls:fmp4:avc:9") == 3,
                "LiveStreamLine.MatchPreferredIndex falls back to same protocol+format+codec when CDN slot changes");
            check(LiveStreamLine.MatchPreferredIndex(lines, "http_hls:ts:hevc:0") == 4,
                "LiveStreamLine.MatchPreferredIndex falls back to same protocol+format when codec unavailable");
            check(LiveStreamLine.MatchPreferredIndex(lines, "unknown:x:y:0") == 0,
                "LiveStreamLine.MatchPreferredIndex falls back to index 0 for unknown preference");
        }
    }
}
