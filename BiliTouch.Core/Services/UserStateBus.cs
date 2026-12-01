using System;
using System.Collections.Generic;
using System.Reflection;
using BiliTouch.Models;

namespace BiliTouch.Services;

/// <summary>
/// 全站用户状态联动总线：把点赞/收藏/稍后再看/关注/历史/动态变更统一在一个单一出口广播，
/// 消除播放器、直播间、首页卡片、关注页、我的页、UP 主空间之间的状态割裂。
///
/// 设计兼顾两点：
///   1. 体验强联动：任意入口完成操作，所有已缓存的页面与窗口即时感知或标脏刷新；
///   2. 架构弱耦合与零泄漏：订阅方只依赖轻量事件负载（不直接互相引用页面/窗口），
///      内部按弱引用自动回收已卸载/释放的订阅者，并统一派发到 UI 线程。
/// </summary>
public sealed class UserStateBus
{
    public static UserStateBus Instance { get; } = new();

    private readonly WeakChannel<FollowStateChange> _follow = new();
    private readonly WeakChannel<FavoriteStateChange> _favorite = new();
    private readonly WeakChannel<WatchLaterStateChange> _watchLater = new();
    private readonly WeakChannel<HistoryRecordChange> _history = new();
    private readonly WeakChannel<DynamicItem> _dynamicPublished = new();
    private readonly WeakChannel<DynamicMutationChange> _dynamicMutated = new();

    public void SubscribeFollow(object owner, Action<FollowStateChange> handler) => _follow.Subscribe(owner, handler);
    public void SubscribeFavorite(object owner, Action<FavoriteStateChange> handler) => _favorite.Subscribe(owner, handler);
    public void SubscribeWatchLater(object owner, Action<WatchLaterStateChange> handler) => _watchLater.Subscribe(owner, handler);
    public void SubscribeHistory(object owner, Action<HistoryRecordChange> handler) => _history.Subscribe(owner, handler);
    public void SubscribeDynamicPublished(object owner, Action<DynamicItem> handler) => _dynamicPublished.Subscribe(owner, handler);
    public void SubscribeDynamicMutated(object owner, Action<DynamicMutationChange> handler) => _dynamicMutated.Subscribe(owner, handler);

    public void SubscribeFollow<TOwner>(TOwner owner, Action<TOwner, FollowStateChange> handler) where TOwner : class => _follow.SubscribeTyped(owner, handler);
    public void SubscribeFavorite<TOwner>(TOwner owner, Action<TOwner, FavoriteStateChange> handler) where TOwner : class => _favorite.SubscribeTyped(owner, handler);
    public void SubscribeWatchLater<TOwner>(TOwner owner, Action<TOwner, WatchLaterStateChange> handler) where TOwner : class => _watchLater.SubscribeTyped(owner, handler);
    public void SubscribeHistory<TOwner>(TOwner owner, Action<TOwner, HistoryRecordChange> handler) where TOwner : class => _history.SubscribeTyped(owner, handler);
    public void SubscribeDynamicPublished<TOwner>(TOwner owner, Action<TOwner, DynamicItem> handler) where TOwner : class => _dynamicPublished.SubscribeTyped(owner, handler);
    public void SubscribeDynamicMutated<TOwner>(TOwner owner, Action<TOwner, DynamicMutationChange> handler) where TOwner : class => _dynamicMutated.SubscribeTyped(owner, handler);

    /// <summary>主动退订某对象在全部频道上的监听（用于页面/窗口关闭时立即清理）。</summary>
    public void Unsubscribe(object owner)
    {
        if (owner == null) return;
        _follow.Unsubscribe(owner);
        _favorite.Unsubscribe(owner);
        _watchLater.Unsubscribe(owner);
        _history.Unsubscribe(owner);
        _dynamicPublished.Unsubscribe(owner);
        _dynamicMutated.Unsubscribe(owner);
    }

    public void PublishFollow(long mid, bool followed)
    {
        if (mid <= 0) return;
        Dispatch(() => _follow.Publish(new FollowStateChange(mid, followed)));
    }

    public void PublishFavorite(long aid, string? bvid, bool favorited)
    {
        if (aid <= 0 && string.IsNullOrEmpty(bvid)) return;
        Dispatch(() => _favorite.Publish(new FavoriteStateChange(aid, bvid ?? "", favorited)));
    }

    public void PublishWatchLater(long aid, string? bvid, bool added)
    {
        if (aid <= 0 && string.IsNullOrEmpty(bvid)) return;
        Dispatch(() => _watchLater.Publish(new WatchLaterStateChange(aid, bvid ?? "", added)));
    }

    public void PublishHistoryRecorded(long aid, string? bvid = null, bool isLive = false)
    {
        if (aid <= 0 && string.IsNullOrEmpty(bvid)) return;
        Dispatch(() => _history.Publish(new HistoryRecordChange(aid, bvid ?? "", isLive)));
    }

    public void PublishDynamicCreated(DynamicItem item)
    {
        if (item == null) return;
        Dispatch(() => _dynamicPublished.Publish(item));
    }

    public void PublishDynamicMutated(string? dynamicId, bool? liked = null, int commentDelta = 0, int repostDelta = 0, DynamicItem? alreadyAppliedTo = null)
    {
        if (string.IsNullOrWhiteSpace(dynamicId)) return;
        Dispatch(() => _dynamicMutated.Publish(new DynamicMutationChange(dynamicId, liked, commentDelta, repostDelta, alreadyAppliedTo)));
    }

    private static void Dispatch(Action action) => CoreHost.PostToUi(action);

    private sealed class WeakChannel<T>
    {
        private readonly struct Entry
        {
            public readonly WeakReference Owner;
            public readonly MethodInfo? InstanceMethod;
            public readonly Action<object, T>? TypedHandler;
            public readonly Action<T>? StrongHandler;

            public Entry(object owner, MethodInfo? instanceMethod, Action<object, T>? typedHandler, Action<T>? strongHandler)
            {
                Owner = new WeakReference(owner);
                InstanceMethod = instanceMethod;
                TypedHandler = typedHandler;
                StrongHandler = strongHandler;
            }
        }

        private readonly object _gate = new();
        private readonly List<Entry> _subs = new();

        public void Subscribe(object owner, Action<T> handler)
        {
            if (owner == null || handler == null) return;
            // 若 handler 是绑定到 owner 的实例方法，拆分为 WeakReference + MethodInfo，彻底打破强引用环让关闭的页面/窗口可被 GC。
            Entry entry;
            if (handler.Target == null)
            {
                entry = new Entry(owner, null, null, handler);
            }
            else if (ReferenceEquals(handler.Target, owner))
            {
                entry = new Entry(owner, handler.Method, null, null);
            }
            else
            {
                entry = new Entry(owner, null, null, handler);
            }

            lock (_gate)
            {
                _subs.RemoveAll(s => !s.Owner.IsAlive);
                _subs.Add(entry);
            }
        }

        public void SubscribeTyped<TOwner>(TOwner owner, Action<TOwner, T> handler) where TOwner : class
        {
            if (owner == null || handler == null) return;
            Action<object, T> adapter = (o, payload) => handler((TOwner)o, payload);
            lock (_gate)
            {
                _subs.RemoveAll(s => !s.Owner.IsAlive);
                _subs.Add(new Entry(owner, null, adapter, null));
            }
        }

        public void Unsubscribe(object owner)
        {
            lock (_gate)
            {
                _subs.RemoveAll(s => !s.Owner.IsAlive || ReferenceEquals(s.Owner.Target, owner));
            }
        }

        public void Publish(T payload)
        {
            var targets = new List<(object Owner, Entry Entry)>();
            lock (_gate)
            {
                for (var i = _subs.Count - 1; i >= 0; i--)
                {
                    var target = _subs[i].Owner.Target;
                    if (target == null)
                    {
                        _subs.RemoveAt(i);
                        continue;
                    }
                    targets.Add((target, _subs[i]));
                }
            }
            for (var i = targets.Count - 1; i >= 0; i--)
            {
                var (owner, entry) = targets[i];
                try
                {
                    if (entry.TypedHandler != null)
                        entry.TypedHandler(owner, payload);
                    else if (entry.InstanceMethod != null)
                        entry.InstanceMethod.Invoke(owner, new object?[] { payload });
                    else
                        entry.StrongHandler?.Invoke(payload);
                }
                catch { /* 单个订阅者异常不影响其他页面同步 */ }
            }
        }
    }
}

public readonly record struct FollowStateChange(long Mid, bool Followed);
public readonly record struct FavoriteStateChange(long Aid, string Bvid, bool Favorited);
public readonly record struct WatchLaterStateChange(long Aid, string Bvid, bool Added);
public readonly record struct HistoryRecordChange(long Aid, string Bvid, bool IsLive);
public readonly record struct DynamicMutationChange(string DynamicId, bool? Liked, int CommentDelta, int RepostDelta, DynamicItem? AlreadyAppliedTo = null);
