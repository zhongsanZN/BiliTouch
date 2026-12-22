using System;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.ViewModels;

namespace BiliTouch.Services;

/// <summary>UI 无关的未读消息轮询服务（驱动侧栏红点与消息页分栏角标）。</summary>
public sealed class CoreMessageUnreadService : ObservableObject, IDisposable
{
    public static CoreMessageUnreadService Instance { get; } = new();

    private Timer? _timer;
    private int _generation;
    private int _polling;
    private int _pendingForceRefresh;
    private long _lastAttempt;
    private int _private, _reply, _at, _like;

    public int PrivateCount => _private;
    public int ReplyCount => (int)Math.Min(int.MaxValue, (long)_reply + _at);
    public int LikeCount => _like;
    public int Total => (int)Math.Min(int.MaxValue, (long)_private + _reply + _at + _like);
    public bool HasUnread => Total > 0;
    public string BadgeText => Total > 99 ? "99+" : Total.ToString();
    public string PrivateTitle => Title("私信", PrivateCount);
    public string ReplyTitle => Title("回复与@", ReplyCount);
    public string LikeTitle => Title("收到的喜欢", LikeCount);

    public event Action? Changed;

    private static string Title(string label, int count) =>
        count > 0 ? $"{label} ({(count > 99 ? "99+" : count.ToString())})" : label;

    public void Start()
    {
        if (_timer != null) return;
        CoreSvc.Session.AccountChanged += OnAccountChanged;
        _timer = new Timer(_ => _ = RefreshAsync(false), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(45));
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        CoreSvc.Session.AccountChanged -= OnAccountChanged;
        Interlocked.Increment(ref _generation);
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _generation);
        _lastAttempt = 0;
        CoreHost.PostToUi(() => Apply(new(0, 0, 0, 0)));
        _ = RefreshAsync(true);
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (!CoreSvc.Session.HasLogin)
        {
            var clearGen = Volatile.Read(ref _generation);
            CoreHost.PostToUi(() =>
            {
                if (clearGen == Volatile.Read(ref _generation))
                    Apply(new(0, 0, 0, 0));
            });
            return;
        }
        if (!force && Environment.TickCount64 - _lastAttempt < 15_000) return;
        if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0)
        {
            // 若强制刷新（例如刚切换账号）撞上旧轮询在飞，登记补跑，绝不直接丢弃
            if (force) Interlocked.Exchange(ref _pendingForceRefresh, 1);
            return;
        }

        try
        {
            while (true)
            {
                Interlocked.Exchange(ref _pendingForceRefresh, 0);
                if (!CoreSvc.Session.HasLogin) break;
                var gen = Volatile.Read(ref _generation);
                _lastAttempt = Environment.TickCount64;
                try
                {
                    var snap = await CoreSvc.Api.GetMessageUnreadAsync().ConfigureAwait(false);
                    if (gen == Volatile.Read(ref _generation) && CoreSvc.Session.HasLogin)
                    {
                        CoreHost.PostToUi(() =>
                        {
                            // UI 线程执行时二次核对代际号与登录态，防止旧账号未读数覆盖新账号角标
                            if (gen == Volatile.Read(ref _generation) && CoreSvc.Session.HasLogin)
                                Apply(snap);
                        });
                    }
                }
                catch { }

                if (Interlocked.Exchange(ref _pendingForceRefresh, 0) == 0)
                    break;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
            if (Interlocked.Exchange(ref _pendingForceRefresh, 0) != 0)
                _ = RefreshAsync(true);
        }
    }

    // Invalidate polls started before the successful first page. Private messages
    // are acknowledged by sequence only after opening the individual conversation.
    public void AcknowledgeFeed(int tab)
    {
        if (tab is not (1 or 2)) return;
        Interlocked.Increment(ref _generation);
        Apply(tab == 1 ? new(null, 0, 0, null) : new(null, null, null, 0));
    }

    internal void Apply(MessageUnreadSnapshot snap)
    {
        var before = (_private, _reply, _at, _like);
        _private = Math.Max(0, snap.Private ?? _private);
        _reply = Math.Max(0, snap.Reply ?? _reply);
        _at = Math.Max(0, snap.At ?? _at);
        _like = Math.Max(0, snap.Like ?? _like);
        if (before == (_private, _reply, _at, _like)) return;
        OnPropertyChanged(nameof(PrivateCount));
        OnPropertyChanged(nameof(ReplyCount));
        OnPropertyChanged(nameof(LikeCount));
        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(PrivateTitle));
        OnPropertyChanged(nameof(ReplyTitle));
        OnPropertyChanged(nameof(LikeTitle));
        Changed?.Invoke();
    }

    public void Dispose() => Stop();
}
