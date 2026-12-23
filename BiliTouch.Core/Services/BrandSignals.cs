using BiliTouch.Models;

namespace BiliTouch.Services;

internal enum BrandSignal { Download, Network }

// 所有窗口共享一个自动反馈节奏。忽略忙碌和隐藏期间的事件，无队列、无补播。
internal sealed class BrandSignals
{
    private readonly Dictionary<BrandSignal, long> _last = new();
    private long? _latest;

    internal BrandClip? Request(BrandSignal signal, BrandMode mode, long now, bool available)
    {
        if (!available || mode is not (BrandMode.Natural or BrandMode.Lively)) return null;
        if (_latest is long last && now - last < 20000) return null;
        var (clip, seconds) = signal switch
        {
            BrandSignal.Download => (BrandClip.Smile, 90),
            BrandSignal.Network => (BrandClip.Sweat, 180),
            _ => throw new ArgumentOutOfRangeException(nameof(signal))
        };
        if (_last.TryGetValue(signal, out var previous) && now - previous < seconds * 1000L) return null;
        _last[signal] = now;
        _latest = now;
        return clip;
    }

    // API 已在边界处用 ApiErrorFormatter 转为可读文本。只识别最终网络错误，
    // 不把业务错误、空结果、风控限流、用户取消或内部重试当作断网。
    private static readonly string[] NetworkErrors =
    [
        "网络请求超时", "连接超时", "DNS 解析失败", "网络不可达", "网络连接被中断", "网络套接字异常",
        "网络请求失败", "连接被系统代理拒绝", "连接被服务器拒绝", "HTTPS/TLS", "HTTP 502", "HTTP 503",
        "HTTP 504", "HTTP 408", "timed out", "network is unreachable", "connection reset", "connection refused",
        "failed to resolve", "no such host", "无法解析此远程名称", "不知道这样的主机"
    ];

    internal static bool IsNetworkFailure(string? message) =>
        !string.IsNullOrWhiteSpace(message) && NetworkErrors.Any(x => message.Contains(x, StringComparison.OrdinalIgnoreCase));
}

internal sealed class MusicPlaybackCue
{
    private static readonly string[] Regions =
        ["音乐", "原创音乐", "翻唱", "演奏", "音乐现场", "音乐综合", "音乐分享官", "VOCALOID·UTAU", "电音", "MV"];
    private static readonly string[] Titles =
        ["【翻唱", "【原创音乐", "【原创曲", "【纯音乐", "【演奏", "【钢琴", "【音乐现场", "【MV】", "官方MV", "官方 MV", "Official Music Video", "Official MV", "【歌单", "【音乐会", "【演唱会"];
    private static readonly string[] Exclusions = ["教程", "教学", "解说", "测评", "盘点", "解析", "怎么做", "Reaction"];
    private long? _started;

    internal static bool IsMusic(VideoDetail? detail, string title)
    {
        // 优先用稿件自带的新分区，兼容旧分区及音乐子分区。明确的其他分区不靠标题翻案。
        if (detail != null)
        {
            if (detail.RegionIdV2 > 0) return detail.RegionIdV2 == 1003;
            if (detail.RegionNameV2.Length != 0) return Regions.Contains(detail.RegionNameV2, StringComparer.OrdinalIgnoreCase);
            if (detail.RegionId is 3 or 1003 || Regions.Contains(detail.RegionName, StringComparer.OrdinalIgnoreCase)) return true;
            if (detail.RegionId > 0 || detail.RegionName.Length != 0) return false;
        }
        return !string.IsNullOrWhiteSpace(title) &&
            Titles.Any(x => title.Contains(x, StringComparison.OrdinalIgnoreCase)) &&
            !Exclusions.Any(x => title.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    internal void Reset() => _started = null;
    // 域电平而非一次性边沿。资格消失即释放；新片/恢复重新累计实际播放时间。
    internal bool Sample(long now, bool audible, VideoDetail? detail, string title)
    {
        if (!audible || !IsMusic(detail, title)) { Reset(); return false; }
        _started ??= now;
        return now - _started.Value >= 3000;
    }
}
