using BiliTouch.Services;
using BiliTouch.WinUI.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private BrandSignals _signals = new();
    private readonly BrandMotion _motionPolicy = new();
    private readonly DispatcherTimer _brandClock = new();
    private readonly DispatcherTimer _brandHover = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly DispatcherTimer _typingQuiet = new() { Interval = TimeSpan.FromMilliseconds(820) };
    private bool _insideLogo, _hoverReady;
    private Microsoft.UI.Xaml.Input.Pointer? _petContact;
    private readonly HashSet<PlayerView> _audibleMusic = new();
    private PlayerView? _cheerHost;
    private bool _brandActive, _brandDisposed;
    private bool _brandEnabled = !App.IsAutomatedMode;

    private void InitBrandMotion()
    {
        _brandClock.Tick += (_, _) =>
        {
            SyncBrandMotion();
            if (!BrandVisible) return;
            TryBrandCue(BrandCue.Idle);
        };
        _brandHover.Tick += (_, _) => QualifyLogoHover();
        _typingQuiet.Tick += (_, _) => SearchInputActivity(false);
        _homePage.SearchInputActivity += SearchInputActivity;
        _homePage.BrandReaction += TryBrandCue;
        _homePage.NetworkLoadFailed += OnHomeNetworkFailure;
        CoreOfflineDownloadService.Instance.DownloadCompleted += OnCacheCompleted;
        _homePage.ScrollActivity += _motionPolicy.Activity;
        HomeBrand.SetMode(CoreSvc.Settings.BrandMotionMode, false);
        HomeBrand.Loaded += (_, _) => SyncBrandMotion();
        if (AppWindow != null) AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange) SyncBrandMotion();
        };
        foreach (var host in new FrameworkElement[] { _homePage, NavRail, PageHost, EmbeddedHost, EmbeddedPlayerHost,
            GuideOverlay, PartitionPanel })
            host.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncBrandMotion());

        Activated += (_, e) =>
        {
            SetBrandActive(e.WindowActivationState != WindowActivationState.Deactivated);
        };
        Closed += (_, _) =>
        {
            _brandDisposed = true;
            _homePage.SearchInputActivity -= SearchInputActivity;
            _audibleMusic.Clear();
            _cheerHost?.SetMusicVisible(false);
            _cheerHost = null;
            HomeBrand.SetResting(false);
            _homePage.BrandReaction -= TryBrandCue;
            _homePage.NetworkLoadFailed -= OnHomeNetworkFailure;
            CoreOfflineDownloadService.Instance.DownloadCompleted -= OnCacheCompleted;
            _homePage.ScrollActivity -= _motionPolicy.Activity;
            StopBrandMotion();
        };
    }

    private void SetBrandActive(bool active)
    {
        _brandActive = active;
        if (!active) _settingsPage?.StopBrandPreview();
        SyncBrandMotion();
    }

    private bool BrandVisible => _activeNav == 0 && _homePage.Visibility == Visibility.Visible && RailBrandVisible;

    private bool RailBrandVisible => _brandActive && RailOnScreen;
    private bool RailOnScreen => !_brandDisposed && HomeBrand.IsLoaded && HomeBrand.XamlRoot?.IsHostVisible == true &&
        NavRail.Visibility == Visibility.Visible && PageHost.Visibility == Visibility.Visible &&
        EmbeddedHost.Visibility != Visibility.Visible && EmbeddedPlayerHost.Visibility != Visibility.Visible &&
        GuideOverlay.Visibility != Visibility.Visible &&
        PartitionPanel.Visibility != Visibility.Visible &&
        AppWindow?.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void StopBrandMotion()
    {
        _brandClock.Stop();
        _brandHover.Stop();
        ReleasePetContact();
        _insideLogo = _hoverReady = false;
        _typingQuiet.Stop();
        HomeBrand.Reset();
    }

    internal void SyncBrandMotion()
    {
        if (_brandDisposed || !_brandEnabled) return;
        var mode = CoreSvc.Settings.BrandMotionMode;
        HomeBrand.SetMode(mode, RailOnScreen);
        if (_brandActive && RailOnScreen) _settingsPage?.SyncBrandSample();
        if (!RailOnScreen) { StopBrandMotion(); SyncBrandDomains(); return; }
        if (!RailBrandVisible)
        {
            _brandHover.Stop(); ReleasePetContact(); _insideLogo = _hoverReady = false;
        }
        if (!BrandVisible) _typingQuiet.Stop();
        SyncBrandDomains();
        if (!_brandClock.IsEnabled)
        {
            _motionPolicy.Resume(Environment.TickCount64);
            _brandClock.Interval = TimeSpan.FromSeconds(15);
            _brandClock.Start();
        }
        if (!BrandVisible) return;
        _homePage.RefreshGreeting();
        if (_motionPolicy.FirstGreeting && mode == BrandMode.Lively)
            TryBrandCue(BrandCue.Greeting);
    }

    private void TryBrandCue(BrandCue cue)
    {
        if (!_brandEnabled || !BrandVisible || !BrandMark.CanAnimate || IslandTransitionBusy) return;
        if (_homePage.IsSearchOverlayOpen) return;
        long now = Environment.TickCount64;
        var mode = CoreSvc.Settings.BrandMotionMode;
        if (_motionPolicy.Request(cue, mode, GreetingPeriod.At(DateTime.Now), now, HomeBrand.Busy) is { } clip)
            if (clip != HomeBrand.PeriodClip) HomeBrand.Play(clip);
    }

    private void OnCacheCompleted() => TrySignal(BrandSignal.Download);
    private void OnHomeNetworkFailure()
    {
        if (BrandVisible && !_homePage.IsSearchOverlayOpen) TrySignal(BrandSignal.Network);
    }

    // 一次事件只交给一个可见位置。播放窗口遮挡导航栏时改用播放器，隐藏窗口不补播。
    internal void TrySignal(BrandSignal signal, PlayerView? source = null)
    {
        if (_brandDisposed || !_brandEnabled || !WinUiThemeReactionHost.DefaultEnabled || IslandTransitionBusy) return;
        var player = _playerWindow?.IsActiveForSignals == true ? ForegroundPlayer :
            _brandActive && EmbeddedPlayerHost.Visibility == Visibility.Visible ? _embeddedPlayer : null;
        if (source != null && source != player) return;
        if (player != null && signal == BrandSignal.Network && source == null) return;
        bool ready = player != null ? player.CanShowSignal(signal) :
            RailBrandVisible && (!HomeBrand.Busy || HomeBrand.Looping) && !_homePage.IsSearchOverlayOpen;
        if (_signals.Request(signal, CoreSvc.Settings.BrandMotionMode, Environment.TickCount64, ready) is not { } clip) return;
        if (player != null) player.ShowSignal(clip);
        else HomeBrand.Play(clip);
    }

    private void OnIslandRecorded()
    {
        if (!_brandEnabled || !RailBrandVisible || !BrandMark.CanAnimate || IslandTransitionBusy) return;
        if (_motionPolicy.Request(BrandCue.Record, CoreSvc.Settings.BrandMotionMode, GreetingPeriod.At(DateTime.Now),
            Environment.TickCount64, HomeBrand.Busy) is { } clip)
            HomeBrand.Play(clip);
    }

    // 当前上下文的唯一归属。重复采样不重启动画；退出也不排队补播。
    internal void SetMusicDomain(PlayerView source, bool active)
    {
        if (_brandDisposed) return;
        if (active) _audibleMusic.Add(source);
        else if (!_audibleMusic.Remove(source)) return;
        SyncBrandDomains();
    }

    internal void SyncBrandDomains()
    {
        if (!_brandEnabled || _brandDisposed || HomeBrand == null) return;
        bool usable = WinUiThemeReactionHost.DefaultEnabled && !IslandTransitionBusy;
        var foreground = _playerWindow?.IsActiveForSignals == true ? ForegroundPlayer :
            _brandActive && EmbeddedPlayerHost.Visibility == Visibility.Visible ? _embeddedPlayer : null;
        var next = usable && foreground != null && _audibleMusic.Contains(foreground) && foreground.CanShowMusic
            ? foreground : null;
        if (_cheerHost != next) _cheerHost?.SetMusicVisible(false);
        _cheerHost = next;
        next?.SetMusicVisible(true);
        bool railMusic = usable && foreground == null && RailBrandVisible && !_homePage.IsSearchOverlayOpen &&
            _audibleMusic.Any(s => s.IsParkedForSignal);
        HomeBrand.SetHeld(BrandMotion.RailDomain(CoreSvc.Settings.BrandMotionMode, RailBrandVisible,
            BrandVisible && _homePage.IsSearchOverlayOpen && _typingQuiet.IsEnabled,
            _insideLogo && _hoverReady && !_homePage.IsSearchOverlayOpen, railMusic));
    }

    private void SearchInputActivity(bool typing)
    {
        _typingQuiet.Stop();
        if (typing && BrandVisible) _typingQuiet.Start();
        SyncBrandDomains();
    }

    private void EnterLogoHover()
    {
        if (CoreSvc.Settings.BrandMotionMode != BrandMode.Lively || !RailBrandVisible || _insideLogo) return;
        _insideLogo = true;
        _motionPolicy.Activity(Environment.TickCount64);
        _brandHover.Start();
    }

    private void QualifyLogoHover()
    {
        _brandHover.Stop();
        _hoverReady = _insideLogo && RailBrandVisible;
        SyncBrandDomains();
    }

    private void ExitLogoHover()
    {
        _brandHover.Stop();
        _insideLogo = _hoverReady = false;
        SyncBrandDomains();
    }

    private void OnBrandLogoPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_petContact == null && e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) EnterLogoHover();
    }

    private void OnBrandLogoPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_petContact?.PointerId == e.Pointer.PointerId) EndContact(sender, e);
        else if (_petContact == null && e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) ExitLogoHover();
    }

    private void OnPetPressed(object sender, PointerRoutedEventArgs e)
    {
        if (CoreSvc.Settings.BrandMotionMode != BrandMode.Lively || _petContact != null || !RailBrandVisible || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch ||
            !BrandLogo.CapturePointer(e.Pointer)) return;
        _petContact = e.Pointer;
        EnterLogoHover();
    }

    private void OnPetMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_petContact?.PointerId != e.Pointer.PointerId) return;
        var pos = e.GetCurrentPoint(BrandLogo).Position;
        if (pos.X < 0 || pos.Y < 0 || pos.X >= BrandLogo.ActualWidth || pos.Y >= BrandLogo.ActualHeight)
            EndContact(sender, e);
    }

    private void ReleasePetContact()
    {
        var old = _petContact;
        _petContact = null;
        if (old != null) BrandLogo.ReleasePointerCapture(old);
    }

    private void EndContact(object sender, PointerRoutedEventArgs e)
    {
        if (_petContact?.PointerId != e.Pointer.PointerId) return;
        ReleasePetContact();
        ExitLogoHover();
    }
}
