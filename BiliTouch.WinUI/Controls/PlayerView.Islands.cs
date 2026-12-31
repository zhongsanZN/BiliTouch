using System;
using System.Collections.Generic;
using System.Linq;
using BiliTouch.Playback;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.AppWindows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Controls;
public sealed partial class PlayerView
{
    private MainWindow? Owner => WinUiSeamlessTransition.MainWindow as MainWindow;
    internal string? IslandAuthor => _detail?.Owner;
    internal double IslandSeconds => _engine?.Position.TotalSeconds ?? 0;
    internal double IslandDuration => _engine?.Duration.TotalSeconds ?? 0;
    internal void SeekIsland(double seconds)
    {
        if (!_disposed && IslandDuration>0 && double.IsFinite(seconds))
            SeekByUser(TimeSpan.FromSeconds(Math.Clamp(seconds,0,IslandDuration)));
    }
    internal bool Listening => _listenMode;
    internal bool IslandMuted => _engine?.IsMuted == true || _engine?.Volume == 0;
    internal bool IsPlayingInIsland => _engine?.State == PlaybackState.Playing;
    internal bool IsFinishedInIsland => _engine?.State == PlaybackState.Ended;
    internal double IslandProgress => _engine is { } e && e.Duration.TotalSeconds > 0 ?
        Math.Clamp(e.Position.TotalSeconds/e.Duration.TotalSeconds,0,1) : 0;
    private bool _islandParked, _islandPreview;
    internal bool IsIslandParked => _islandParked;
    private int _coolGeneration;
    internal string ProbeStatus => _engine?.IslandDiagnostics() ?? "no engine";
    internal bool IslandAudioOnly => _engine?.IslandAudioOnly==true;
    internal void SetIslandParked(bool parked)
    {
        _islandParked=parked;
        Owner?.SyncBrandDomains();
        _islandPreview=false;
        _engine?.SetParked(parked);
        if (!parked && _engine != null) OnPositionChanged(_engine.Position);
        ScheduleIslandCooling();
    }
    internal void PreviewIsland(bool active)
    {
        if (!_islandParked || _disposed) return;
        _islandPreview=active;
        if (active) _engine?.WarmIslandVideo();
        ScheduleIslandCooling();
    }
    private async void ScheduleIslandCooling()
    {
        int generation=++_coolGeneration;
        if (!_islandParked || _islandPreview || _listenMode || !IsPlayingInIsland || IslandAudioOnly) return;
        await System.Threading.Tasks.Task.Delay(3500);
        if (!_disposed && generation==_coolGeneration && _islandParked && !_islandPreview)
            _engine?.CoolIslandVideo();
    }
    internal long IslandFrames => _engine?.PresentedFrames ?? 0;
    internal void YieldIslandBandwidth()
    {
        if (!_listenMode && !IsFinishedInIsland && Owner?.HasAudioLock(this)!=true) _engine?.YieldToForeground();
    }
    internal void PauseIsland() => _engine?.Pause();
    internal void MuteIsland()
    {
        if (_engine==null || _engine.IsMuted) return;
        _engine.SetMuted(true);
        UpdateVolumeIconVisual();
    }
    internal void MixWith(PlayerView background,bool together)
    {
        if (background._disposed || _disposed || background==this || !background.Listening) return;
        if (together)
        {
            background._engine?.SetMuted(false);
            background._engine?.Play();
        }
        else background.PauseIsland();
        _engine?.SetMuted(false);
        UpdateVolumeIconVisual();
        Owner?.RenderIslands();
    }
    internal void ToggleIslandPlayback()
    {
        if (IsPlayingInIsland) PauseIsland();
        else _engine?.Play();
    }
    internal IslandTask Snapshot() => new(string.IsNullOrEmpty(_activeBvid) ? "local:"+_playbackSessionGen+":"+GetHashCode() : _activeBvid,
        _detail?.Title ?? TopTitleText.Text, _detail?.Pic ?? _currentCoverUrl)
        { Video = string.IsNullOrEmpty(_activeBvid) ? null : new() { Bvid = _activeBvid, Title = TopTitleText.Text } };
    internal Windows.Foundation.Rect PredictedStage => ResolveVideoStageTargetRectInRoot();
    internal FrameworkElement Stage => VideoStageHost;
    internal void ToggleLayoutForProbe() => OnToggleLayoutClick(this,new RoutedEventArgs());
    private long _islandProgressTick;
    private void AddMixControls(StackPanel sp)
    {
        if (Owner?.Music is not { } bg || bg == this || bg._engine == null) return;
        var slider = new Slider { Header="后台听视频", Minimum=0, Maximum=100, Value=bg._engine.Volume };
        slider.ValueChanged += (_,args) => bg._engine?.SetVolume((int)args.NewValue);
        var buttons = new StackPanel { Orientation=Orientation.Horizontal, Spacing=5 };
        var solo = new Button { Content="仅当前视频" };
        var mix = new Button { Content="同时播放" };
        solo.Click += (_,_) => MixWith(bg,false);
        mix.Click += (_,_) => MixWith(bg,true);
        buttons.Children.Add(solo);
        buttons.Children.Add(mix);
        sp.Children.Add(slider);
        sp.Children.Add(buttons);
    }
    internal Grid IslandRoot => LayoutRoot;
    internal FrameworkElement PipActions => PipTools;
    internal double HomeOffset => IslandHome.TransformToVisual(LayoutRoot).TransformPoint(default).X+
        IslandHome.ActualWidth/2-LayoutRoot.ActualWidth/2;
    private void FitIslandHeader(double width)
    {
        if (width<=0 || IslandActionsHost==null) return;
        var side=Math.Max(1,(width-240)/2-16);
        IslandActionsHost.MaxWidth=_embeddedMode ? double.PositiveInfinity : side;
        var part=string.IsNullOrEmpty(TopPartText.Text) ? 0 : side*.31;
        TopTitleText.MaxWidth=_embeddedMode ? double.PositiveInfinity : Math.Max(0,side-part-12-BtnVideoBack.Width);
        TopPartText.MaxWidth=_embeddedMode ? double.PositiveInfinity : Math.Max(0,part);
        WatchLaterTopText.Visibility=ListenBtnLabel.Visibility=(!_embeddedMode && side<460) ? Visibility.Collapsed : Visibility.Visible;
    }
    internal void ReturnFromIsland()
    {
        if (_hostWindow is PlayerWindow win)
        {
            if (Owner?.ReturnIslandHome(this)!=true) win.RequestSeamlessClose();
        }
        else EmbeddedBackRequested?.Invoke();
    }
    internal Canvas Ghost => IslandGhost;
    internal FrameworkElement IslandBar => IslandStrip;
    internal Grid LeftSlot => IslandLeft;
    internal Grid RightSlot => IslandRight;
    internal IEnumerable<Border> Targets => IslandLeft.Children.OfType<Border>().Append(IslandHome).Concat(IslandRight.Children.OfType<Border>());
    internal void SetTarget(bool active)
    {
        IslandHomeText.Text = active ? "松开放入" : "主界面";
        IslandHomeIcon.Glyph = active ? "\uE710" : "\uE80F";
        IslandHome.Background = IslandMotion.Ink(active ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush");
    }
    internal bool HasAudioForProbe => !string.IsNullOrWhiteSpace(_engine?.GetStats().AudioCodec);
    internal void StartListenForProbe() => OnListenModeClick(this,new RoutedEventArgs());
    private void SetupIslands()
    {
        TopPartText.RegisterPropertyChangedCallback(TextBlock.TextProperty,(_,_)=>FitIslandHeader(LayoutRoot.ActualWidth));
        IslandMotion.Attach(VideoStage, () => _hostWindow is PlayerWindow && !_isPip && !_isFullscreen ? Snapshot() : null,this);
        SetupHomePull();
        IslandHome.Tapped += (_,e) =>
        {
            e.Handled = true;
            if (Environment.TickCount64>=_ignoreHomeTap && _pullFrame==null) ReturnFromIsland();
        };
        PipPark.Click+=(_,_)=>Owner?.Park(this);
        PipRestore.Click+=(_,_)=>PipToggleRequested?.Invoke(false);
        PipClose.Click+=(_,_)=>Owner?.CloseIslandPip(this);
        LayoutRoot.PreviewKeyDown += (_,e) => Owner?.CancelByKey(e);
        IslandHome.PointerEntered += (_,_) => IslandMotion.Spring(IslandHome,1.06f);
        IslandHome.PointerExited += (_,_) => IslandMotion.Spring(IslandHome,1);
        Loaded += (_,_) =>
        {
            if (_embeddedMode) IslandStrip.Visibility = Visibility.Collapsed;
            Owner?.RenderIslands();
        };
    }
}
