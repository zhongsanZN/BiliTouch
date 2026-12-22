using System;
using System.Threading.Tasks;
using BiliTouch.Services;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private int _resumeTicket;
    private string? _resumeAccount;
    private TimeSpan _resumeTarget;
    private bool _readyForResume;
    private bool _awaitingStream;
    private string? _playbackAccount;
    private readonly HistorySyncService _history = new();

    // 仅在更换稿件或分 P 时清空时间轴。切画质、重试播放地址仍复用原弹幕。
    private void BeginMediaChange()
    {
        ReportCurrentHistory(force: true);
        _history.Reset();
        _readyForResume = false;
        _awaitingStream = true;
        _playbackAccount = CoreSvc.Session.HasLogin ? CoreSvc.Session.Current.DedeUserID : null;
        CancelResume();
        _engine?.Danmaku.ClearAll();
        _engine?.Danmaku.ResetClock(0);
    }

    private void SeekRelativeByUser(double seconds)
    {
        CancelResume();
        _engine?.SeekRelative(seconds);
    }

    private void ApplyEndMode(int mode, bool persist = true)
    {
        if (mode != 1) _autoPlayNext = mode == 0;
        _engine?.SetLoopFile(mode == 1);
        if (!persist) return;
        CoreSvc.Settings.PlayEndMode = mode;
        CoreSvc.Settings.Save();
    }

    private void CancelResume()
    {
        ++_resumeTicket;
        _resumeAccount = null;
        ResumeBar.Visibility = Visibility.Collapsed;
    }

    private void SeekByUser(TimeSpan position)
    {
        CancelResume();
        _engine?.Seek(position);
    }

    private async Task OfferResumeAsync(long ms, int ticket, string account, long cid)
    {
        bool Current() => !_disposed && ticket == _resumeTicket && cid == _activeCid && _engine != null
            && CoreSvc.Settings.ResumeMode != 2 && _playbackAccount == account
            && CoreSvc.Session.HasLogin && CoreSvc.Session.Current.DedeUserID == account;
        try
        {
            if (CoreSvc.Settings.ResumeMode == 2) return;
            for (int i = 0; i < 80 && Current() && (!_readyForResume || _engine!.Duration.TotalSeconds <= 0); i++)
                await Task.Delay(100);
            if (!Current() || !_readyForResume || _seekingByDrag || _ptpVideoActive || _touchSession != null
                || !PlaybackProgress.CanResume(ms, _engine!.Duration.TotalSeconds, _engine.Position.TotalSeconds)) return;
            _resumeAccount = account;
            _resumeTarget = TimeSpan.FromMilliseconds(ms);
            if (CoreSvc.Settings.ResumeMode == 1) { ResumeAt(_resumeTarget); return; }
            ContinueButton.Content = $"继续上次播放  {FormatTime(_resumeTarget)}";
            ResumeBar.Visibility = Visibility.Visible;
            await Task.Delay(9000);
            if (!_disposed && ticket == _resumeTicket) CancelResume();
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
    }

    private void ResumeAt(TimeSpan target)
    {
        if (_disposed || _engine == null || !_readyForResume || _resumeAccount == null
            || !CoreSvc.Session.HasLogin || CoreSvc.Session.Current.DedeUserID != _resumeAccount)
        {
            CancelResume();
            return;
        }
        SeekByUser(target);
        _engine.Danmaku.ResetClock(target.TotalSeconds);
        ShowHud(target == TimeSpan.Zero ? "从头播放" : $"已续播至 {FormatTime(target)}");
    }

    private void OnContinuePlayback(object sender, RoutedEventArgs args) => ResumeAt(_resumeTarget);
    private void OnRestartPlayback(object sender, RoutedEventArgs args) => ResumeAt(TimeSpan.Zero);
}
