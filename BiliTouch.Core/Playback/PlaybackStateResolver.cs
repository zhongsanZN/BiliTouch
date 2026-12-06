using System;

namespace BiliTouch.Playback;

/// <summary>
/// 纯函数播放状态机与缓冲指示判定（供 MpvSwapChainEngine / PlayerView / LiveRoomWindow 与单元测试共用）：
/// - 杜绝网络波动、DASH 音轨断流、HTTP 自动重连、慢网起播或 seek 期间因 paused-for-cache 未置位而误报 Idle，
///   导致居中无转圈提示且左下角图标错变成「播放三角」；
/// - 只要用户未主动暂停，Opening / Buffering 期间左下角播控按钮保持「暂停 (||)」语义，点击即暂停。
/// </summary>
public static class PlaybackStateResolver
{
    public static PlaybackState Compute(
        bool eofReached,
        bool fileLoaded,
        bool isLooping,
        bool awaitingFirstFramePauseGate,
        bool userRequestedPause,
        bool isOpening,
        bool isPaused,
        bool isBuffering,
        bool isSeeking,
        bool isIdle)
    {
        if (eofReached && fileLoaded && !isLooping)
            return PlaybackState.Ended;
        if (awaitingFirstFramePauseGate && !userRequestedPause)
            return PlaybackState.Opening;
        if (isPaused)
            return PlaybackState.Paused;
        if (isOpening && !fileLoaded)
            return PlaybackState.Opening;
        if (isBuffering || isSeeking)
            return PlaybackState.Buffering;
        if (isIdle)
            return fileLoaded ? PlaybackState.Buffering : PlaybackState.Idle;
        return PlaybackState.Playing;
    }

    /// <summary>左下角播放/暂停按钮是否应显示「暂停 (||)」图标（false 表示显示「播放三角 ▶」）。</summary>
    public static bool ShouldShowPauseIcon(PlaybackState state, bool isPausedByUser, bool autoReconnectPending = false)
    {
        if (state == PlaybackState.Playing)
            return true;
        if (isPausedByUser)
            return false;
        if (autoReconnectPending)
            return true;
        return state is PlaybackState.Opening or PlaybackState.Buffering;
    }

    /// <summary>格式化实时缓冲速率（字节/秒 -> 可读文本）。</summary>
    public static string FormatCacheSpeed(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "";
        if (bytesPerSec >= 1024L * 1024L)
            return $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";
        if (bytesPerSec >= 1024L)
            return $"{bytesPerSec / 1024.0:F0} KB/s";
        return $"{bytesPerSec} B/s";
    }

    /// <summary>拼装居中缓冲遮罩的主标题与副标题（百分比 + 网速/状态提示）。</summary>
    public static (string Primary, string Secondary) FormatBufferingLabels(
        PlaybackState state,
        int bufferingPercent,
        long cacheSpeedBytesPerSec,
        bool isSeeking,
        bool isLive = false,
        string? customPrimary = null)
    {
        if (!string.IsNullOrWhiteSpace(customPrimary))
        {
            var spdCustom = FormatCacheSpeed(cacheSpeedBytesPerSec);
            return (customPrimary, string.IsNullOrEmpty(spdCustom) ? "" : $"当前网速 {spdCustom}");
        }

        string primary;
        if (state == PlaybackState.Opening)
        {
            primary = isLive ? "正在连接直播间…" : "正在加载视频…";
        }
        else if (isSeeking && bufferingPercent is <= 0 or >= 100)
        {
            primary = "正在定位并缓冲…";
        }
        else if (bufferingPercent is > 0 and < 100)
        {
            primary = isLive ? $"正在缓冲直播 {bufferingPercent}%" : $"正在缓冲 {bufferingPercent}%";
        }
        else
        {
            primary = isLive ? "正在缓冲直播画面…" : "正在缓冲…";
        }

        var speed = FormatCacheSpeed(cacheSpeedBytesPerSec);
        var secondary = !string.IsNullOrEmpty(speed)
            ? $"当前网速 {speed}"
            : (state == PlaybackState.Buffering ? "网络波动，正在等待视频数据…" : "");

        return (primary, secondary);
    }
}
