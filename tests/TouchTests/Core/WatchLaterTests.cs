using System.Text.Json;
using BiliTouch.Models;
using BiliTouch.Services;

internal static class WatchLaterTests
{
    internal static void Run(Action<bool, string> check)
    {
        static Task<(int, string?, JsonElement?)> Page(string json) =>
            Task.FromResult<(int, string?, JsonElement?)>((0, null, JsonSerializer.Deserialize<JsonElement>(json)));

        var calls = new List<(int page, int size)>();
        var result = ApiClient.ReadWatchLaterAsync((page, size) =>
        {
            calls.Add((page, size));
            return Page(page switch
            {
                1 => """{"count":5,"list":[{"aid":9,"bvid":"BV0000000009"},{"aid":2,"bvid":"BV0000000002"}]}""",
                2 => """{"count":5,"list":[{"aid":2,"bvid":"BV0000000002"},{"state":-100,"bvid":"BV0000000003"}]}""",
                _ => """{"count":5,"list":[{"aid":4,"bvid":"BV0000000004"}]}"""
            });
        }).GetAwaiter().GetResult();
        check(result.ok && calls.SequenceEqual([(1, 0), (2, 2), (3, 2)]), "watch later: use actual first page size and fetch through last page");
        check(result.items?.Count == 4 && result.count == 5, "watch later: de-duplicate pages and retain server count");
        var videos = result.items!;
        videos.Add(new VideoItem { Aid = 4, Bvid = "BV0000000005" });
        videos.Add(new VideoItem { Bvid = "bad" });
        var queue = new WatchLaterQueue(videos);
        videos.Clear();
        check(queue.Items.Select(x => x.Aid).SequenceEqual([9L, 2L, 4L]), "watch later: stable snapshot, skip invalid and duplicate aids");
        check(queue.Adjacent(queue.Items[0].Bvid, 1)?.Aid == 2 && queue.Adjacent(queue.Items[2].Bvid, -1)?.Aid == 2,
            "watch later: adjacent videos follow display order");
        check(queue.Adjacent(queue.Items[2].Bvid, 1) == null && queue.Adjacent(queue.Items[0].Bvid, -1) == null
            && queue.Adjacent("missing", 1) == null, "watch later: stop at both ends and ignore unrelated videos");

        check(WatchLaterQueue.IsUnavailableError("稿件不可见 (62002)") && WatchLaterQueue.IsUnavailableError("已失效")
            && !WatchLaterQueue.IsUnavailableError("网络请求超时") && !WatchLaterQueue.IsUnavailableError("账号未登录 (-101)")
            && !WatchLaterQueue.IsUnavailableError("风控 (-352)"), "watch later: skip unavailable entries only");

        var empty = ApiClient.ReadWatchLaterAsync((_, _) => Page("""{"count":0,"list":null}""")).GetAwaiter().GetResult();
        check(empty.ok && empty.items?.Count == 0, "watch later: empty list");
        var bare = ApiClient.ReadWatchLaterAsync((_, _) => Page("""[{"bvid":"BV0000000001","title":"已失效视频"},{}]""")).GetAwaiter().GetResult();
        check(bare.ok && new WatchLaterQueue(bare.items!).Items.Count == 0, "watch later: bare array, no playable entry");
        var repeated = ApiClient.ReadWatchLaterAsync((_, _) => Page("""{"has_more":true,"list":[{"bvid":"BV0000000001"}]}""")).GetAwaiter().GetResult();
        check(!repeated.ok && repeated.items == null, "watch later: reject repeated pages");
        var error = ApiClient.ReadWatchLaterAsync((p, _) => p == 1
            ? Page("""{"has_more":1,"list":[{"bvid":"BV0000000001"}]}""")
            : Task.FromResult<(int, string?, JsonElement?)>((-101, "登录失效", null))).GetAwaiter().GetResult();
        check(!error.ok && error.err == "登录失效" && error.items == null, "watch later: no partial playback after request error");
    }
}
