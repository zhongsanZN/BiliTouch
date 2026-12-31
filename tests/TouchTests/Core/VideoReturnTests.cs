using BiliTouch.Models;

internal static class VideoReturnTests
{
    internal static void Run(Action<bool, string> check)
    {
        const long guest = 0, switched = 1;
        const string restriction = "已下架";
        var queue = new WatchLaterQueue(Enumerable.Range(1, 3).Select(i => new VideoItem
            { Aid = i, Bvid = $"BV{i:D10}", Title = $"V{i}" }));
        var (a, b, c) = (queue.Items[0], queue.Items[1], queue.Items[2]);
        var cursor = new WatchLaterCursor(queue);
        cursor.Enter(c.Bvid);
        cursor.Enter(b.Bvid);
        var recs = new[] { c, a };
        var previous = new VideoReturn(b.Bvid, b.Title, 12, 0, 73, cursor.Snapshot(), null,
            guest, recs, -217, 2, false);

        var history = new VideoReturnHistory();
        history.BeginSource(guest, 1, null);
        check(history.Remember(previous, guest, 1), "video return: remember source for correct account and generation");
        history.BeginSource(guest, 2, null);
        check(history.Peek(guest, 2) == previous && history.Pending(guest, 2) == null,
            "video return: recommendation navigation exposes source without creating pending restore");

        history.BeginSource(guest, 3, history.Peek(guest, 2));
        check(history.Pending(guest, 3) == previous && history.Count == 1,
            "video return: starting Back keeps the exact source on the stack");
        check(!history.CompleteReturn(guest, 3, true) && history.Pending(guest, 3) == previous,
            "video return: metadata failure or late frame before preparation cannot consume history");
        check(!history.Remember(previous with { Position = 0 }, guest, 3),
            "video return: unstarted return cannot replace original snapshot with broken page");

        history.BeginSource(guest, 4, history.Pending(guest, 3));
        check(history.Pending(guest, 4) is { Position: 73, Cid: 12, ListTop: -217, EndMode: 2, AutoPlayNext: false } &&
            ReferenceEquals(history.Pending(guest, 4)!.Recommendations, recs),
            "video return: stream/metadata retry uses original time, part, order, scroll and end mode");
        check(!history.MarkPrepared(previous, guest, 3) && !history.CompleteReturn(guest, 3, true),
            "video return: another generation's completion cannot affect this retry");
        check(history.MarkPrepared(previous, guest, 4) && !history.CompleteReturn(guest, 4, false) && history.Count == 1,
            "video return: opening a URL without a first frame is not successful playback");
        history.BeginSource(guest, 5, history.Pending(guest, 4)); // CDN failure followed by Retry
        check(!history.HasPreparedReturn && history.Pending(guest, 5) == previous,
            "video return: each retry needs new preparation, but preserves the original snapshot");
        check(history.MarkPrepared(previous, guest, 5) && history.CompleteReturn(guest, 5, true) &&
            history.Count == 0 && history.Pending(guest, 5) == null,
            "video return: after preparation and ready media consume exactly once");
        check(!history.CompleteReturn(guest, 5, true), "video return: repeated frame cannot pop another entry");

        // The history's queue has reference-stable entries but owns its cursor.
        cursor.Enter(c.Bvid);
        var restored = previous.QueueCursor!.Snapshot();
        restored.Enter(b.Bvid);
        check(restored.AfterUnavailable(restriction) == a && cursor.AfterUnavailable(restriction) == null,
            "video return: previous from C to B still skips unavailable B backwards to A");
        check(restored.AfterUnavailable("网络请求超时") == null,
            "video return: transient failure still stops for retry");
        restored.Enter(c.Bvid);
        check(previous.QueueCursor.AfterUnavailable(restriction) == a,
            "video return: live cursor changes do not mutate a stored snapshot");

        history.Remember(previous, guest, 5);
        history.BeginSource(guest, 6, previous);
        check(history.ConsumeUnavailable(guest, 6, restriction) && history.Count == 0,
            "video return: a definite queue skip may consume unstarted unavailable entry");

        // No queue successor (or no queue at all): a deleted video is not a dead end in the Back history.
        var older = previous with { Bvid = a.Bvid, Position = 25, QueueCursor = null };
        var unqueued = previous with { QueueCursor = null };
        history.Remember(older, guest, 6);
        history.Remember(unqueued, guest, 6);
        history.BeginSource(guest, 6, unqueued);
        string[] ambiguous = ["网络请求超时", "访问权限不足 (-403)", "登录状态失效 (-101)", "风控 (-352)", "请求过于频繁 (-412)", "DASH 与 durl 均未返回可播放流（可能是大会员/充电专属/互动视频，或该清晰度无源）"];
        check(ambiguous.All(error => !history.ConsumeUnavailable(guest, 6, error)) &&
            history.Pending(guest, 6) == unqueued && history.Count == 2,
            "video return: transient/ambiguous errors retain the same unqueued return and earlier history");
        check(history.ConsumeUnavailable(guest, 6, "稿件不可见 (62002)") &&
            history.Pending(guest, 6) == null && history.Peek(guest, 6) == older,
            "video return: definite unavailable item with no successor allows Back to the earlier source");
        history.BeginSource(guest, 6, older);
        history.MarkPrepared(older, guest, 6);
        history.CompleteReturn(guest, 6, true);

        history.Remember(previous, guest, 6);
        history.BeginSource(guest, 7, previous);
        history.AbandonReturn();
        check(history.Pending(guest, 7) == null && history.Peek(guest, 7) == previous,
            "video return: explicit new navigation/part selection abandons retry without corrupting earlier history");

        // Emulate account changing before the UI event arrives: old page cannot add or replay data.
        check(!history.Remember(previous with { AccountVersion = switched }, switched, 7) &&
            history.Peek(switched, 7) == null && !history.CompleteReturn(switched, 7, true),
            "video return: stale account cannot relabel old recommendations or restore them");
        history.BeginSource(switched, 8, previous);
        check(history.Count == 0 && history.Pending(switched, 8) == null && history.IsCurrent(switched, 8),
            "video return: new-account source clears old stack even if event hasn't run");
        check(history.Remember(previous with { AccountVersion = switched }, switched, 8),
            "video return: new account can create its own history");
        history.Clear();
        check(!history.IsCurrent(switched, 8) && history.Count == 0, "video return: reset invalidates all source callbacks");

        history.BeginSource(switched, 9, null);
        for (int i = 0; i < 40; i++) history.Remember(previous with { AccountVersion = switched, Position = i }, switched, 9);
        check(history.Count == 32 && history.Peek(switched, 9)?.Position == 39,
            "video return: capped history preserves most recent frames");
        for (int i = 39; i >= 8; i--)
        {
            var frame = history.Peek(switched, 9)!;
            if (frame.Position != i) throw new InvalidOperationException("history order");
            history.BeginSource(switched, 9, frame);
            history.MarkPrepared(frame, switched, 9);
            history.CompleteReturn(switched, 9, true);
        }
        check(history.Count == 0, "video return: strictly LIFO after bounded eviction");
    }
}
