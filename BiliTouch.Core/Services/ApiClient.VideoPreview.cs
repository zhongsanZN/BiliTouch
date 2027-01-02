using System.Text.Json;

namespace BiliTouch.Services;

internal sealed record VideoPreview(int Columns, int Rows, string[] Sheets, int[] Seconds)
{
    public int PerSheet => Columns * Rows;

    public static VideoPreview? Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("img_x_len", out var x) || !x.TryGetInt32(out int cols) || cols is < 1 or > 32 ||
            !data.TryGetProperty("img_y_len", out var y) || !y.TryGetInt32(out int rows) || rows is < 1 or > 32 ||
            !data.TryGetProperty("image", out var images) || images.ValueKind != JsonValueKind.Array ||
            !data.TryGetProperty("index", out var index) || index.ValueKind != JsonValueKind.Array)
            return null;
        var urls = new List<string>();
        foreach (var image in images.EnumerateArray().Take(32))
        {
            if (image.ValueKind != JsonValueKind.String) break;
            var url = image.GetString()!;
            if (url.StartsWith("//")) url = "https:" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !uri.IdnHost.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)) break;
            urls.Add(new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri);
        }
        var times = new List<int>();
        foreach (var el in index.EnumerateArray().Take(cols * rows * urls.Count))
        {
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int second) || second < 0 ||
                times.Count > 0 && second < times[^1]) break;
            times.Add(second);
        }
        return times.Count < 2 ? null : new VideoPreview(cols, rows, urls.ToArray(), times.ToArray());
    }

    public int FrameAt(double fraction)
    {
        var seconds = (int)(Math.Clamp(fraction, 0, 1) * Seconds[^1]);
        var pos = Array.BinarySearch(Seconds, seconds);
        return pos >= 0 ? pos : Math.Max(0, ~pos - 1);
    }
}

public partial class ApiClient
{
    // 只缓存分镜元数据，图片走现有磁盘缓存。短暂离开后回来时复用同一请求。
    private readonly Dictionary<string, (long Until, Task<VideoPreview?> Task)> _previews = new();
    internal Task<VideoPreview?> GetVideoPreviewAsync(string bvid)
    {
        lock (_previews)
        {
            var now = Environment.TickCount64;
            if (_previews.TryGetValue(bvid, out var entry) && entry.Until > now) return entry.Task;
            if (_previews.Count >= 64) _previews.Remove(_previews.MinBy(p => p.Value.Until).Key);
            var task = FetchVideoPreviewAsync(bvid);
            _previews[bvid] = (now + 120_000, task);
            return task;
        }
    }

    private async Task<VideoPreview?> FetchVideoPreviewAsync(string bvid)
    {
        try
        {
            var (code, _, data) = await GetJsonAsync("https://api.bilibili.com/x/player/videoshot",
                new() { ["bvid"] = bvid, ["index"] = "1" }, referer: $"https://www.bilibili.com/video/{bvid}",
                fingerprint: false, allowRetry: false, riskRetries: 0, networkRetries: 0).ConfigureAwait(false);
            return code == 0 && data is { } json ? VideoPreview.Parse(json) : null;
        }
        catch (Exception) { return null; } // 不支持预览时保留封面
    }
}
