using System.Text.Json;
using BiliTouch.Helpers;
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

        // Use the same formatter and cursor as both production failure paths (detail and stream).
        foreach (var code in new[] { -404, -10403, 62002, 62004, 62012, 87007, 87008 })
            check(WatchLaterQueue.IsUnavailableError(ApiErrorFormatter.DescribeBiliCode(code))
                && WatchLaterQueue.IsUnavailableError(ApiErrorFormatter.DescribeBiliCode(code, "服务端说明")),
                $"watch later: skip explicit item restriction {code}");

        var transient = new[] {
            ApiErrorFormatter.DescribeBiliCode(-403),
            ApiErrorFormatter.DescribeBiliCode(-403, "登录状态已失效"),
            ApiErrorFormatter.DescribeBiliCode(-101), ApiErrorFormatter.DescribeBiliCode(-352),
            ApiErrorFormatter.DescribeBiliCode(-412), ApiErrorFormatter.DescribeHttpStatus(System.Net.HttpStatusCode.TooManyRequests),
            "登录状态已失效，请重新登录", "DASH 与 durl 均未返回可播放流（可能是大会员/充电专属/互动视频，或该清晰度无源）"
        };
        foreach (var temporary in transient)
            check(!WatchLaterQueue.IsUnavailableError(temporary) && queue.AfterUnavailable(queue.Items[0].Bvid, 1, temporary) == null,
                $"watch later: keep recoverable/ambiguous error for retry: {temporary}");

        var traversal = new WatchLaterQueue(Enumerable.Range(1, 4)
            .Select(i => new VideoItem { Aid = i, Bvid = $"BV{i:D10}" }));
        var (a, b, c, d) = (traversal.Items[0], traversal.Items[1], traversal.Items[2], traversal.Items[3]);
        var cursor = new WatchLaterCursor(traversal);
        const string gone = "稿件已下架";
        cursor.Enter(c.Bvid);
        cursor.Enter(b.Bvid);
        check(cursor.AfterUnavailable(gone) == a, "watch later: previous C -> unavailable B -> A, not back to C");
        check(cursor.AfterUnavailable(transient[0]) == null, "watch later: generic denial stops even during backward traversal");
        cursor.Enter(b.Bvid); // Retry the same item after a recoverable failure.
        check(cursor.AfterUnavailable(gone) == a, "watch later: retry preserves the navigation direction");
        cursor.Enter(d.Bvid);
        cursor.Enter(c.Bvid);
        var backwards = new List<long>();
        while (cursor.AfterUnavailable(gone) is { } prev && backwards.Count <= traversal.Items.Count)
        {
            backwards.Add(prev.Aid);
            cursor.Enter(prev.Bvid);
        }
        check(backwards.SequenceEqual([2L, 1L]) && cursor.AfterUnavailable(gone) == null,
            "watch later: consecutive failures keep moving backwards, stopping at the first item");
        cursor.Enter(b.Bvid);
        var forwards = new List<long>();
        while (cursor.AfterUnavailable(gone) is { } next && forwards.Count <= traversal.Items.Count)
        {
            forwards.Add(next.Aid);
            cursor.Enter(next.Bvid);
        }
        check(forwards.SequenceEqual([3L, 4L]) && cursor.AfterUnavailable(gone) == null,
            "watch later: next reverses previous intent and stops at the last item");
        cursor.Enter(b.Bvid); // A direct list click can span several positions, not just one.
        check(cursor.AfterUnavailable(gone) == a, "watch later: manually selecting an earlier item skips backwards");
        var fresh = new WatchLaterCursor(traversal);
        fresh.Enter(b.Bvid);
        check(fresh.AfterUnavailable(gone) == c && cursor.AfterUnavailable(gone) == a,
            "watch later: new player starts forward without sharing another player's direction");
        cursor.SetDirection(0, 1);
        check(cursor.AfterUnavailable(gone) == c, "watch later: next part resets backwards intent for stream errors");
        cursor.SetDirection(1, 0);
        check(cursor.AfterUnavailable(gone) == a, "watch later: previous part sets backwards intent for stream errors");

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
