using BiliTouch.Services;

namespace BiliTouch.Models;

// A snapshot contains local navigation state, never a playable stream URL or cloud resume data.
internal sealed record VideoReturn(string Bvid, string Title, long Cid, long EpId,
    double Position, WatchLaterCursor? QueueCursor, OfflineEntry? Offline, long AccountVersion,
    VideoItem[] Recommendations, double ListTop, int EndMode, bool AutoPlayNext);

// One history per player. A failed return leaves its snapshot on the stack for another attempt.
internal sealed class VideoReturnHistory
{
    private const int Limit = 32;
    private readonly List<VideoReturn> _items = new();
    private long? _account;
    private int _generation;
    private VideoReturn? _pending;
    private bool _prepared;

    internal int Count => _items.Count;
    internal bool HasPreparedReturn => _prepared;
    internal bool IsCurrent(long account, int generation) => _account == account && _generation == generation;

    internal void Clear()
    {
        _items.Clear();
        AbandonReturn();
        _account = null;
    }

    internal void BeginSource(long account, int generation, VideoReturn? restore)
    {
        if (_account != account) Clear();
        _account = account;
        _generation = generation;
        _prepared = false;
        _pending = restore != null && ReferenceEquals(restore, Peek(account, generation)) ? restore : null;
    }

    internal VideoReturn? Peek(long account, int generation) =>
        IsCurrent(account, generation) && _items.Count > 0 ? _items[^1] : null;

    internal VideoReturn? Pending(long account, int generation) =>
        IsCurrent(account, generation) ? _pending : null;

    internal bool Remember(VideoReturn item, long account, int generation)
    {
        if (!IsCurrent(account, generation) || item.AccountVersion != account || _pending != null) return false;
        if (_items.Count >= Limit) _items.RemoveAt(0);
        _items.Add(item);
        return true;
    }

    internal bool MarkPrepared(VideoReturn item, long account, int generation)
    {
        if (!ReferenceEquals(item, Pending(account, generation))) return false;
        _prepared = true;
        return true;
    }

    internal void AbandonReturn()
    {
        _pending = null;
        _prepared = false;
    }

    internal bool CompleteReturn(long account, int generation, bool mediaStarted) =>
        _prepared && mediaStarted && ConsumeReturn(account, generation);

    // An explicitly unavailable item must not trap the Back chain even when there is
    // no queue successor. Reuse the strict watch-later classifier; ambiguous errors remain retryable.
    internal bool ConsumeUnavailable(long account, int generation, string? error) =>
        WatchLaterQueue.IsUnavailableError(error) && ConsumeReturn(account, generation);

    private bool ConsumeReturn(long account, int generation)
    {
        if (Pending(account, generation) is not { } pending || !ReferenceEquals(pending, Peek(account, generation)))
            return false;
        _items.RemoveAt(_items.Count - 1);
        AbandonReturn();
        return true;
    }
}
