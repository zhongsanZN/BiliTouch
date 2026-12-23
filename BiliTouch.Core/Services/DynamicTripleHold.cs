using BiliTouch.Models;

namespace BiliTouch.Services;

// 短按始终属于动态。圆框出现后，本次指针不能再触发动态点赞。
internal sealed class DynamicTripleHold
{
    internal const int RevealMs = 230, FillMs = 970;
    internal static VideoItem? Target(DynamicItem? item)
    {
        if (item is null || item.LikeForbidden || item.OriginalDeleted) return null;
        var video = item.IsForward ? item.Original?.Video : item.Video;
        return video is { IsLive: false } && !string.IsNullOrWhiteSpace(video.Bvid) ? video : null;
    }

    private long _start;
    internal bool Active { get; private set; }
    internal bool Consumed { get; private set; }
    internal void Begin(long now)
    {
        _start = now;
        Active = true;
        Consumed = false;
    }

    internal double Progress(long now) => Math.Clamp((now - _start - RevealMs) / (double)FillMs, 0, 1);

    internal bool Advance(long now)
    {
        if (!Active || now - _start < RevealMs) return false;
        Consumed = true;
        if (now - _start < RevealMs + FillMs) return false;
        Active = false;
        return true;
    }

    internal void Stop(long now, bool cancelled)
    {
        if (Active && (cancelled || now - _start >= RevealMs)) Consumed = true;
        Active = false;
    }
}
