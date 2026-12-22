using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.Utils;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 1:1 复刻原版 WPF MessagesPage + ContactListRow + MessagesViewModel.Notifications：
/// - 顶层 68+44=112px 标题与四频道下划线标签栏（私信 / 回复与@ / 收到的喜欢 / 新增粉丝）
/// - 正确调用 GetMsgSessionsAsync(sessionType: 1, size: 50)，彻底消除"非法参数"
/// - 回复与@ 并发拉取 reply + at 并按时间倒序合并，独立游标分页加载更多
/// - 私信左栏平铺透明 ContactListRow 风格、右栏支持滚顶自动加载更早记录、图片预览、富媒体卡片（封面/打开/Actions）
/// - 全四频道触屏 + 精密触控板双页并排跟手横滑 + 顶部下拉刷新 + Ctrl+R
/// </summary>
public sealed partial class MessagesPage : Page
{
    private sealed class ChannelState
    {
        public readonly List<MessageNotification> Items = new();
        public readonly HashSet<string> SeenIds = new();
        public readonly Dictionary<string, (long id, long time, bool more)> Cursors = new();
        public int FansPage = 1;
        public bool HasMore;
        public bool Loaded;
        public bool Loading;
    }

    private readonly List<MsgSession> _sessions = new();
    private readonly Dictionary<long, Border> _sessionRows = new();
    private readonly Dictionary<long, TextBlock> _sessionTitleBlocks = new();
    private readonly Dictionary<long, Border> _sessionUnreadDots = new();
    private readonly List<MsgItem> _threadMessages = new();
    private readonly ChannelState[] _channelStates = [new(), new(), new(), new()];

    private MsgSession? _activeSession;
    private bool _sessionsLoaded;
    private bool _hasMoreOlder;
    private bool _loadingOlder;
    private bool _sending;
    private int _activeTab;
    private bool _isNarrow;
    private bool _syncingTabs;
    private bool _loaded;
    private bool _auditPreviewActive;
    private string _accountKey = "";

    private WinUiHorizontalSwipe? _swipe;
    private WinUiModuleGestures? _gestures;

    public WinUiHorizontalSwipe? SwipeHostController => _swipe;

    public MessagesPage()
    {
        InitializeComponent();
        _syncingTabs = true;
        TabPrivate.IsChecked = true;
        _syncingTabs = false;

        CoreMessageUnreadService.Instance.Changed += OnUnreadChanged;
        CoreSvc.Session.AccountChanged += OnAccountChanged;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            EnsureAccountFresh();
            UpdateTabTitles();
            if (Visibility == Visibility.Visible)
                _ = EnsureChannelLoadedAsync(_activeTab, force: true);
        });
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_loaded)
        {
            _loaded = true;
            _swipe = WinUiHorizontalSwipe.Install(
                SwipeHost,
                new UIElement[] { PrivatePane, ReplyPane, LikePane, FansPane },
                () => _activeTab,
                SelectTab,
                TabBarHost,
                OnTabSwipeProgress);

            _gestures = WinUiModuleGestures.Install(
                this,
                ContentHost,
                ActiveScrollViewer,
                () => RefreshCurrentChannelAsync(force: true));
        }

        EnsureAccountFresh();
        UpdateTabTitles();
        MoveTabIndicator(animate: false);
        _ = EnsureChannelLoadedAsync(_activeTab, force: false);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _swipe?.CancelImmediate();
    }

    private int _sessionsGeneration;
    private bool _sessionsLoading;
    private readonly int[] _lastUnread = new int[4];

    private static int Unread(int tab)
    {
        var u = CoreMessageUnreadService.Instance;
        return tab switch { 0 => u.PrivateCount, 1 => u.ReplyCount, 2 => u.LikeCount, _ => 0 };
    }

    internal void ActivateInbox()
    {
        EnsureAccountFresh();
        UpdateTabTitles();
        int tab = _activeTab;
        if (Unread(tab) == 0)
            foreach (var n in new[] { 1, 2, 0 })
                if (Unread(n) > 0) { tab = n; break; }
        SelectTab(tab);
        if (!CoreMessageUnreadService.Instance.HasUnread)
            _ = CoreMessageUnreadService.Instance.RefreshAsync(true);
    }

    private void OnUnreadChanged() => CoreHost.PostToUi(() =>
    {
        bool incoming = Unread(_activeTab) > _lastUnread[_activeTab];
        UpdateTabTitles();
        if (incoming && IsLoaded && Visibility == Visibility.Visible)
            _ = EnsureChannelLoadedAsync(_activeTab, force: false);
    });

    private void OnChannelClick(object sender, RoutedEventArgs args)
    {
        if (Unread(_activeTab) > 0) _ = EnsureChannelLoadedAsync(_activeTab, force: false);
    }

    private void EnsureAccountFresh()
    {
        if (_auditPreviewActive && !CoreSvc.Session.HasLogin) return;
        var key = $"{CoreSvc.Session.Current.DedeUserID}:{CoreSvc.Session.HasLogin}";
        if (key == _accountKey) return;
        _accountKey = key;
        _sessionsLoaded = _sessionsLoading = false;
        ++_sessionsGeneration;
        for (int n = 0; n < _channelLoadGen.Length; n++) ++_channelLoadGen[n];
        _activeSession = null;
        _sessions.Clear();
        _sessionRows.Clear();
        _sessionTitleBlocks.Clear();
        _sessionUnreadDots.Clear();
        SessionStack.Children.Clear();
        _threadMessages.Clear();
        MessagesStack.Children.Clear();
        CurrentTalkerText.Text = "请选择左侧会话";
        ComposeBar.Visibility = Visibility.Collapsed;
        for (var i = 0; i < _channelStates.Length; i++)
            _channelStates[i] = new ChannelState();
        ReplyList.Children.Clear();
        LikeList.Children.Clear();
        FansList.Children.Clear();
    }

    private ScrollViewer? ActiveScrollViewer() => _activeTab switch
    {
        0 => _isNarrow && _activeSession == null ? SessionScroll : ThreadScroller,
        1 => ReplyScroll,
        2 => LikeScroll,
        _ => FansScroll
    };

    public bool TryGoBackNarrowThread()
    {
        if (_activeTab == 0 && _isNarrow && _activeSession != null)
        {
            OnBackToSessionsClick(this, new RoutedEventArgs());
            return true;
        }
        return false;
    }

    private void UpdateTabTitles()
    {
        void Badge(int tab, Border badge, TextBlock label, RadioButton button, string title)
        {
            int count = _lastUnread[tab] = Unread(tab);
            label.Text = count > 99 ? "99+" : count.ToString();
            badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, count > 0 ? $"{title}，{count} 条未读" : title);
        }
        Badge(0, PrivateBadge, PrivateBadgeCount, TabPrivate, "私信");
        Badge(1, ReplyBadge, ReplyBadgeCount, TabReply, "回复与@");
        Badge(2, LikeBadge, LikeBadgeCount, TabLike, "收到的喜欢");
        TabsRow.UpdateLayout();
        MoveTabIndicator(animate: false);
    }

    public void SelectTab(int idx)
    {
        _activeTab = Math.Clamp(idx, 0, 3);
        _syncingTabs = true;
        RadioButton[] tabs = [TabPrivate, TabReply, TabLike, TabFans];
        UIElement[] panes = [PrivatePane, ReplyPane, LikePane, FansPane];
        for (var i = 0; i < tabs.Length; i++)
            tabs[i].IsChecked = i == _activeTab;
        _syncingTabs = false;
        if (_swipe != null)
        {
            _swipe.SyncSelectedIndex(_activeTab);
        }
        else
        {
            for (var i = 0; i < panes.Length; i++)
            {
                panes[i].Visibility = i == _activeTab ? Visibility.Visible : Visibility.Collapsed;
                panes[i].Translation = Vector3.Zero;
            }
        }

        SetError(null);
        MoveTabIndicator(animate: true);
        _ = EnsureChannelLoadedAsync(_activeTab, force: false);
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingTabs) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var idx))
            SelectTab(idx);
    }

    private void OnTabSwipeProgress(int fromIndex, int toIndex, double progress)
    {
        RadioButton[] tabs = [TabPrivate, TabReply, TabLike, TabFans];
        if (fromIndex < 0 || fromIndex >= tabs.Length || toIndex < 0 || toIndex >= tabs.Length) return;
        WinUiTabIndicator.TrackSwipe(TabIndicator, tabs[fromIndex], tabs[toIndex], TabBarHost, progress);
    }

    private void MoveTabIndicator(bool animate)
    {
        RadioButton[] tabs = [TabPrivate, TabReply, TabLike, TabFans];
        var target = tabs[Math.Clamp(_activeTab, 0, tabs.Length - 1)];
        target.UpdateLayout();
        WinUiTabIndicator.MoveToTab(TabIndicator, target, TabBarHost, animate);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        _ = CoreMessageUnreadService.Instance.RefreshAsync(true);
        _ = RefreshCurrentChannelAsync(force: true);
    }

    private Task RefreshCurrentChannelAsync(bool force) => EnsureChannelLoadedAsync(_activeTab, force);

    private void SetError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ErrorText.Text = "";
        }
        else
        {
            ErrorText.Text = message;
            ErrorBanner.Visibility = Visibility.Visible;
        }
    }

    private async Task EnsureChannelLoadedAsync(int tabIndex, bool force)
    {
        if (_auditPreviewActive && !CoreSvc.Session.HasLogin) return;
        EnsureAccountFresh();
        if (!CoreSvc.Session.HasLogin)
        {
            NotLoggedInPanel.Visibility = Visibility.Visible;
            SwipeHost.Visibility = Visibility.Collapsed;
            SetError(null);
            return;
        }

        NotLoggedInPanel.Visibility = Visibility.Collapsed;
        SwipeHost.Visibility = Visibility.Visible;

        if (tabIndex == 0)
        {
            if (!_sessionsLoading && (!_sessionsLoaded || force || Unread(0) > 0))
                await LoadSessionsAsync();
        }
        else
        {
            var state = _channelStates[tabIndex];
            if (!state.Loading && (!state.Loaded || force || Unread(tabIndex) > 0))
                await LoadNotificationsAsync(tabIndex, loadMore: false);
        }
    }

    // ---- 私信会话与聊天流 ----

    private async Task LoadSessionsAsync()
    {
        SetError(null);
        var generation = ++_sessionsGeneration;
        _sessionsLoading = true;
        SessionLoading.IsActive = true;
        SessionLoading.Visibility = Visibility.Visible;
        SessionEmptyText.Visibility = Visibility.Collapsed;
        try
        {
            // 修复致命参数顺序 Bug：第一个参数是 sessionType=1，第二个参数才是 size=50！
            var (ok, err, list) = await CoreSvc.Api.GetMsgSessionsAsync(sessionType: 1, size: 50);
            if (generation != _sessionsGeneration) return;
            if (!ok || list == null)
            {
                SetError(err ?? "加载私信会话失败");
                return;
            }

            _sessionsLoaded = true;
            _sessions.Clear();
            _sessions.AddRange(list.OrderByDescending(s => s.Timestamp));
            RebuildSessionListUi();

            if (_sessions.Count == 0)
            {
                SessionEmptyText.Visibility = Visibility.Visible;
                return;
            }

            if (_activeSession != null)
            {
                var existing = _sessions.FirstOrDefault(s => s.TalkerId == _activeSession.TalkerId);
                if (existing != null)
                {
                    SelectSession(existing, reloadThread: existing.HasUnread && _activeTab == 0);
                    return;
                }
            }

            if (!_isNarrow && _sessions.Count > 0 && _activeTab == 0 && Visibility == Visibility.Visible)
                SelectSession(_sessions[0], reloadThread: true);
        }
        catch (Exception ex)
        {
            SetError("加载私信会话失败：" + ex.Message);
        }
        finally
        {
            if (generation == _sessionsGeneration)
            {
                _sessionsLoading = false;
                SessionLoading.IsActive = false;
                SessionLoading.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RebuildSessionListUi()
    {
        SessionStack.Children.Clear();
        _sessionRows.Clear();
        _sessionTitleBlocks.Clear();
        _sessionUnreadDots.Clear();

        var clearBrush = new SolidColorBrush(Colors.Transparent);
        foreach (var s in _sessions)
        {
            var session = s;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var unreadDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Application.Current.Resources["BiliUnreadDotBrush"] as Brush,
                Visibility = session.HasUnread ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetColumn(unreadDot, 0);
            grid.Children.Add(unreadDot);
            _sessionUnreadDots[session.TalkerId] = unreadDot;

            var avatarImg = new Image { Width = 36, Height = 36, Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(avatarImg, 128);
            WinUiImageCache.SetUrl(avatarImg, session.Face);
            var avatarHost = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush,
                Child = avatarImg
            };
            Grid.SetColumn(avatarHost, 1);
            grid.Children.Add(avatarHost);

            var textStack = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var titleTb = new TextBlock
            {
                Text = session.DisplayName,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
            };
            textStack.Children.Add(titleTb);
            _sessionTitleBlocks[session.TalkerId] = titleTb;

            if (!string.IsNullOrWhiteSpace(session.Preview))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = session.Preview,
                    FontSize = 11,
                    Margin = new Thickness(0, 4, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
                });
            }
            Grid.SetColumn(textStack, 2);
            grid.Children.Add(textStack);

            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 4),
                Background = clearBrush,
                Child = grid
            };
            row.PointerEntered += (_, _) =>
            {
                if (_activeSession?.TalkerId != session.TalkerId)
                    row.Background = Application.Current.Resources["BiliNavItemHoverBrush"] as Brush;
            };
            row.PointerExited += (_, _) =>
            {
                if (_activeSession?.TalkerId != session.TalkerId)
                    row.Background = clearBrush;
            };
            row.Tapped += (_, _) => SelectSession(session, reloadThread: true);

            _sessionRows[session.TalkerId] = row;
            SessionStack.Children.Add(row);
        }

        UpdateSessionSelectionVisuals();
    }

    private void UpdateSessionSelectionVisuals()
    {
        var clearBrush = new SolidColorBrush(Colors.Transparent);
        var selectedBg = Application.Current.Resources["BiliAccentBorderFillBrush"] as Brush;
        var accentFg = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var primaryFg = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;

        foreach (var kv in _sessionRows)
        {
            var isSel = _activeSession != null && kv.Key == _activeSession.TalkerId;
            kv.Value.Background = isSel ? selectedBg : clearBrush;
            if (_sessionTitleBlocks.TryGetValue(kv.Key, out var tb))
                tb.Foreground = isSel ? accentFg : primaryFg;
        }
    }

    private void SelectSession(MsgSession session, bool reloadThread)
    {
        _activeSession = session;
        CurrentTalkerText.Text = session.DisplayName;
        ComposeBar.Visibility = !session.IsOfficial ? Visibility.Visible : Visibility.Collapsed;
        UpdateSessionSelectionVisuals();
        ApplyResponsiveSplit(showThread: true);

        if (reloadThread)
            _ = LoadThreadAsync(session);
    }

    private async Task LoadThreadAsync(MsgSession session)
    {
        _threadMessages.Clear();
        MessagesStack.Children.Clear();
        _hasMoreOlder = false;
        _loadingOlder = false;
        ThreadErrorText.Visibility = Visibility.Collapsed;
        ThreadLoadingRing.IsActive = true;
        ThreadLoadingRing.Visibility = Visibility.Visible;

        try
        {
            var (ok, err, items, hasMore) = await CoreSvc.Api.GetMsgHistoryAsync(session.TalkerId, size: 30);
            if (!ReferenceEquals(_activeSession, session)) return;

            if (!ok || items == null)
            {
                ThreadErrorText.Text = err ?? "无法加载聊天记录";
                ThreadErrorText.Visibility = Visibility.Visible;
                return;
            }

            _hasMoreOlder = hasMore;
            _threadMessages.AddRange(items);
            foreach (var m in items)
                MessagesStack.Children.Add(BuildMessageBubble(m));

            if (session.HasUnread && session.MaxSeqno > 0 && _activeTab == 0 && Visibility == Visibility.Visible
                && await CoreSvc.Api.MarkMsgReadAsync(session.TalkerId, session.MaxSeqno)
                && ReferenceEquals(_activeSession, session))
            {
                session.UnreadCount = 0;
                if (_sessionUnreadDots.TryGetValue(session.TalkerId, out var dot))
                    dot.Visibility = Visibility.Collapsed;
                _ = CoreMessageUnreadService.Instance.RefreshAsync(true);
            }

            ThreadScroller.UpdateLayout();
            ThreadScroller.ChangeView(null, ThreadScroller.ScrollableHeight, null, disableAnimation: true);
        }
        finally
        {
            if (_activeSession?.TalkerId == session.TalkerId)
            {
                ThreadLoadingRing.IsActive = false;
                ThreadLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnThreadScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_activeSession == null || !_hasMoreOlder || _loadingOlder || _threadMessages.Count == 0)
            return;
        if (ThreadScroller.VerticalOffset < 40)
            _ = LoadOlderMessagesAsync();
    }

    private async Task LoadOlderMessagesAsync()
    {
        var session = _activeSession;
        if (session == null || _loadingOlder || !_hasMoreOlder || _threadMessages.Count == 0) return;
        var firstSeq = _threadMessages[0].Seqno;
        if (firstSeq <= 0) { _hasMoreOlder = false; return; }

        _loadingOlder = true;
        OlderLoadingRing.IsActive = true;
        OlderLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var prevHeight = ThreadScroller.ScrollableHeight;
            var prevOffset = ThreadScroller.VerticalOffset;
            var (ok, _, items, hasMore) = await CoreSvc.Api.GetMsgHistoryAsync(session.TalkerId, size: 30, endSeqno: firstSeq);
            if (_activeSession?.TalkerId != session.TalkerId) return;
            _hasMoreOlder = ok && hasMore && items is { Count: > 0 };
            if (!ok || items == null || items.Count == 0) return;

            var existingSeqs = _threadMessages.Select(x => x.Seqno).ToHashSet();
            var toInsert = items.Where(x => x.Seqno == 0 || existingSeqs.Add(x.Seqno)).ToList();
            if (toInsert.Count == 0) { _hasMoreOlder = false; return; }

            for (var i = toInsert.Count - 1; i >= 0; i--)
            {
                _threadMessages.Insert(0, toInsert[i]);
                MessagesStack.Children.Insert(0, BuildMessageBubble(toInsert[i]));
            }

            ThreadScroller.UpdateLayout();
            var delta = ThreadScroller.ScrollableHeight - prevHeight;
            if (delta > 0)
                ThreadScroller.ChangeView(null, prevOffset + delta, null, disableAnimation: true);
        }
        finally
        {
            _loadingOlder = false;
            OlderLoadingRing.IsActive = false;
            OlderLoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private UIElement BuildMessageBubble(MsgItem m)
    {
        var wrap = new StackPanel();
        if (!string.IsNullOrWhiteSpace(m.TimeText))
        {
            wrap.Children.Add(new TextBlock
            {
                Text = m.TimeText,
                FontSize = 10,
                Margin = new Thickness(0, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
            });
        }

        var contentStack = new StackPanel { Spacing = 6 };
        if (m.IsImage)
        {
            var img = new Image { MaxWidth = 320, MaxHeight = 300, Stretch = Stretch.Uniform };
            WinUiImageCache.SetDecodeWidth(img, 480);
            WinUiImageCache.SetUrl(img, m.ImageUrl);
            img.Tapped += (_, _) => AppShell.OpenImagePreview(m.ImageUrl);
            contentStack.Children.Add(img);
        }
        else if (m.IsCard)
        {
            System.Func<bool>? suppressPress=null;
            var cardPanel = new StackPanel { MaxWidth = 460 };
            cardPanel.Children.Add(new TextBlock
            {
                Text = m.KindLabel,
                FontSize = 10,
                Margin = new Thickness(0, 0, 0, 8),
                Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush
            });

            if (m.HasCover)
            {
                var coverImg = new Image { Height = 200, Stretch = Stretch.UniformToFill };
                WinUiImageCache.SetDecodeWidth(coverImg, 640);
                WinUiImageCache.SetUrl(coverImg, m.CoverUrl);
                var coverBox = new Border
                {
                    Margin = new Thickness(0, 0, 0, 10),
                    CornerRadius = new CornerRadius(8),
                    Background = Application.Current.Resources["BiliInputBackgroundBrush"] as Brush,
                    Child = coverImg
                };
                coverBox.Tapped += (_, _) => { if (suppressPress?.Invoke()!=true) OpenMsgTarget(m); };
                cardPanel.Children.Add(coverBox);
            }

            if (!string.IsNullOrWhiteSpace(m.Title))
            {
                var titleTb = new TextBlock
                {
                    Text = m.Title,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                titleTb.Tapped += (_, _) => { if (suppressPress?.Invoke()!=true) OpenMsgTarget(m); };
                cardPanel.Children.Add(titleTb);
            }

            if (!string.IsNullOrWhiteSpace(m.Description))
            {
                cardPanel.Children.Add(new TextBlock
                {
                    Text = m.Description,
                    FontSize = 12,
                    Margin = new Thickness(0, 8, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
                });
            }

            if (m.CanOpen)
            {
                var openBtn = new Button
                {
                    Content = "打开",
                    Margin = new Thickness(0, 10, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    MinHeight = 36,
                    Padding = new Thickness(14, 5, 14, 5),
                    Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                };
                openBtn.Click += (_, _) => OpenMsgTarget(m);
                cardPanel.Children.Add(openBtn);
            }

            if (m.Actions.Count > 0)
            {
                var actionsWrap = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Margin = new Thickness(0, 8, 0, 0)
                };
                foreach (var act in m.Actions)
                {
                    var url = act.Url;
                    var label = act.Label;
                    var actBtn = new Button
                    {
                        Content = label,
                        MinHeight = 36,
                        Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                    };
                    actBtn.Click += (_, _) => OpenUrlSmart(url, label);
                    actionsWrap.Children.Add(actBtn);
                }
                cardPanel.Children.Add(actionsWrap);
            }

            if (!string.IsNullOrWhiteSpace(m.Bvid))
            {
                var msgVideo = new VideoItem
                {
                    Bvid = m.Bvid,
                    Title = m.Title ?? "",
                    Cover = m.CoverUrl ?? ""
                };
                suppressPress=VideoCardContextMenuHelper.Attach(
                    cardPanel,
                    () => msgVideo,
                    new VideoCardMenuOptions
                    {
                        PlayLabel = "播放视频",
                        OnPlay = _ => OpenMsgTarget(m)
                    });
            }

            contentStack.Children.Add(cardPanel);
        }
        else
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = m.Text,
                FontSize = 13,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        var bubble = new Border
        {
            MaxWidth = 760,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = Application.Current.Resources[m.IsMine ? "BiliAccentSoftFillBrush" : "BiliCardBackgroundBrush"] as Brush,
            BorderBrush = m.IsMine ? null : Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = m.IsMine ? new Thickness(0) : new Thickness(1),
            Child = contentStack
        };
        wrap.Children.Add(bubble);
        return wrap;
    }

    private static void OpenMsgTarget(MsgItem m)
    {
        if (!string.IsNullOrWhiteSpace(m.Bvid)) { AppShell.OpenBvid(m.Bvid, m.Title); return; }
        OpenUrlSmart(m.TargetUrl, m.Title);
    }

    private static void OpenUrlSmart(string? url, string? title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _ = BiliLinkRouter.TryOpenAsync(url, title, fallbackBrowser: true);
    }

    // ---- 通知频道：回复与@(reply+at 合并) / 收到的喜欢 / 新增粉丝 ----

    private readonly int[] _channelLoadGen = new int[4];

    private async Task LoadNotificationsAsync(int tabIndex, bool loadMore)
    {
        var state = _channelStates[tabIndex];
        if (state.Loading && loadMore) return;
        var myGen = ++_channelLoadGen[tabIndex];
        state.Loading = true;
        SetError(null);

        var (listPanel, loadingRing, emptyText, moreBtn) = GetNotificationControls(tabIndex);
        if (!loadMore)
        {
            state.FansPage = 1;
            state.Cursors.Clear();
            state.Items.Clear();
            state.SeenIds.Clear();
            listPanel.Children.Clear();
            moreBtn.Visibility = Visibility.Collapsed;
            emptyText.Visibility = Visibility.Collapsed;
            loadingRing.IsActive = true;
            loadingRing.Visibility = Visibility.Visible;
        }
        else
        {
            moreBtn.IsEnabled = false;
            moreBtn.Content = "加载中…";
        }

        try
        {
            List<MessageNotification> fetched;
            bool nextMore;
            string? err = null;

            if (tabIndex == 1)
            {
                // 1:1 复刻原版 MessagesViewModel.Notifications.cs:160-165 —— 并发拉取 reply + at 并按时间倒序合并！
                var results = await Task.WhenAll(
                    FetchNoticeAsync(state, "reply", loadMore),
                    FetchNoticeAsync(state, "at", loadMore));
                if (myGen != _channelLoadGen[tabIndex]) return;
                KeepNoticeCursor(state, "reply", results[0].items, results[0].more);
                KeepNoticeCursor(state, "at", results[1].items, results[1].more);
                nextMore = results[0].more || results[1].more;
                fetched = results[0].items.Concat(results[1].items)
                    .OrderByDescending(x => x.Timestamp)
                    .ToList();
                var errs = results.Where(x => !x.ok && !string.IsNullOrWhiteSpace(x.error)).Select(x => x.error!).ToArray();
                if (errs.Length > 0) err = string.Join("；", errs);
            }
            else
            {
                var kind = tabIndex == 3 ? "fans" : "like";
                var res = await FetchNoticeAsync(state, kind, loadMore);
                if (myGen != _channelLoadGen[tabIndex]) return;
                fetched = res.items;
                nextMore = res.more;
                KeepNoticeCursor(state, kind, fetched, nextMore);
                if (loadMore && res.ok && kind == "fans") state.FansPage++;
                if (!res.ok) err = res.error ?? "消息加载失败";
            }

            if (myGen != _channelLoadGen[tabIndex]) return;

            if (!string.IsNullOrWhiteSpace(err))
                SetError(err);

            var added = 0;
            foreach (var item in fetched)
            {
                if (!state.SeenIds.Add(item.Id)) continue;
                state.Items.Add(item);
                listPanel.Children.Add(BuildNotificationCard(item));
                added++;
            }

            state.Loaded = string.IsNullOrWhiteSpace(err);
            if (!loadMore && _activeTab == tabIndex)
                ActiveScrollViewer()?.ChangeView(null, 0, null, true);
            state.HasMore = nextMore && (!loadMore || added > 0);
            moreBtn.Visibility = state.HasMore ? Visibility.Visible : Visibility.Collapsed;
            emptyText.Visibility = state.Items.Count == 0 && string.IsNullOrWhiteSpace(err)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (!loadMore && state.Loaded && tabIndex is 1 or 2)
            {
                if (_activeTab == tabIndex && Visibility == Visibility.Visible)
                    CoreMessageUnreadService.Instance.AcknowledgeFeed(tabIndex);
                // Let the regular poll reconcile. An immediate stale count can trigger another read loop.
            }
        }
        catch (Exception ex)
        {
            if (myGen != _channelLoadGen[tabIndex]) return;
            state.Loaded = false;
            SetError("消息加载失败：" + ex.Message);
        }
        finally
        {
            if (myGen == _channelLoadGen[tabIndex])
            {
                state.Loading = false;
                loadingRing.IsActive = false;
                loadingRing.Visibility = Visibility.Collapsed;
                moreBtn.IsEnabled = true;
                moreBtn.Content = "加载更多";
            }
        }
    }

    private static Task<(bool ok, string? error, List<MessageNotification> items, bool more)> FetchNoticeAsync(
        ChannelState state, string kind, bool more)
    {
        var cursor = state.Cursors.GetValueOrDefault(kind);
        if (more && !cursor.more)
            return Task.FromResult((true, (string?)null, new List<MessageNotification>(), false));
        return CoreSvc.Api.GetMessageNotificationsAsync(
            kind,
            more ? state.FansPage + 1 : 1,
            more ? cursor.id : 0,
            more ? cursor.time : 0);
    }

    private static void KeepNoticeCursor(ChannelState state, string kind, List<MessageNotification> items, bool more)
    {
        var last = items.LastOrDefault();
        if (last == null) { state.Cursors[kind] = (0, 0, false); return; }
        long.TryParse(last.Id.Split(':').Last(), out var id);
        state.Cursors[kind] = (id, last.Timestamp, more);
    }

    private (StackPanel list, ProgressRing ring, TextBlock empty, Button more) GetNotificationControls(int tabIndex) => tabIndex switch
    {
        1 => (ReplyList, ReplyLoading, ReplyEmpty, ReplyMoreBtn),
        2 => (LikeList, LikeLoading, LikeEmpty, LikeMoreBtn),
        _ => (FansList, FansLoading, FansEmpty, FansMoreBtn)
    };

    private UIElement BuildNotificationCard(MessageNotification item)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatarImg = new Image { Width = 40, Height = 40, Stretch = Stretch.UniformToFill };
        WinUiImageCache.SetDecodeWidth(avatarImg, 128);
        WinUiImageCache.SetUrl(avatarImg, item.Face);
        var avatar = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
            Child = avatarImg
        };
        avatar.Tapped += (_, _) => { if (item.UserId > 0) AppShell.OpenUserSpace(item.UserId, item.UserName); };
        Grid.SetColumn(avatar, 0);
        grid.Children.Add(avatar);

        var info = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
        info.Children.Add(new TextBlock
        {
            Text = item.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        info.Children.Add(new TextBlock
        {
            Text = item.TimeText,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 8),
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
        });
        if (!string.IsNullOrWhiteSpace(item.Text))
        {
            info.Children.Add(new TextBlock
            {
                Text = item.Text,
                FontSize = 13.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (!string.IsNullOrWhiteSpace(item.TargetTitle))
        {
            info.Children.Add(new TextBlock
            {
                Text = item.TargetTitle,
                FontSize = 12.5,
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush
            });
        }
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        if (item.CanOpen)
        {
            var btn = new Button
            {
                Content = "查看",
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style,
                VerticalAlignment = VerticalAlignment.Center
            };
            btn.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(item.Url))
                    _ = App.MainWindow!.OpenNotificationAsync(item);
                else if (item.UserId > 0)
                    AppShell.OpenUserSpace(item.UserId, item.UserName);
            };
            Grid.SetColumn(btn, 2);
            grid.Children.Add(btn);
        }

        return new Border
        {
            Padding = new Thickness(18),
            CornerRadius = new CornerRadius(12),
            Background = Application.Current.Resources["BiliCardBackgroundBrush"] as Brush,
            BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private void OnLoadMoreReplyClick(object sender, RoutedEventArgs e) => _ = LoadNotificationsAsync(1, loadMore: true);
    private void OnLoadMoreLikeClick(object sender, RoutedEventArgs e) => _ = LoadNotificationsAsync(2, loadMore: true);
    private void OnLoadMoreFansClick(object sender, RoutedEventArgs e) => _ = LoadNotificationsAsync(3, loadMore: true);

    // ---- 发送私信 ----

    private void OnDraftKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift) return;
        e.Handled = true;
        _ = SendDraftAsync();
    }

    private void OnSendClick(object sender, RoutedEventArgs e) => _ = SendDraftAsync();

    private async Task SendDraftAsync()
    {
        var session = _activeSession;
        if (_sending || session == null) return;
        var txt = DraftBox.Text.Trim();
        if (string.IsNullOrEmpty(txt)) return;

        _sending = true;
        BtnSend.IsEnabled = false;
        try
        {
            var res = await CoreSvc.Api.SendMsgAsync(session.TalkerId, txt);
            if (res.ok)
            {
                session.Preview = txt;
                // 仅当用户仍停留在该会话时追加气泡并清空草稿，避免发送途中切会话/返回引发 NRE 或串会话
                if (ReferenceEquals(_activeSession, session))
                {
                    DraftBox.Text = "";
                    var item = new MsgItem { IsMine = true, Text = txt, TimeText = DateTime.Now.ToString("HH:mm") };
                    _threadMessages.Add(item);
                    MessagesStack.Children.Add(BuildMessageBubble(item));
                    ThreadScroller.UpdateLayout();
                    ThreadScroller.ChangeView(null, ThreadScroller.ScrollableHeight, null);
                }
            }
            else
            {
                AppShell.ShowToast($"发送失败：{res.err}");
            }
        }
        finally
        {
            _sending = false;
            BtnSend.IsEnabled = true;
        }
    }

    // ---- 窄屏响应与返回 ----

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _isNarrow = e.NewSize.Width < 740;
        ApplyResponsiveSplit(showThread: _activeSession != null);
        MoveTabIndicator(animate: false);
    }

    private void ApplyResponsiveSplit(bool showThread)
    {
        if (!_isNarrow)
        {
            SessionCol.Width = new GridLength(252);
            ThreadCol.Width = new GridLength(1, GridUnitType.Star);
            SessionScroll.Visibility = Visibility.Visible;
            ThreadPane.Visibility = Visibility.Visible;
            ThreadPane.Margin = new Thickness(12, 4, 24, 20);
            BtnBackSessions.Visibility = Visibility.Collapsed;
        }
        else if (showThread && _activeSession != null)
        {
            SessionCol.Width = new GridLength(0);
            ThreadCol.Width = new GridLength(1, GridUnitType.Star);
            SessionScroll.Visibility = Visibility.Collapsed;
            ThreadPane.Visibility = Visibility.Visible;
            ThreadPane.Margin = new Thickness(16, 4, 16, 16);
            BtnBackSessions.Visibility = Visibility.Visible;
        }
        else
        {
            SessionCol.Width = new GridLength(1, GridUnitType.Star);
            ThreadCol.Width = new GridLength(0);
            SessionScroll.Visibility = Visibility.Visible;
            ThreadPane.Visibility = Visibility.Collapsed;
            BtnBackSessions.Visibility = Visibility.Collapsed;
        }
    }

    private void OnBackToSessionsClick(object sender, RoutedEventArgs e)
    {
        _activeSession = null;
        UpdateSessionSelectionVisuals();
        ApplyResponsiveSplit(showThread: false);
    }

    private void OnLoginClick(object sender, RoutedEventArgs e) => AppShell.OpenLogin();

    /// <summary>供自动化视觉对照截帧展示真实排版（不替代真实登录接口数据）。</summary>
    public void LoadAuditPreview()
    {
        if (CoreSvc.Session.HasLogin && _sessions.Count > 0) return;
        _auditPreviewActive = true;
        NotLoggedInPanel.Visibility = Visibility.Collapsed;
        SwipeHost.Visibility = Visibility.Visible;
        SetError(null);

        _sessions.Clear();
        _sessions.Add(new MsgSession { TalkerId = 1, Name = "哔哩哔哩系统通知", Preview = "欢迎体验 BiliTouch v0.4.0 原生 WinUI 3", UnreadCount = 2, IsOfficial = true, Timestamp = 3 });
        _sessions.Add(new MsgSession { TalkerId = 2, Name = "中三", Preview = "新版本触控和网页布局已经调顺了！", UnreadCount = 1, Timestamp = 2 });
        _sessions.Add(new MsgSession { TalkerId = 3, Name = "影视飓风", Preview = "视频已推送：4K 120帧测试样片", Timestamp = 1 });
        RebuildSessionListUi();

        _activeSession = _sessions[1];
        CurrentTalkerText.Text = _activeSession.DisplayName;
        ComposeBar.Visibility = Visibility.Visible;
        UpdateSessionSelectionVisuals();
        MessagesStack.Children.Clear();
        MessagesStack.Children.Add(BuildMessageBubble(new MsgItem { IsMine = false, Text = "新版消息中心已改为顶层 112px 标题栏 + 平铺透明 ContactListRow 风格，并且彻底修复了 session_type 非法参数错误。", TimeText = "10:28" }));
        MessagesStack.Children.Add(BuildMessageBubble(new MsgItem { IsMine = true, Text = "收到！而且四频道都支持精密触控板与触屏跟手横滑了。", TimeText = "10:29" }));
        MessagesStack.Children.Add(BuildMessageBubble(new MsgItem { IsMine = false, Kind = MsgKind.Video, Title = "BiliTouch v0.4.0 GPU 渲染实机演示", Description = "1920×1080 d3d11va 零拷贝 + Win2D 单 SwapChain 弹幕 90FPS", Bvid = "BV1xx411c7mD", TimeText = "10:30" }));
    }
}
