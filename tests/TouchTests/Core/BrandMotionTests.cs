using BiliTouch.Services;
using BiliTouch.Models;

internal static class BrandMotionTests
{
    public static void Run(Action<bool,string> check)
    {
        var hold = new DynamicTripleHold();
        hold.Begin(0);
        hold.Stop(120, false);
        check(!hold.Consumed && !hold.Advance(2000), "short press remains a dynamic like");
        hold.Begin(0);
        check(!hold.Advance(250) && hold.Consumed, "ring consumes the trailing click");
        hold.Stop(1000, false);
        check(!hold.Advance(1201) && hold.Consumed, "release during progress cancels both actions");
        hold.Begin(0);
        hold.Stop(120, true);
        check(!hold.Advance(1300) && hold.Consumed, "sliding off cancels both actions");
        hold.Begin(0);
        check(!hold.Advance(1199) && hold.Advance(1200) && !hold.Advance(1220), "one submission at full progress");
        var video = new VideoItem { Bvid = "BVfixture" };
        var post = new DynamicItem { Video = video, Kind = DynamicKind.Video };
        var forward = new DynamicItem { Original = post, Kind = DynamicKind.Forward };
        check(DynamicTripleHold.Target(post) == video && DynamicTripleHold.Target(forward) == video,
            "forward triple targets original video");
        forward.OriginalDeleted = true;
        check(DynamicTripleHold.Target(forward) == null && DynamicTripleHold.Target(new DynamicItem()) == null,
            "deleted and text-only posts have no triple");
        var signals = new BrandSignals();
        BrandClip? Signal(BrandSignal s, long ms) => signals.Request(s, BrandMode.Natural, ms, true);
        check(signals.Request(BrandSignal.Download, BrandMode.Natural, 0, false) == null &&
              signals.Request(BrandSignal.Download, BrandMode.Static, 0, true) == null &&
              signals.Request(BrandSignal.Download, BrandMode.Greetings, 0, true) == null &&
              Signal(BrandSignal.Download, 1) == BrandClip.Smile, "hidden and disabled events do not consume the next signal");
        check(Signal(BrandSignal.Network, 20000) == null && Signal(BrandSignal.Network, 20001) == BrandClip.Sweat &&
              Signal(BrandSignal.Download, 90000) == null && Signal(BrandSignal.Download, 90001) == BrandClip.Smile &&
              Signal(BrandSignal.Network, 200000) == null && Signal(BrandSignal.Network, 200001) == BrandClip.Sweat,
              "one-shot signals retain independent and shared cooldowns");
        check(BrandSignals.IsNetworkFailure("DNS 解析失败") && BrandSignals.IsNetworkFailure("网络请求超时（建立连接超时）") &&
              BrandSignals.IsNetworkFailure("HTTP 503 服务暂时不可用") && !BrandSignals.IsNetworkFailure("当前网络请求过于频繁") &&
              !BrandSignals.IsNetworkFailure("HTTP 403 访问被拒绝") && !BrandSignals.IsNetworkFailure("需要登录") &&
              !BrandSignals.IsNetworkFailure(null), "only explicit connection and gateway failures animate");
        check(MusicPlaybackCue.IsMusic(new VideoDetail { RegionIdV2 = 1003 }, "无标题") &&
              MusicPlaybackCue.IsMusic(new VideoDetail { RegionId = 3 }, "无标题") &&
              MusicPlaybackCue.IsMusic(new VideoDetail { RegionName = "演奏" }, "无标题") &&
              MusicPlaybackCue.IsMusic(null, "【翻唱】测试") && MusicPlaybackCue.IsMusic(null, "Test Official MV"),
              "region metadata and strong fallback markers detect music");
        check(!MusicPlaybackCue.IsMusic(new VideoDetail { RegionIdV2 = 1008 }, "【翻唱】游戏") &&
              !MusicPlaybackCue.IsMusic(null, "【钢琴】教学") && !MusicPlaybackCue.IsMusic(null, "游戏BGM怎么关") &&
              !MusicPlaybackCue.IsMusic(null, "音乐软件推荐"), "avoid misleading titles and contradicting categories");
        var music = new MusicPlaybackCue();
        bool Sample(long ms, bool playing = true) => music.Sample(ms, playing, null, "【翻唱】测试");
        check(!Sample(0) && !Sample(2500) && !Sample(3100, false) && !Sample(9000) && !Sample(11999) &&
              Sample(12000) && Sample(150000) && !Sample(150001, false) &&
              !Sample(150010) && !Sample(153009) && Sample(153010), "audible music holds until pause and reacquires after three seconds");
        music.Reset();
        check(!Sample(160000) && Sample(163000), "changing media re-arms music detection");
        var noon = new DateTime(2026,12,23,12,0,0);
        GreetingPeriod At(int h) => GreetingPeriod.At(noon.Date.AddHours(h));
        check(At(4).Clip == BrandClip.Sleep && At(5).Clip == BrandClip.Arrive &&
              At(11).Clip == BrandClip.Lunch && At(13).Clip == BrandClip.Drink &&
              At(18).Clip == BrandClip.Rose && At(23).Clip == BrandClip.Sleep, "five greeting boundaries");
        check(At(23) == At(28) && At(23) != At(47), "midnight is not a new late-night greeting");
        var state = new BrandMotion();
        foreach (var activeMode in new[] { BrandMode.Natural, BrandMode.Lively })
        {
            var startup = new BrandMotion();
            check(startup.Request(BrandCue.Greeting, activeMode, At(13), 0, false) == BrandClip.Peek &&
                  startup.Request(BrandCue.Greeting, activeMode, At(13), 15000, false) == null &&
                  startup.Request(BrandCue.Greeting, activeMode, At(18), 30000, false) == BrandClip.Rose,
                  "one entrance and no duplicate greeting in " + activeMode);
        }
        var mode = BrandMode.Static;
        BrandClip? Request(BrandCue cue, long ms, bool busy = false) => state.Request(cue, mode, At(13), ms, busy);
        check(Enum.GetValues<BrandCue>().All(c => Request(c, 0) == null), "static mode suppresses every automatic cue");
        mode = BrandMode.Greetings;
        check(Request(BrandCue.Greeting, 0, true) == null && state.FirstGreeting &&
              Request(BrandCue.Greeting, 50) == BrandClip.Drink && !state.FirstGreeting,
            "busy logo never consumes greeting");
        check(Request(BrandCue.Greeting, 18000) == null && Request(BrandCue.Refresh, 19000) == null,
            "quiet mode greets only once per period");
        mode = BrandMode.Natural;
        check(Request(BrandCue.Refresh, 20000) == BrandClip.Arrive && Request(BrandCue.Refresh, 79000) == null &&
              Request(BrandCue.Refresh, 80000) == BrandClip.Arrive, "refresh keeps its own cooldown");
        foreach (var m in Enum.GetValues<BrandMode>())
        {
            var enabled = m is BrandMode.Natural or BrandMode.Lively;
            BrandClip? D(bool t, bool h, bool c, bool v = true) => BrandMotion.RailDomain(m, v, t, h, c);
            check(D(true, true, true) == (enabled ? BrandClip.Typing : null) &&
                  D(false, true, true) == (enabled ? BrandClip.Pat : null) &&
                  D(false, false, true) == (enabled ? BrandClip.Cheer : null) &&
                  D(false, false, false) == null && D(true, true, true, false) == null,
                  "domain priority, release and hidden mode: " + m);
        }
        state.Activity(155000);
        check(Request(BrandCue.Idle, 165000) == null, "no early idle animation");
        check(Request(BrandCue.Idle, 510000) == null, "no unattended blinking");
        state.Activity(510000);
        check(Request(BrandCue.Idle, 514000) == null && Request(BrandCue.Idle, 517000) == BrandClip.Shy,
            "idle waits for activity to settle");
        state.Resume(1000000, mode);
        check(Request(BrandCue.Idle, 1010000) == null, "resume does not replay old timers");
        mode = BrandMode.Lively;
        check(Request(BrandCue.Refresh, 1011000) == BrandClip.Arrive &&
              Request(BrandCue.Idle, 1011001) == null, "lively cooldown applies to one-shots, not held domains");
        check(state.Request(BrandCue.Greeting, mode, At(18), 1111000, false) == BrandClip.Rose,
            "evening greeting replaces afternoon");
        mode = BrandMode.Natural;
        check(Request(BrandCue.Record, 1111100, true) == BrandClip.Record &&
              Request(BrandCue.Record, 1113000) == null && Request(BrandCue.Record, 1114100) == BrandClip.Record,
            "island feedback takes priority over greetings and repeated drops are throttled");
        check(Request(BrandCue.Mute, 1114200) == BrandClip.Mute && Request(BrandCue.Mute, 1115200) == null,
            "explicit mute is independent of island drop cooldown");
        check(Request(BrandCue.Like, 1115250) == BrandClip.Like &&
              Request(BrandCue.Dislike, 1115260) == BrandClip.Dislike &&
              Request(BrandCue.Coin, 1115270) == BrandClip.Money &&
              Request(BrandCue.Coin, 1115280) == null, "interaction clips use independent cooldowns");
        check(Request(BrandCue.Triple, 1115300, true) == BrandClip.Ten &&
              Request(BrandCue.Triple, 1115400) == null, "triple celebrates once with ten");
        mode = BrandMode.Greetings;
        check(Request(BrandCue.Triple, 1200000) == null && Request(BrandCue.Mute, 1200000) == null && Request(BrandCue.Record, 1200000) == null,
            "greetings-only mode suppresses action feedback");
    }
}
