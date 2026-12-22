using System;
using System.Collections.Generic;
using BiliTouch.Helpers;
using BiliTouch.Services;

namespace BiliTouch.Playback;

/// <summary>
/// 弹幕内联表情或独立大表情/收藏集贴纸的图片描述。
/// </summary>
public sealed record DanmakuEmoteInfo(
    string Url,
    float Width = 0f,
    float Height = 0f,
    bool IsSticker = false);

/// <summary>
/// 弹幕文本与内联表情混排切分片段（纯文本或单个 [表情] 节点）。
/// </summary>
public readonly record struct DanmakuSegment(string? Text, string? Token, DanmakuEmoteInfo? Emote)
{
    public bool IsEmote => Emote != null && !string.IsNullOrWhiteSpace(Emote.Url);
}

/// <summary>
/// 活跃在屏弹幕的轻量渲染描述（值类型结构，供 Win2D Direct2D 渲染循环零分配遍历）。
/// </summary>
public struct ActiveDanmakuItem
{
    public string Text;
    public uint ColorRgb;
    public int Mode; // 1=滚动, 4=底部, 5=顶部
    public double SpawnMediaTime;
    public double DurationSeconds;
    public float FontSize;
    public float MeasuredWidth;
    public float Y;
    public int Lane;
    public float CurrentX;
    public float CurrentOpacity;
    public bool IsLive;
    public bool IsSelf;
    public DanmakuEmoteInfo? Sticker;
    public IReadOnlyDictionary<string, DanmakuEmoteInfo>? InlineEmotes;
}

/// <summary>
/// UI 无关的高性能弹幕轨道调度器：
///   · 复用 BiliTouch.Core 的 RawDanmaku、DanmakuMotion 与 DanmakuKeywordFilter；
///   · 内置防追尾泳道算法，确保快弹幕不会撞上前面慢弹幕；
///   · 支持播中异步载入时间轴不丢实时弹幕、直播/暂停态实时弹幕照常滚动；
///   · 稳态更新与渲染快照零托管堆分配，直接服务于 Win2D 120Hz Direct2D 直绘。
/// </summary>
public sealed class DanmakuEngine
{
    private readonly List<RawDanmaku> _timeline = new();
    private readonly List<ActiveDanmakuItem> _active = new(256);
    // 时间轴弹幕（媒体时钟域）与实时/自发/直播弹幕（墙钟域 _liveClock）分轨调度，彻底杜绝两套时钟域互相污染导致固定弹幕丢弃或重叠
    private readonly double[] _scrollLaneFreeAt = new double[64];
    private readonly double[] _scrollLaneTailSpeed = new double[64];
    private readonly double[] _scrollLaneTailSpawn = new double[64];
    private readonly double[] _scrollLaneTailWidth = new double[64];
    private readonly double[] _topLaneFreeAt = new double[32];
    private readonly double[] _bottomLaneFreeAt = new double[32];

    private readonly double[] _liveScrollLaneFreeAt = new double[64];
    private readonly double[] _liveScrollLaneTailSpeed = new double[64];
    private readonly double[] _liveScrollLaneTailSpawn = new double[64];
    private readonly double[] _liveScrollLaneTailWidth = new double[64];
    private readonly double[] _liveTopLaneFreeAt = new double[32];
    private readonly double[] _liveBottomLaneFreeAt = new double[32];

    private readonly Dictionary<string, double> _recentTimelineTextTime = new(StringComparer.Ordinal);

    private int _nextTimelineIndex;
    private double _lastMediaTime = -1;
    private double _liveClock;
    private DanmakuKeywordFilter? _keywordFilter;

    public bool Enabled { get; set; } = true;
    public float AreaFraction { get; set; } = 0.65f;
    public float BaseFontSize { get; set; } = 20f;
    public float Opacity { get; set; } = 0.88f;
    public int SpeedLevel { get; set; } = 2;
    public int MaxActiveItems { get; set; } = 320;
    public bool ShowOutline { get; set; } = true;
    public bool Colorful { get; set; } = true;
    public bool AllowScroll { get; set; } = true;
    public bool AllowFixed { get; set; } = true;
    public bool AllowColorful { get; set; } = true;
    public bool AllowAdvanced { get; set; } = true;
    public bool SmartFilter { get; set; } = true;

    public int TotalLoaded => _timeline.Count;
    public int ActiveCount => _active.Count;

    public void ApplySettings(SettingsStore s)
    {
        Enabled = s.DanmakuEnabled;
        AreaFraction = Math.Clamp(s.DanmakuAreaPercent / 100f, 0.25f, 1.0f);
        Opacity = Math.Clamp(s.DanmakuOpacityPercent / 100f, 0.2f, 1.0f);
        BaseFontSize = Math.Clamp(20f * s.DanmakuFontScalePercent / 100f, 14f, 44f);
        SpeedLevel = Math.Clamp(s.DanmakuSpeedLevel, 0, 4);
        ShowOutline = s.DanmakuOutline;
        Colorful = s.DanmakuColorful;
        AllowScroll = s.DanmakuFilterScroll;
        AllowFixed = s.DanmakuFilterFixed;
        AllowColorful = s.DanmakuFilterColorful;
        AllowAdvanced = s.DanmakuFilterAdvanced;
        SmartFilter = s.DanmakuSmartFilter;
        _keywordFilter = DanmakuKeywordFilter.Build(s.DanmakuBlockKeywords);
    }

    public void LoadTimeline(IEnumerable<RawDanmaku> items, double currentMediaTime = 0)
    {
        _timeline.Clear();
        _timeline.AddRange(items);
        _timeline.Sort(static (a, b) => a.Time.CompareTo(b.Time));

        // 保留已发射的实时/自发弹幕，只重置时间轴游标到当前播放位置
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            if (!_active[i].IsLive) _active.RemoveAt(i);
        }
        var target = Math.Max(0, currentMediaTime);
        _lastMediaTime = target;
        _nextTimelineIndex = LowerBound(Math.Max(0, target - 0.5));
    }

    public void ResetPlayback(double mediaTimeSeconds)
    {
        _active.Clear();
        ClearLanes();
        _lastMediaTime = Math.Max(0, mediaTimeSeconds);
        _nextTimelineIndex = LowerBound(_lastMediaTime);
    }

    public void ClearAll()
    {
        _timeline.Clear();
        _active.Clear();
        ClearLanes();
        _nextTimelineIndex = 0;
        _lastMediaTime = -1;
    }

    private void ClearLanes(bool includeLive = true)
    {
        Array.Clear(_scrollLaneFreeAt);
        Array.Clear(_scrollLaneTailSpeed);
        Array.Clear(_scrollLaneTailSpawn);
        Array.Clear(_scrollLaneTailWidth);
        Array.Clear(_topLaneFreeAt);
        Array.Clear(_bottomLaneFreeAt);
        _recentTimelineTextTime.Clear();
        if (includeLive)
        {
            Array.Clear(_liveScrollLaneFreeAt);
            Array.Clear(_liveScrollLaneTailSpeed);
            Array.Clear(_liveScrollLaneTailSpawn);
            Array.Clear(_liveScrollLaneTailWidth);
            Array.Clear(_liveTopLaneFreeAt);
            Array.Clear(_liveBottomLaneFreeAt);
        }
    }

    public void EmitImmediate(string text, uint colorRgb = 0xFFFFFF, int mode = 1, float viewportWidth = 1280f, float viewportHeight = 720f, bool isSelf = false)
        => EmitImmediate(text, colorRgb, mode, viewportWidth, viewportHeight, isSelf, sticker: null, inlineEmotes: null);

    public void EmitImmediate(
        string? text,
        uint colorRgb,
        int mode,
        float viewportWidth,
        float viewportHeight,
        bool isSelf,
        DanmakuEmoteInfo? sticker,
        IReadOnlyDictionary<string, DanmakuEmoteInfo>? inlineEmotes)
    {
        if (!Enabled) return;
        var hasSticker = sticker != null && !string.IsNullOrWhiteSpace(sticker.Url);
        var clean = (text ?? "").Trim();
        if (clean.Length == 0 && !hasSticker) return;

        var raw = new RawDanmaku(_liveClock, clean, mode, colorRgb);
        if (!isSelf)
        {
            if (!PassesFilter(raw, hasSticker)) return;
            if (_active.Count >= MaxActiveItems) return;
        }
        var finalColor = Colorful ? colorRgb : 0xFFFFFFu;
        var safeEmotes = inlineEmotes is { Count: > 0 } ? inlineEmotes : null;
        TrySpawn(new RawDanmaku(_liveClock, clean, mode, finalColor), _liveClock, viewportWidth, viewportHeight, isLive: true, isSelf: isSelf,
            sticker: hasSticker ? sticker : null, inlineEmotes: safeEmotes);
    }

    public bool HasAnimationWork(bool isPlaying)
    {
        if (!Enabled) return false;
        if (_active.Count > 0) return true;
        return isPlaying && _nextTimelineIndex < _timeline.Count;
    }

    /// <summary>当前帧是否存在实际需要位移/淡出的活跃弹幕（暂停态下仅实时/自发弹幕需要继续推进，避免冻结时间轴弹幕空转耗电）。</summary>
    public bool HasMovingItems(bool isPlaying)
    {
        if (!Enabled || _active.Count == 0) return false;
        if (isPlaying) return true;
        for (var i = 0; i < _active.Count; i++)
        {
            if (_active[i].IsLive) return true;
        }
        return false;
    }

    /// <summary>
    /// 按当前媒体时间推进弹幕状态并返回当前帧应绘制列表（供 Win2D Draw 循环直接读取）。
    /// </summary>
    public IReadOnlyList<ActiveDanmakuItem> Step(double mediaTimeSeconds, double wallDeltaSeconds, float viewportWidth, float viewportHeight, bool isPlaying)
    {
        if (!Enabled || viewportWidth < 64 || viewportHeight < 64)
        {
            return Array.Empty<ActiveDanmakuItem>();
        }

        // 实时弹幕/自发弹幕/直播弹幕的墙钟始终推进，即使视频尚未开播或处于暂停态也不会卡在屏幕右侧边缘
        _liveClock += Math.Clamp(wallDeltaSeconds, 0, 0.1);

        // 检测 Seek 回退或大幅前跳
        if (_lastMediaTime >= 0 && (mediaTimeSeconds < _lastMediaTime - 0.5 || mediaTimeSeconds > _lastMediaTime + 3.0))
        {
            // Seek 时只清理时间轴弹幕与时间轴轨道，保留实时弹幕及其轨道
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                if (!_active[i].IsLive)
                {
                    var last = _active.Count - 1;
                    if (i != last) _active[i] = _active[last];
                    _active.RemoveAt(last);
                }
            }
            ClearLanes(includeLive: false);
            _nextTimelineIndex = LowerBound(Math.Max(0, mediaTimeSeconds));
        }
        _lastMediaTime = mediaTimeSeconds;

        // 1. 发射时间轴内到达当前时刻的弹幕（每帧上限 16 条防止瞬时爆帧；超出的留在队列中下一帧继续发射，不丢弃）
        if (isPlaying)
        {
            var spawnedThisFrame = 0;
            while (_nextTimelineIndex < _timeline.Count && _timeline[_nextTimelineIndex].Time <= mediaTimeSeconds)
            {
                var dm = _timeline[_nextTimelineIndex];
                if (mediaTimeSeconds - dm.Time > 1.2)
                {
                    _nextTimelineIndex++;
                    continue;
                }
                if (spawnedThisFrame >= 16 || _active.Count >= MaxActiveItems)
                    break;

                _nextTimelineIndex++;
                if (!PassesFilter(dm)) continue;
                if (SmartFilter && ShouldSmartThrottle(dm.Text, dm.Time)) continue;

                var effDm = Colorful ? dm : new RawDanmaku(dm.Time, dm.Text, dm.Mode, 0xFFFFFFu);
                if (TrySpawn(effDm, dm.Time, viewportWidth, viewportHeight, isLive: false, isSelf: false))
                {
                    spawnedThisFrame++;
                }
            }
        }

        // 2. 推进并裁剪已离屏弹幕（O(1) 尾交换删除，避免 64B 结构体数组大块搬移）
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var item = _active[i];
            var clock = item.IsLive ? _liveClock : mediaTimeSeconds;
            var elapsed = clock - item.SpawnMediaTime;
            if (elapsed >= item.DurationSeconds || elapsed < -0.5)
            {
                var last = _active.Count - 1;
                if (i != last) _active[i] = _active[last];
                _active.RemoveAt(last);
                continue;
            }

            if (item.Mode is 4 or 5)
            {
                item.CurrentX = MathF.Max(8f, (viewportWidth - item.MeasuredWidth) * 0.5f);
                item.CurrentOpacity = (float)(DanmakuMotion.FixedOpacity(elapsed, item.DurationSeconds) * Opacity);
            }
            else
            {
                item.CurrentX = (float)DanmakuMotion.RollingX(viewportWidth, item.MeasuredWidth, elapsed, item.DurationSeconds);
                item.CurrentOpacity = Opacity;
            }

            _active[i] = item;
        }

        return _active;
    }

    private bool PassesFilter(RawDanmaku dm, bool allowEmptyText = false)
    {
        if (!allowEmptyText && string.IsNullOrWhiteSpace(dm.Text)) return false;
        if (dm.Mode is 4 or 5)
        {
            if (!AllowFixed) return false;
        }
        else if (dm.Mode >= 7)
        {
            if (!AllowAdvanced) return false;
        }
        else
        {
            if (!AllowScroll) return false;
        }

        if (!AllowColorful && (dm.Color & 0xFFFFFF) != 0xFFFFFF) return false;
        if (!string.IsNullOrEmpty(dm.Text) && _keywordFilter != null && _keywordFilter.IsBlocked(dm.Text)) return false;
        return true;
    }

    private bool ShouldSmartThrottle(string text, double mediaTime)
    {
        if (_active.Count < (int)(MaxActiveItems * 0.5)) return false;
        if (_recentTimelineTextTime.Count > 256) _recentTimelineTextTime.Clear();
        if (_recentTimelineTextTime.TryGetValue(text, out var lastTime) && mediaTime - lastTime < 2.0)
            return true;
        _recentTimelineTextTime[text] = mediaTime;
        return false;
    }

    private bool TrySpawn(
        RawDanmaku dm,
        double spawnTime,
        float viewportWidth,
        float viewportHeight,
        bool isLive,
        bool isSelf,
        DanmakuEmoteInfo? sticker = null,
        IReadOnlyDictionary<string, DanmakuEmoteInfo>? inlineEmotes = null)
    {
        if (!isSelf && _active.Count >= MaxActiveItems) return false;

        var topLaneFreeAt = isLive ? _liveTopLaneFreeAt : _topLaneFreeAt;
        var bottomLaneFreeAt = isLive ? _liveBottomLaneFreeAt : _bottomLaneFreeAt;
        var scrollLaneFreeAt = isLive ? _liveScrollLaneFreeAt : _scrollLaneFreeAt;
        var scrollLaneTailSpeed = isLive ? _liveScrollLaneTailSpeed : _scrollLaneTailSpeed;
        var scrollLaneTailSpawn = isLive ? _liveScrollLaneTailSpawn : _scrollLaneTailSpawn;
        var scrollLaneTailWidth = isLive ? _liveScrollLaneTailWidth : _scrollLaneTailWidth;

        var fontSize = Math.Clamp(BaseFontSize, 14f, MathF.Min(44f, MathF.Max(16f, viewportHeight / 14f)));
        var lineHeight = fontSize * 1.34f;
        var usableHeight = Math.Max(lineHeight * 3f, viewportHeight * Math.Clamp(AreaFraction, 0.25f, 1f) - 16f);
        var maxLanes = Math.Clamp((int)(usableHeight / lineHeight), 1, dm.Mode is 4 or 5 ? topLaneFreeAt.Length : scrollLaneFreeAt.Length);
        var estWidth = EstimateWidth(dm.Text, fontSize, sticker, inlineEmotes);

        if (dm.Mode == 5) // 顶部固定
        {
            var dur = DanmakuMotion.FixedSeconds(SpeedLevel);
            for (var lane = 0; lane < maxLanes; lane++)
            {
                if (isSelf || spawnTime >= topLaneFreeAt[lane])
                {
                    topLaneFreeAt[lane] = spawnTime + dur;
                    _active.Add(new ActiveDanmakuItem
                    {
                        Text = dm.Text,
                        ColorRgb = dm.Color,
                        Mode = 5,
                        SpawnMediaTime = spawnTime,
                        DurationSeconds = dur,
                        FontSize = fontSize,
                        MeasuredWidth = estWidth,
                        Lane = lane,
                        Y = 12f + lane * lineHeight,
                        CurrentX = MathF.Max(8f, (viewportWidth - estWidth) * 0.5f),
                        CurrentOpacity = Opacity,
                        IsLive = isLive,
                        IsSelf = isSelf,
                        Sticker = sticker,
                        InlineEmotes = inlineEmotes
                    });
                    return true;
                }
            }
            if (isLive && maxLanes > 0)
            {
                var lane = _active.Count % maxLanes;
                topLaneFreeAt[lane] = spawnTime + dur;
                _active.Add(new ActiveDanmakuItem
                {
                    Text = dm.Text,
                    ColorRgb = dm.Color,
                    Mode = 5,
                    SpawnMediaTime = spawnTime,
                    DurationSeconds = dur,
                    FontSize = fontSize,
                    MeasuredWidth = estWidth,
                    Lane = lane,
                    Y = 12f + lane * lineHeight,
                    CurrentX = MathF.Max(8f, (viewportWidth - estWidth) * 0.5f),
                    CurrentOpacity = Opacity,
                    IsLive = true,
                    IsSelf = isSelf,
                    Sticker = sticker,
                    InlineEmotes = inlineEmotes
                });
                return true;
            }
            return false;
        }

        if (dm.Mode == 4) // 底部固定
        {
            var dur = DanmakuMotion.FixedSeconds(SpeedLevel);
            for (var lane = 0; lane < maxLanes; lane++)
            {
                if (isSelf || spawnTime >= bottomLaneFreeAt[lane])
                {
                    bottomLaneFreeAt[lane] = spawnTime + dur;
                    _active.Add(new ActiveDanmakuItem
                    {
                        Text = dm.Text,
                        ColorRgb = dm.Color,
                        Mode = 4,
                        SpawnMediaTime = spawnTime,
                        DurationSeconds = dur,
                        FontSize = fontSize,
                        MeasuredWidth = estWidth,
                        Lane = lane,
                        Y = Math.Max(12f, viewportHeight - 64f - (lane + 1) * lineHeight),
                        CurrentX = MathF.Max(8f, (viewportWidth - estWidth) * 0.5f),
                        CurrentOpacity = Opacity,
                        IsLive = isLive,
                        IsSelf = isSelf,
                        Sticker = sticker,
                        InlineEmotes = inlineEmotes
                    });
                    return true;
                }
            }
            if (isLive && maxLanes > 0)
            {
                var lane = _active.Count % maxLanes;
                bottomLaneFreeAt[lane] = spawnTime + dur;
                _active.Add(new ActiveDanmakuItem
                {
                    Text = dm.Text,
                    ColorRgb = dm.Color,
                    Mode = 4,
                    SpawnMediaTime = spawnTime,
                    DurationSeconds = dur,
                    FontSize = fontSize,
                    MeasuredWidth = estWidth,
                    Lane = lane,
                    Y = Math.Max(12f, viewportHeight - 64f - (lane + 1) * lineHeight),
                    CurrentX = MathF.Max(8f, (viewportWidth - estWidth) * 0.5f),
                    CurrentOpacity = Opacity,
                    IsLive = true,
                    IsSelf = isSelf,
                    Sticker = sticker,
                    InlineEmotes = inlineEmotes
                });
                return true;
            }
            return false;
        }

        // 滚动弹幕：防追尾泳道分配
        var duration = DanmakuMotion.ScrollSeconds(SpeedLevel);
        var speed = (viewportWidth + estWidth) / Math.Max(0.5, duration);
        const float gapPx = 28f;

        for (var lane = 0; lane < maxLanes; lane++)
        {
            var prevSpeed = scrollLaneTailSpeed[lane];
            if (!isSelf && prevSpeed > 0)
            {
                var elapsedPrev = spawnTime - scrollLaneTailSpawn[lane];
                if (elapsedPrev >= -0.05 && elapsedPrev < 30.0)
                {
                    var prevRightEdge = viewportWidth - elapsedPrev * prevSpeed + scrollLaneTailWidth[lane];
                    if (prevRightEdge + gapPx > viewportWidth) continue;
                    if (speed > prevSpeed)
                    {
                        var prevRemainingTime = prevRightEdge / prevSpeed;
                        var catchUpTime = (viewportWidth - prevRightEdge - gapPx) / (speed - prevSpeed);
                        if (catchUpTime < prevRemainingTime) continue;
                    }
                }
            }

            scrollLaneFreeAt[lane] = spawnTime + (estWidth + gapPx) / speed;
            scrollLaneTailSpeed[lane] = speed;
            scrollLaneTailSpawn[lane] = spawnTime;
            scrollLaneTailWidth[lane] = estWidth;

            _active.Add(new ActiveDanmakuItem
            {
                Text = dm.Text,
                ColorRgb = dm.Color,
                Mode = 1,
                SpawnMediaTime = spawnTime,
                DurationSeconds = duration,
                FontSize = fontSize,
                MeasuredWidth = estWidth,
                Lane = lane,
                Y = 12f + lane * lineHeight,
                CurrentX = viewportWidth,
                CurrentOpacity = Opacity,
                IsLive = isLive,
                IsSelf = isSelf,
                Sticker = sticker,
                InlineEmotes = inlineEmotes
            });
            return true;
        }

        // 实时弹幕高密度爆发或满轨时，允许随机降级复用泳道以确保可见（与原版密集弹幕体验一致）
        if (isLive && maxLanes > 0 && _active.Count < MaxActiveItems)
        {
            var fallbackLane = _active.Count % maxLanes;
            _active.Add(new ActiveDanmakuItem
            {
                Text = dm.Text,
                ColorRgb = dm.Color,
                Mode = 1,
                SpawnMediaTime = spawnTime,
                DurationSeconds = duration,
                FontSize = fontSize,
                MeasuredWidth = estWidth,
                Lane = fallbackLane,
                Y = 12f + fallbackLane * lineHeight,
                CurrentX = viewportWidth,
                CurrentOpacity = Opacity,
                IsLive = true,
                IsSelf = isSelf,
                Sticker = sticker,
                InlineEmotes = inlineEmotes
            });
            return true;
        }

        return false;
    }

    private int LowerBound(double time)
    {
        var lo = 0;
        var hi = _timeline.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_timeline[mid].Time < time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public static float EstimateWidth(string text, float fontSize)
        => EstimateWidth(text, fontSize, sticker: null, inlineEmotes: null);

    public static (float Width, float Height) ComputeStickerDisplaySize(DanmakuEmoteInfo sticker, float fontSize, float actualPixelW = 0f, float actualPixelH = 0f)
    {
        var targetH = Math.Clamp(MathF.Round(fontSize * 1.95f), 28f, 96f);
        var srcW = actualPixelW > 0f ? actualPixelW : sticker.Width;
        var srcH = actualPixelH > 0f ? actualPixelH : sticker.Height;
        var aspect = (srcW > 1f && srcH > 1f) ? Math.Clamp(srcW / srcH, 0.55f, 3.6f) : 1.0f;
        var targetW = Math.Clamp(MathF.Round(targetH * aspect), 28f, MathF.Max(targetH, fontSize * 6.5f));
        return (targetW, targetH);
    }

    public static List<DanmakuSegment> SplitEmoteSegments(string text, IReadOnlyDictionary<string, DanmakuEmoteInfo>? emotes)
    {
        var result = new List<DanmakuSegment>();
        if (string.IsNullOrEmpty(text)) return result;
        if (emotes == null || emotes.Count == 0 || !text.Contains('['))
        {
            result.Add(new DanmakuSegment(text, null, null));
            return result;
        }

        var plainStart = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '[')
            {
                var end = text.IndexOf(']', i + 1);
                if (end > i && end - i <= 40)
                {
                    var token = text.Substring(i, end - i + 1);
                    if (emotes.TryGetValue(token, out var emo) && !string.IsNullOrWhiteSpace(emo.Url))
                    {
                        if (i > plainStart)
                            result.Add(new DanmakuSegment(text.Substring(plainStart, i - plainStart), null, null));
                        result.Add(new DanmakuSegment(null, token, emo));
                        i = end + 1;
                        plainStart = i;
                        continue;
                    }
                }
            }
            i++;
        }
        if (plainStart < text.Length)
            result.Add(new DanmakuSegment(text.Substring(plainStart), null, null));
        return result;
    }

    public static float EstimateWidth(
        string text,
        float fontSize,
        DanmakuEmoteInfo? sticker,
        IReadOnlyDictionary<string, DanmakuEmoteInfo>? inlineEmotes)
    {
        if (sticker != null && !string.IsNullOrWhiteSpace(sticker.Url))
        {
            var (sw, _) = ComputeStickerDisplaySize(sticker, fontSize);
            return sw + 12f;
        }

        if (inlineEmotes is { Count: > 0 } && !string.IsNullOrEmpty(text) && text.Contains('['))
        {
            float w = 0f;
            var segs = SplitEmoteSegments(text, inlineEmotes);
            foreach (var seg in segs)
            {
                if (seg.IsEmote)
                {
                    var side = fontSize * 1.38f;
                    w += side + 4f;
                }
                else if (!string.IsNullOrEmpty(seg.Text))
                {
                    float u = 0f;
                    foreach (var ch in seg.Text)
                        u += ch <= 0x7F ? 0.58f : 1.04f;
                    w += u * fontSize;
                }
            }
            return MathF.Max(fontSize, w + 12f);
        }

        float units = 0;
        if (!string.IsNullOrEmpty(text))
        {
            foreach (var ch in text)
                units += ch <= 0x7F ? 0.58f : 1.04f;
        }
        return MathF.Max(fontSize, units * fontSize + 12f);
    }
}
