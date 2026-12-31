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
        ResetVideoZoom();
        StopHeaderSignal();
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
        HistoryAnchor.Visibility = Visibility.Collapsed;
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
        if (target == TimeSpan.Zero)
        {
            SeekByUser(target);
            ShowHud("从头播放");
        }
        else
        {
            _engine.Seek(target);
            ShowHud($"已续播至 {FormatTime(target)}");
            ShowResumeHint(target);
        }
        _engine.Danmaku.ResetClock(target.TotalSeconds);
    }

    private void ShowResumeHint(TimeSpan target)
    {
        ResumeBar.Visibility = Visibility.Collapsed;
        _resumeTarget = target;
        ResumePositionText.Text = FormatTime(target);
        ResetControlAutoHide();
        HistoryAnchor.Visibility = Visibility.Visible;
        UpdateResumeHint();
        _ = ExpireResumeHintAsync(++_resumeTicket);
    }

    private async Task ExpireResumeHintAsync(int ticket)
    {
        await Task.Delay(8000);
        if (!_disposed && ticket == _resumeTicket) CancelResume();
    }

    private void OnResumeHintSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ControlBar))
            ResetZoomButton.Margin = new Thickness(0, 0, 0, e.NewSize.Height + 4);
        UpdateResumeHint();
    }

    // 跟随上次观看的位置。按钮在窄窗和两端避让，刻度保留在原位置。
    private void UpdateResumeHint()
    {
        if (HistoryAnchor?.Visibility != Visibility.Visible || SeekSlider.ActualWidth <= 0) return;
        double width = SeekSlider.ActualWidth;
        double x = Math.Clamp(_resumeTarget.TotalSeconds / Math.Max(1, SeekSlider.Maximum), 0, 1) * width;
        double bw = BtnResumeFromStart.ActualWidth > 0 ? BtnResumeFromStart.ActualWidth : 150;
        double left = Math.Clamp(x - bw / 2, 0, Math.Max(0, width - bw));
        BtnResumeFromStart.Margin = new Thickness(left, 0, 0, 0);
        HistoryMarker.Margin = new Thickness(Math.Clamp(x - 2, 0, Math.Max(0, width - 4)), 0, 0, 0);
        double bottom = ControlBar.ActualHeight - ControlBar.Padding.Top - SeekSlider.ActualHeight / 2 + 5;
        HistoryAnchor.Margin = new Thickness(ControlBar.Padding.Left, 0, ControlBar.Padding.Right, Math.Max(0, bottom));
    }

    private void OnContinuePlayback(object sender, RoutedEventArgs args) => ResumeAt(_resumeTarget);
    private void OnRestartPlayback(object sender, RoutedEventArgs args) => ResumeAt(TimeSpan.Zero);
}
