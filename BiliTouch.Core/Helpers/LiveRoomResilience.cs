using System;
using BiliTouch.Playback;

namespace BiliTouch.Helpers;

/// <summary>
/// 直播间右侧弹幕列表的自动贴底滚动状态机。
/// 核心不变量：
///   - 默认始终跟随最新消息（FollowLatest = true）；
///   - 只有明确检测到用户主动向上翻看历史（滚轮向上、触屏/触控板向上滑动、拖拽滚动条、PageUp/Up/Home）时才暂停自动滚底；
///   - 绝不因新消息入列、表情/大贴纸异步加载撑高、列表头部裁剪、SC 置顶条展开或窗口缩放导致的 ExtentHeight 变化而误停自动滚动；
///   - 用户主动回到底部（gap <= BottomTolerance）或点击「回到最新」后立刻恢复贴底。
/// </summary>
public sealed class LiveChatAutoScrollController
{
    public const double BottomTolerance = 28.0;
    public const double SnapThreshold = 1.5;
    public const long UserScrollGraceMs = 750;
    private const long WheelUpRelatchBlockMs = 180;

    private bool _directManipActive;
    private bool _scrollbarInteracting;
    private bool _lastUserScrollWasUp;
    private long _lastUserScrollTick = -10000;
    private double _lastKnownOffset;

    public bool FollowLatest { get; private set; } = true;
    public int UnreadCount { get; private set; }
    public bool IsUserInteracting => _directManipActive || _scrollbarInteracting;

    /// <summary>鼠标滚轮 / 触控板双指滚轮事件：向上滚立即暂停跟随，向下滚记录意图。</summary>
    public bool OnUserWheel(int delta, double scrollableHeight, long nowTick)
    {
        if (delta == 0) return false;
        _lastUserScrollTick = nowTick;
        if (delta > 0 && scrollableHeight > 1.0)
        {
            _lastUserScrollWasUp = true;
            FollowLatest = false;
            return true;
        }
        if (delta < 0)
        {
            _lastUserScrollWasUp = false;
        }
        return false;
    }

    public void OnUserScrollUpKey(double scrollableHeight, long nowTick)
    {
        if (scrollableHeight <= 1.0) return;
        _lastUserScrollTick = nowTick;
        _lastUserScrollWasUp = true;
        FollowLatest = false;
    }

    public void OnDirectManipulationStarted(long nowTick)
    {
        _directManipActive = true;
        _lastUserScrollTick = nowTick;
    }

    public void OnDirectManipulationCompleted(long nowTick)
    {
        _directManipActive = false;
        _lastUserScrollTick = nowTick;
    }

    public void OnScrollbarPointerState(bool interacting, long nowTick)
    {
        _scrollbarInteracting = interacting;
        _lastUserScrollTick = nowTick;
    }

    /// <summary>
    /// 响应 ScrollViewer.ViewChanged。
    /// 返回 true 表示当前仍处于跟随模式但尚未贴底，调用方应调度一次贴底滚动。
    /// </summary>
    public bool OnViewChanged(double verticalOffset, double scrollableHeight, long nowTick)
    {
        var safeScrollable = Math.Max(0, scrollableHeight);
        var safeOffset = Math.Max(0, verticalOffset);
        var gap = Math.Max(0, safeScrollable - safeOffset);
        var prevOffset = _lastKnownOffset;
        _lastKnownOffset = safeOffset;

        var sinceUser = nowTick - _lastUserScrollTick;
        var justWheeledUp = _lastUserScrollWasUp && sinceUser >= 0 && sinceUser <= WheelUpRelatchBlockMs;

        if (gap <= BottomTolerance)
        {
            // 若用户刚刚向上滚了半格且内容总高很短（例如 gap 恰好 16px），不要立刻误吸回底部
            if (justWheeledUp && gap > 2.0)
                return false;

            FollowLatest = true;
            UnreadCount = 0;
            _lastUserScrollWasUp = false;
            return false;
        }

        // gap > BottomTolerance
        var userRecent = _directManipActive || _scrollbarInteracting || (sinceUser >= 0 && sinceUser <= UserScrollGraceMs);
        if (userRecent)
        {
            var movedUp = safeOffset < prevOffset - 1.5;
            if (_scrollbarInteracting || _lastUserScrollWasUp || movedUp)
            {
                FollowLatest = false;
                return false;
            }
            // 用户正在向下滚动：若此前已暂停则维持暂停直到真正到底；若原本跟随则拉回底部
            return FollowLatest;
        }

        // 没有任何用户滚动输入：纯粹是新消息、表情异步加载撑高、窗口缩放或列表裁剪引起的 ViewChanged
        // 绝不把 FollowLatest 置为 false！
        return FollowLatest;
    }

    /// <summary>响应布局更新 / 容器尺寸变化，判断是否需要补滚贴底。</summary>
    public bool ShouldSnapOnLayout(double verticalOffset, double scrollableHeight, long nowTick)
    {
        if (!FollowLatest || _directManipActive || _scrollbarInteracting)
            return false;
        var sinceUser = nowTick - _lastUserScrollTick;
        if (_lastUserScrollWasUp && sinceUser >= 0 && sinceUser <= UserScrollGraceMs)
            return false;
        return scrollableHeight - verticalOffset > SnapThreshold;
    }

    public (bool shouldScroll, int unreadCount) OnMessageAppended()
    {
        if (FollowLatest)
            return (true, 0);
        UnreadCount++;
        return (false, UnreadCount);
    }

    public void ResumeFollowLatest()
    {
        FollowLatest = true;
        UnreadCount = 0;
        _lastUserScrollWasUp = false;
    }

    public void Reset()
    {
        FollowLatest = true;
        UnreadCount = 0;
        _directManipActive = false;
        _scrollbarInteracting = false;
        _lastUserScrollWasUp = false;
        _lastUserScrollTick = -10000;
        _lastKnownOffset = 0;
    }
}

public enum LiveWatchdogAction
{
    None = 0,
    RecoveredStable = 1,
    TriggerRecoveryBufferingTimeout = 2,
    TriggerRecoveryFrozenFrame = 3,
    TriggerRecoveryEnded = 4
}

/// <summary>
/// 直播流自动重连退避与卡顿看门狗：
/// 解决网络短暂波动导致 HTTP-FLV 断流（EOF / 缓冲挂死 / 画面停滞）后永久停播的问题。
/// </summary>
public sealed class LiveStreamWatchdog
{
    private static readonly int[] ReconnectDelaysMs = [1500, 2500, 4000, 6000, 9000, 12000];

    public const int BufferingStallSeconds = 12;
    public const int FrozenFrameStallSeconds = 12;
    public const int StablePlaybackResetSeconds = 10;

    public int AutoReconnectAttempts { get; private set; }
    public int MaxAutoReconnectAttempts => ReconnectDelaysMs.Length;
    public int BufferingSeconds { get; private set; }
    public int FrozenSeconds { get; private set; }
    public int StablePlayingSeconds { get; private set; }
    public long LastRenderedFrames { get; private set; }

    public void ResetAll()
    {
        AutoReconnectAttempts = 0;
        ResetCountersForNewStream();
    }

    public void ResetCountersForNewStream()
    {
        BufferingSeconds = 0;
        FrozenSeconds = 0;
        StablePlayingSeconds = 0;
        LastRenderedFrames = 0;
    }

    /// <summary>申请下一次刷新取流的自动重连延迟（毫秒）；达到上限返回 false，退回手动重试。</summary>
    public bool TryScheduleFreshReconnect(out int attempt, out int delayMs)
    {
        if (AutoReconnectAttempts >= ReconnectDelaysMs.Length)
        {
            attempt = AutoReconnectAttempts;
            delayMs = 0;
            return false;
        }
        delayMs = ReconnectDelaysMs[AutoReconnectAttempts];
        attempt = ++AutoReconnectAttempts;
        return true;
    }

    /// <summary>连续重连第 2 次及以上时先校验房间开播状态，防止主播真下播后空转重连。</summary>
    public static bool ShouldVerifyLiveStatusBeforeReconnect(int attempt) => attempt >= 2;

    /// <summary>每秒执行一次看门狗检测。</summary>
    public LiveWatchdogAction Tick(
        PlaybackState state,
        long renderedFrames,
        bool isUserPaused,
        bool isLiveOnline,
        bool reconnectPending)
    {
        if (isUserPaused || !isLiveOnline || reconnectPending)
        {
            BufferingSeconds = 0;
            FrozenSeconds = 0;
            return LiveWatchdogAction.None;
        }

        switch (state)
        {
            case PlaybackState.Playing:
                if (renderedFrames > LastRenderedFrames)
                {
                    LastRenderedFrames = renderedFrames;
                    FrozenSeconds = 0;
                    BufferingSeconds = 0;
                    StablePlayingSeconds++;
                    if (StablePlayingSeconds >= StablePlaybackResetSeconds && AutoReconnectAttempts > 0)
                    {
                        AutoReconnectAttempts = 0;
                        return LiveWatchdogAction.RecoveredStable;
                    }
                    return LiveWatchdogAction.None;
                }
                if (renderedFrames > 0)
                {
                    StablePlayingSeconds = 0;
                    FrozenSeconds++;
                    if (FrozenSeconds >= FrozenFrameStallSeconds)
                    {
                        FrozenSeconds = 0;
                        return LiveWatchdogAction.TriggerRecoveryFrozenFrame;
                    }
                    return LiveWatchdogAction.None;
                }
                // Playing 但尚未出首帧
                StablePlayingSeconds = 0;
                BufferingSeconds++;
                if (BufferingSeconds >= BufferingStallSeconds)
                {
                    BufferingSeconds = 0;
                    return LiveWatchdogAction.TriggerRecoveryBufferingTimeout;
                }
                return LiveWatchdogAction.None;

            case PlaybackState.Opening:
            case PlaybackState.Buffering:
                StablePlayingSeconds = 0;
                FrozenSeconds = 0;
                BufferingSeconds++;
                if (BufferingSeconds >= BufferingStallSeconds)
                {
                    BufferingSeconds = 0;
                    return LiveWatchdogAction.TriggerRecoveryBufferingTimeout;
                }
                return LiveWatchdogAction.None;

            case PlaybackState.Ended:
                StablePlayingSeconds = 0;
                FrozenSeconds = 0;
                BufferingSeconds = 0;
                return LiveWatchdogAction.TriggerRecoveryEnded;

            default:
                StablePlayingSeconds = 0;
                FrozenSeconds = 0;
                BufferingSeconds = 0;
                return LiveWatchdogAction.None;
        }
    }
}
