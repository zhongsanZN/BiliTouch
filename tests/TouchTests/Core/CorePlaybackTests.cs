using System;
using System.Collections.Generic;
using BiliTouch;
using BiliTouch.Helpers;
using BiliTouch.Playback;

/// <summary>
/// v0.4 共享核心与无 UI 弹幕引擎回归测试（纳入 --ci）。
/// 验证 BiliTouch.Core 单例同一性、CoreHost 适配规则以及 DanmakuEngine 防追尾/Seek 复位不变量。
/// </summary>
internal static class CorePlaybackTests
{
    public static void Run(Action<bool, string> check)
    {
        foreach (double dpi in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            int width = (int)(1000 * dpi), height = (int)(56 * dpi);
            var spans = CaptionGeometry.Build(width, height, dpi,
                [(350.2, 16, 649.8, 64), (860, 4, 1002, 40), (760, 44, 910, 88), (-5, 18, 56, 60)]);
            bool Drag(double x, double y) => spans.Any(s => x * dpi >= s.Left && x * dpi < s.Right && y * dpi < s.Height);
            check(Drag(200, 54) && Drag(700, 54) && !Drag(200, 56), $"caption: full height on either side at {dpi}");
            check(!Drag(500, 32) && !Drag(20, 30) && !Drag(900, 20), $"caption: search, brand and controls excluded at {dpi}");
            check(Drag(800, 40) && !Drag(800, 44) && !Drag(860, 50), $"caption: preserve space above second row at {dpi}");
        }
        check(CaptionGeometry.Build(1280, 0, 1, []).Count == 0, "caption: no drag area in fullscreen");

        // 1. CoreSvc 与 WPF Svc 单例严格同源，杜绝双份实例分裂状态
        check(ReferenceEquals(Svc.Api, CoreSvc.Api), "Svc.Api delegates to CoreSvc.Api singleton");
        check(ReferenceEquals(Svc.Session, CoreSvc.Session), "Svc.Session delegates to CoreSvc.Session singleton");
        check(ReferenceEquals(Svc.Settings, CoreSvc.Settings), "Svc.Settings delegates to CoreSvc.Settings singleton");
        check(ReferenceEquals(Svc.UserState, CoreSvc.UserState), "Svc.UserState delegates to CoreSvc.UserState singleton");

        // 2. CoreHost 显卡 LUID 校验与主屏尺寸兜底
        check(CoreHost.NormalizeUiAdapterId("00000000:0001ab2c") == "00000000:0001AB2C",
            "CoreHost.NormalizeUiAdapterId normalizes valid LUID to uppercase");
        check(CoreHost.NormalizeUiAdapterId("invalid") == "auto",
            "CoreHost.NormalizeUiAdapterId rejects invalid LUID back to auto");
        check(CoreHost.NormalizeDecoderAdapterId("software") == "software",
            "CoreHost.NormalizeDecoderAdapterId preserves software mode");
        var (sw, sh) = CoreHost.GetPrimaryScreenSize();
        check(sw > 0 && sh > 0, $"CoreHost.GetPrimaryScreenSize returns valid bounds ({sw}x{sh})");

        // 3. DanmakuEngine 时间轴发射、防追尾泳道、Seek 复位与固定弹幕淡出
        var engine = new DanmakuEngine();
        var timeline = new List<RawDanmaku>
        {
            new(1.0, "短", 1, 0xFFFFFF),
            new(1.2, "这是一条很长很快的弹幕用来测试防追尾泳道分配是否会避开第零轨道", 1, 0xFB7299),
            new(1.5, "顶部固定测试", 5, 0x00AEEC),
            new(1.6, "底部固定测试", 4, 0xFFE066)
        };
        engine.LoadTimeline(timeline);
        check(engine.TotalLoaded == 4, "DanmakuEngine loads and sorts timeline");

        var frame1 = engine.Step(1.7, 0.016, 1280, 720, isPlaying: true);
        check(frame1.Count == 4, $"DanmakuEngine spawns rolling + top + bottom danmaku (count={frame1.Count})");
        check(frame1[0].Lane != frame1[1].Lane,
            $"DanmakuEngine anti-rear-end separates fast long danmaku onto another lane ({frame1[0].Lane} != {frame1[1].Lane})");

        var xBefore = frame1[0].CurrentX;
        var frameMid = engine.Step(2.2, 0.016, 1280, 720, isPlaying: true);
        check(frameMid[0].CurrentX < xBefore,
            $"Rolling danmaku moves smoothly leftward with media clock ({xBefore:F1} -> {frameMid[0].CurrentX:F1})");

        // Seek 回退应清空在屏并重置发射指针
        var frameSeekBack = engine.Step(0.2, 0.016, 1280, 720, isPlaying: true);
        check(frameSeekBack.Count == 0, "DanmakuEngine clears active items on backward seek");

        // 实时突发发射（用于直播/高密压测）
        for (var i = 0; i < 60; i++)
            engine.EmitImmediate($"压测弹幕 #{i}", 0xFFFFFF, 1, 1280, 720);
        var burstFrame = engine.Step(0.3, 0.016, 1280, 720, isPlaying: true);
        check(burstFrame.Count > 0 && burstFrame.Count <= engine.MaxActiveItems,
            $"DanmakuEngine caps burst density cleanly (active={burstFrame.Count})");
    }
}
