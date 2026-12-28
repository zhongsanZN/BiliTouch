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
    internal static bool IsUnavailableError(string? error) =>
        !string.IsNullOrWhiteSpace(error) && UnavailableReasons.Any(error.Contains);

    private static readonly string[] UnavailableReasons =
        ["(-404)", "(-403)", "(-10403)", "(62002)", "(62004)", "(62012)", "已失效", "已下架", "已删除", "付费受限", "充电专属"];

    internal int IndexOf(string bvid) => _positions.GetValueOrDefault(bvid, -1);

    internal VideoItem? Adjacent(string bvid, int step)
    {
        var index = IndexOf(bvid);
        return index >= 0 && (uint)(index + step) < Items.Count ? Items[index + step] : null;
    }
}
