using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private readonly MusicPlaybackCue _musicCue = new();
    private BrandClip? _headerClip;
    internal bool IsParkedForSignal => _islandParked;

    // 复用播放器现有的 500 ms 进度采样，避免额外计时器或对音频做分析。
    private void SampleMusic(long now)
    {
        var audible = !_disposed && _readyForResume && !_awaitingStream && IsPlayingInIsland &&
            !IslandMuted && !_softStallBuffering && !_seekingByDrag && !_ptpVideoActive &&
            _touchSession?.Action != BiliTouch.Helpers.PlayerTouchAction.Seek;
        Owner?.SetMusicDomain(this, _musicCue.Sample(now, audible, _detail, _detail?.Title ?? TopTitleText.Text));
    }

    private void LeaveMusicDomain()
    {
        _musicCue.Reset();
        Owner?.SetMusicDomain(this, false);
    }

    internal bool CanShowMusic => !_disposed && IsLoaded && !_islandParked && !_isPip && !_isFullscreen &&
        XamlRoot?.IsHostVisible == true && PlayerTopBar.Visibility == Visibility.Visible &&
        ErrorOverlay.Visibility != Visibility.Visible && !ThemeReactionHost.IsPlaying && !MuteBrand.Busy;

    private bool _musicVisible;
    internal void SetMusicVisible(bool active)
    {
        if (_musicVisible == active) return;
        _musicVisible = active;
        if (!active)
        {
            if (PlaybackMood.Child is BrandMark mark)
            {
                mark.SetHeld(null);
                if (!mark.Busy) PlaybackMood.Visibility = Visibility.Collapsed;
            }
            return;
        }
        var host = EnsureMood(false);
        PlaybackMood.Visibility = Visibility.Visible;
        host.SetHeld(BrandClip.Cheer);
    }

    internal bool CanShowSignal(BrandSignal signal)
    {
        if (_disposed || !IsLoaded || _islandParked || _isPip || XamlRoot?.IsHostVisible != true) return false;
        if (signal == BrandSignal.Network) return ErrorOverlay.Visibility == Visibility.Visible &&
            ErrorMood.Child is not BrandMark { Busy: true };
        return !_isFullscreen && PlayerTopBar.Visibility == Visibility.Visible && ErrorOverlay.Visibility != Visibility.Visible &&
            !ThemeReactionHost.IsPlaying && !MuteBrand.Busy && PlaybackMood.Child is not BrandMark { Busy: true, Looping: false };
    }

    internal void ShowSignal(BrandClip clip)
    {
        var error = clip == BrandClip.Sweat;
        var slot = error ? ErrorMood : PlaybackMood;
        if (!error) _headerClip = clip;
        var mark = EnsureMood(error);
        slot.Visibility = Visibility.Visible;
        if (mark.IsLoaded) mark.Play(clip);
    }

    private BrandMark EnsureMood(bool error)
    {
        var slot = error ? ErrorMood : PlaybackMood;
        if (slot.Child is BrandMark existing) return existing;
        var child = new BrandMark();
        child.Loaded += (_, _) =>
        {
            if (slot.Visibility != Visibility.Visible || child.Busy) return;
            if (error) child.Play(BrandClip.Sweat);
            else if (_headerClip is { } once) child.Play(once);
            else if (_musicVisible) child.SetHeld(BrandClip.Cheer);
        };
        child.PlaybackChanged += playing =>
        {
            if (error) ErrorGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            if (!playing)
            {
                slot.Visibility = Visibility.Collapsed;
                if (!error) { _headerClip = null; _musicVisible = false; }
            }
            else if (!error && child.Looping) _headerClip = null;
        };
        slot.Child = child;
        return child;
    }

    private void StopHeaderSignal()
    {
        LeaveMusicDomain();
        _musicVisible = false;
        _headerClip = null;
        PlaybackMood.Visibility = Visibility.Collapsed;
        (PlaybackMood.Child as BrandMark)?.Reset();
    }
}
