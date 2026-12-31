namespace BiliTouch.Models;

/// <summary>单个播放器的只读快照。保留云端顺序，切换稿件时不随列表刷新而改变。</summary>
public sealed class WatchLaterQueue
{
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);
    public IReadOnlyList<VideoItem> Items { get; }

    internal WatchLaterQueue(IEnumerable<VideoItem> source)
    {
        var items = new List<VideoItem>();
        var aids = new HashSet<long>();
        foreach (var video in source)
        {
            var bv = video.Bvid;
            if (video.IsUnavailable || bv.Length != 12 || !bv.StartsWith("BV", StringComparison.Ordinal)
                || !bv.All(char.IsAsciiLetterOrDigit) || _positions.ContainsKey(bv)
                || (video.Aid > 0 && !aids.Add(video.Aid))) continue;
            _positions.Add(bv, items.Count);
            items.Add(video);
        }
        Items = items.AsReadOnly();
    }

    // 网络、鉴权和限流错误应交给播放器重试，避免整张列表被误跳过。
    internal static bool IsUnavailableError(string? error)
    {
        var reason = error?.Trim();
        if (string.IsNullOrEmpty(reason)) return false;
        if (reason is "已失效" or "已失效视频" or "已下架" or "已删除" or "视频已失效" or "视频已下架" or "视频已删除"
            or "稿件已失效" or "稿件已下架" or "稿件已删除" or "付费受限" or "充电专属") return true;

        // ApiErrorFormatter 的业务码在句末。不要匹配登录已失效、通用 -403 或无流时的推测文案。
        return UnavailableCodeSuffixes.Any(suffix => reason.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static readonly string[] UnavailableCodeSuffixes =
        ["(-404)", "(-10403)", "(62002)", "(62004)", "(62012)", "(87007)", "(87008)",
         "(充电专属/付费受限 87007)", "(充电专属/付费受限 87008)"];

    internal VideoItem? AfterUnavailable(string bvid, int step, string? error) =>
        IsUnavailableError(error) ? Adjacent(bvid, step) : null;

    internal int IndexOf(string bvid) => _positions.GetValueOrDefault(bvid, -1);

    internal VideoItem? Adjacent(string bvid, int step)
    {
        var index = IndexOf(bvid);
        return index >= 0 && step is -1 or 1 && (uint)(index + step) < Items.Count ? Items[index + step] : null;
    }
}

/// <summary>每个播放器独立的队列游标。重试留在本项，跳过失效项时沿最近一次选片/选 P 的方向走。</summary>
internal sealed class WatchLaterCursor(WatchLaterQueue queue)
{
    internal WatchLaterQueue Queue { get; } = queue;
    private string _bvid = "";
    private int _step = 1;

    internal void Enter(string bvid)
    {
        SetDirection(Queue.IndexOf(_bvid), Queue.IndexOf(bvid));
        _bvid = bvid;
    }

    internal void SetDirection(int from, int to)
    {
        if (from >= 0 && to >= 0 && from != to) _step = to > from ? 1 : -1;
    }

    // Navigation history restores a new per-player cursor, not a mutable alias.
    internal WatchLaterCursor Snapshot() => new(Queue) { _bvid = _bvid, _step = _step };

    internal VideoItem? AfterUnavailable(string? error) => Queue.AfterUnavailable(_bvid, _step, error);
}
