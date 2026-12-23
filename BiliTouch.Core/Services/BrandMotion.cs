namespace BiliTouch.Services;

public enum BrandMode { Static, Greetings, Natural, Lively }
internal enum BrandCue { Greeting, Refresh, Idle, Mute, Record, Triple, Like, Dislike, Coin }
internal enum BrandClip { Peek, Arrive, Lunch, Drink, Cheer, Sleep, Typing, Pat, Shy, Mute, Record, Ten, Like, Dislike, Money, Rose, Smile, Sweat }

internal readonly record struct GreetingPeriod(DateOnly Day, string Text, BrandClip Clip)
{
    internal static GreetingPeriod At(DateTime local)
    {
        // 午夜前后是同一个深夜，不要在零点再问候一次。
        var day = DateOnly.FromDateTime(local.Hour < 5 ? local.AddHours(-5) : local);
        return local.Hour switch
        {
            >= 5 and < 11 => new(day, "早上好", BrandClip.Arrive),
            >= 11 and < 13 => new(day, "中午好", BrandClip.Lunch),
            >= 13 and < 18 => new(day, "下午好", BrandClip.Drink),
            >= 18 and < 23 => new(day, "晚上好", BrandClip.Rose),
            _ => new(day, "夜深了", BrandClip.Sleep)
        };
    }
}

// 时段使用本地时间，冷却使用单调时钟。被挡住的交互不排队，也不在恢复焦点后补播。
internal sealed class BrandMotion
{
    private GreetingPeriod? _greeted;
    internal bool FirstGreeting => _greeted == null;
    private readonly Dictionary<BrandCue, long> _last = new();
    private long _lastStart = -1;
    private long _lastActivity;
    private long _idleDue;

    internal void Activity(long now) => _lastActivity = now;
    internal void Resume(long now, BrandMode mode)
    {
        Activity(now);
        _idleDue = now + (mode == BrandMode.Lively
            ? Random.Shared.Next(90, 151) : Random.Shared.Next(240, 421)) * 1000L;
    }

    internal BrandClip? Request(BrandCue cue, BrandMode mode, GreetingPeriod period, long now, bool busy)
    {
        if (mode == BrandMode.Static) return null;
        if (mode == BrandMode.Greetings && cue != BrandCue.Greeting) return null;
        bool lively = mode == BrandMode.Lively;
        // 已完成的用户操作优先于问候和待机。按操作分别防抖，互不吞掉反馈。
        if (ActionClip(cue) is { } clip)
        {
            if (_last.TryGetValue(cue, out var time) && now - time < (lively ? 1500 : 3000)) return null;
            _last[cue] = _lastStart = now;
            Resume(now, mode);
            return clip;
        }
        if (busy) return null;
        if (_lastStart >= 0 && now - _lastStart < (lively ? 6000 : 12000)) return null;
        if (cue == BrandCue.Greeting)
        {
            if (_greeted == period) return null;
            // 启动只做一次探头。同一时段不再紧跟第二段动作。
            bool enter = FirstGreeting && mode is BrandMode.Natural or BrandMode.Lively;
            _greeted = period;
            if (enter)
            {
                _lastStart = now;
                Resume(now, mode);
                return BrandClip.Peek;
            }
        }
        else if (cue == BrandCue.Idle)
        {
            if (now < _idleDue || now - _lastActivity is < 6000 or > 90000) return null;
        }
        else if (_last.TryGetValue(cue, out var previous) && now - previous < (lively ? 20000 : 60000))
            return null;

        _last[cue] = _lastStart = now;
        Resume(now, mode);
        return cue switch
        {
            BrandCue.Greeting => period.Clip,
            BrandCue.Refresh => BrandClip.Arrive,
            _ => BrandClip.Shy
        };
    }

    internal static BrandClip? RailDomain(BrandMode mode, bool visible, bool typing, bool pat, bool music) =>
        !visible || mode is not (BrandMode.Natural or BrandMode.Lively) ? null :
        typing ? BrandClip.Typing : pat ? BrandClip.Pat : music ? BrandClip.Cheer : null;

    internal static BrandClip? ActionClip(BrandCue cue) => cue switch
    {
        BrandCue.Mute => BrandClip.Mute,
        BrandCue.Like => BrandClip.Like,
        BrandCue.Dislike => BrandClip.Dislike,
        BrandCue.Coin => BrandClip.Money,
        BrandCue.Triple => BrandClip.Ten,
        BrandCue.Record => BrandClip.Record,
        _ => null
    };
}
