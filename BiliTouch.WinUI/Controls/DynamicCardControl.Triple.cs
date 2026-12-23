using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class DynamicCardControl
{
    private readonly DynamicTripleHold _hold = new();
    private DispatcherTimer? _holdClock;
    private uint _holdPointer;
    private long _clockStart;
    private Point _pressPoint, _origin;
    private Popup? _triplePopup;
    private TripleRing? _ring;
    private SessionAccount _holdAccount;
    private string? _holdBvid;
    private bool _suppressClick;
    private static readonly HashSet<string> PendingTriples = new();

    private bool IsTripleSource(DependencyObject? source)
    {
        if (DynamicTripleHold.Target(Item) == null) return false;
        for (var node = source as UIElement; node != null && node != CardRoot; node = VisualTreeHelper.GetParent(node) as UIElement)
            if (node == LikeBtn) return true;
        return false;
    }

    private void AttachTripleHold()
    {
        LikeBtn.AddHandler(PointerPressedEvent, new PointerEventHandler(StartTriple), true);
        LikeBtn.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_hold.Active || e.Pointer.PointerId != _holdPointer) return;
            var pt = e.GetCurrentPoint(LikeBtn).Position;
            if (Math.Abs(pt.X - _pressPoint.X) > 12 || Math.Abs(pt.Y - _pressPoint.Y) > 12 ||
                pt.X < 0 || pt.Y < 0 || pt.X > LikeBtn.ActualWidth || pt.Y > LikeBtn.ActualHeight)
                CancelTriple();
        }), true);
        void End(object sender, PointerRoutedEventArgs e)
        {
            if (_hold.Active && e.Pointer.PointerId == _holdPointer)
                StopHold(e.Pointer.IsInContact);
        }
        LikeBtn.AddHandler(PointerReleasedEvent, new PointerEventHandler(End), true);
        LikeBtn.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(End), true);
        void Abort(object sender, PointerRoutedEventArgs e)
        {
            if (_hold.Active && e.Pointer.PointerId == _holdPointer) CancelTriple();
        }
        LikeBtn.AddHandler(PointerCanceledEvent, new PointerEventHandler(Abort), true);
        LikeBtn.AddHandler(PointerExitedEvent, new PointerEventHandler(Abort), true);
        LikeBtn.KeyDown += (_, _) => { CancelTriple(); _suppressClick = false; };
        Unloaded += (_, _) => CancelTriple();
    }

    private Point Anchor() => LikeBtn.TransformToVisual(null).TransformPoint(
        new Point(LikeBtn.ActualWidth / 2, 0));

    private void StartTriple(object sender, PointerRoutedEventArgs e)
    {
        if (_hold.Active) { CancelTriple(); return; }
        _suppressClick = false;
        var pt = e.GetCurrentPoint(LikeBtn);
        if (!pt.IsInContact || (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            || pt.Properties.IsBarrelButtonPressed || Item?.CanLike != true || DynamicTripleHold.Target(Item) is not { } video) return;
        CloseRing();
        _holdAccount = CoreSvc.Session.CaptureAccount();
        _holdBvid = video.Bvid;
        _holdPointer = e.Pointer.PointerId;
        _pressPoint = pt.Position;
        _origin = Anchor();
        _clockStart = Environment.TickCount64;
        _hold.Begin(_clockStart);
        if (_holdClock == null)
        {
            _holdClock = new DispatcherTimer();
            _holdClock.Tick += HoldTick;
        }
        _holdClock.Interval = TimeSpan.FromMilliseconds(DynamicTripleHold.RevealMs);
        _holdClock.Start();
    }

    private bool ConsumeTripleClick()
    {
        if (_hold.Active) StopHold(false);
        bool suppress = _suppressClick;
        _suppressClick = false;
        return suppress;
    }

    private void StopHold(bool cancelled)
    {
        _holdClock?.Stop();
        if (_hold.Active)
        {
            _hold.Stop(Environment.TickCount64, cancelled);
            _suppressClick = _hold.Consumed;
        }
        CloseRing();
    }

    private void CancelTriple() => StopHold(true);

    private void OnTripleLayoutUpdated(object? sender, object e)
    {
        if (LikeBtn.XamlRoot == null || !IsLoaded) { CancelTriple(); return; }
        if (_ring == null) return;
        var at = Anchor();
        if (Math.Abs(at.Y - _origin.Y) > 6 || Math.Abs(at.X - _origin.X) > 6) CancelTriple();
    }

    private void CloseRing()
    {
        LikeBtn.LayoutUpdated -= OnTripleLayoutUpdated;
        if (_triplePopup != null)
        {
            _triplePopup.IsOpen = false;
            _triplePopup.Child = null;
            _triplePopup = null;
        }
        _ring = null;
    }

    private void ShowRing()
    {
        var at = Anchor();
        var root = LikeBtn.XamlRoot ?? throw new InvalidOperationException("点赞按钮已离开窗口");
        const double w = TripleRing.RingWidth, h = TripleRing.RingHeight;
        var y = at.Y >= h + 12 ? at.Y - h - 10 : at.Y + LikeBtn.ActualHeight + 10;
        _ring = new TripleRing();
        _triplePopup = new Popup
        {
            XamlRoot = root, IsHitTestVisible = false, Child = _ring,
            HorizontalOffset = Math.Clamp(at.X - w / 2, 6, Math.Max(6, root.Size.Width - w - 6)),
            VerticalOffset = Math.Clamp(y, 6, Math.Max(6, root.Size.Height - h - 6))
        };
        _ring.Loaded += (_, _) => { if (_ring != null) SpringMotion.Confirm(_ring); };
        _triplePopup.IsOpen = true;
        LikeBtn.LayoutUpdated += OnTripleLayoutUpdated;
    }

    internal TripleRing PreviewTripleForAudit()
    {
        if (!App.IsAutomatedMode || DynamicTripleHold.Target(Item) == null) throw new InvalidOperationException();
        _origin = Anchor();
        ShowRing();
        return _ring!;
    }

    private void HoldTick(object? sender, object e)
    {
        if (!_hold.Active) return;
        var item = Item;
        var video = DynamicTripleHold.Target(item);
        if (!IsLoaded || LikeBtn.XamlRoot == null || !LikeBtn.IsPressed || !_holdAccount.IsCurrent ||
            item?.CanLike != true || video == null || video.Bvid != _holdBvid ||
            WinUiHorizontalSwipe.AnyTouchHorizontalActive || WinUiHorizontalSwipe.ShouldSuppressTap)
        { CancelTriple(); return; }
        var at = Anchor();
        if (Math.Abs(at.Y - _origin.Y) > 6 || Math.Abs(at.X - _origin.X) > 6)
        { CancelTriple(); return; }
        var now = Environment.TickCount64;
        if (_ring == null)
        {
            if (!_holdAccount.IsLoggedIn) { CancelTriple(); AppShell.ShowToast("请先登录账号"); return; }
            // 界面卡顿后不能在用户没看到进度时直接投币。
            if (now - _clockStart > DynamicTripleHold.RevealMs + 100) { CancelTriple(); return; }
            ShowRing();
            _holdClock!.Interval = TimeSpan.FromMilliseconds(16);
        }
        bool submit = _hold.Advance(now);
        _ring!.Update(_hold.Progress(now));
        if (!submit || _ring == null) return;
        _suppressClick = true;
        _holdClock!.Stop();
        _ = SubmitTripleAsync(item, video, _holdAccount, _ring);
    }

    private async Task SubmitTripleAsync(DynamicItem item, VideoItem video, SessionAccount account, TripleRing ring)
    {
        var bvid = video.Bvid;
        if (!PendingTriples.Add(bvid)) { CloseRing(); return; }
        bool current() => account.IsCurrent && IsLoaded && Item == item && _ring == ring &&
            DynamicTripleHold.Target(item)?.Bvid == bvid;
        try
        {
            if (!current()) return;
            var result = await CoreSvc.Api.TripleLikeAsync(bvid);
            if (!account.IsCurrent) return;
            if (!result.Ok) { AppShell.ShowToast($"三连失败：{result.Error}"); return; }
            if (result.Fav) CoreSvc.UserState.PublishFavorite(video.Aid, bvid, true);
            bool complete = result.Like && result.Coin && result.Fav;
            // 接口可能只报告新生效的项。仅在结果不完整时查询已存在的互动。
            if (!complete && video.Aid > 0)
            {
                var liked = CoreSvc.Api.HasLikedAsync(video.Aid);
                var coins = CoreSvc.Api.GetCoinCountAsync(video.Aid);
                var fav = CoreSvc.Api.GetVideoFavFoldersAsync(video.Aid);
                await Task.WhenAll(liked, coins, fav);
                if (!account.IsCurrent) return;
                complete = (result.Like || (liked.Result.ok && liked.Result.value)) &&
                    (result.Coin || (coins.Result.ok && coins.Result.coins > 0)) &&
                    (result.Fav || (fav.Result.ok && fav.Result.folders?.Any(f => f.HasVideo) == true));
            }
            if (!complete) { AppShell.ShowToast("已提交三连，未能确认全部生效"); return; }
            if (!current()) { AppShell.ShowToast("视频已三连"); return; }
            bool changed = result.Like || result.Coin || result.Fav;
            int duration = ring.Complete(changed);
            if (changed) WinUiThemeAudio.PlayLike();
            await Task.Delay(duration);
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (account.IsCurrent) AppShell.ShowToast("未能确认三连结果，请查看视频互动状态");
        }
        finally
        {
            PendingTriples.Remove(bvid);
            if (_ring == ring) CloseRing();
        }
    }
}
