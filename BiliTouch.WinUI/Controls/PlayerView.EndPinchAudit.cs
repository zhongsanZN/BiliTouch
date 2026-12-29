#if WINDOWS
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Playback;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    // --ui-audit with BILITOUCH_END_PINCH_AUDIT set to a short, silent local clip.
    // Simulate contacts in the stage handlers without injecting OS input.
    internal async Task AuditEndPinchAsync(string clip, string output, Func<bool> fullscreen)
    {
        void Check(bool ok, string label)
        {
            File.AppendAllText(Path.Combine(output, "pinch.txt"), $"{label}: {ok}\n");
            if (!ok) throw new InvalidOperationException(label);
        }
        async Task WaitFor(Func<bool> ready, string label)
        {
            for (var i = 0; i < 120 && !ready(); i++) await Task.Delay(100);
            Check(ready(), $"{label} ({_engine?.State})");
        }
        void Release(uint id)
        {
            var p = _activeTouches[id];
            _activeTouches.Remove(id);
            var menu = _twoFingerTap.Release(id, p.X, p.Y, Environment.TickCount64, _activeTouches.Count, _pinchTriggered);
            if (_activeTouches.Count < 2) _pinchActive = false;
            FinishPinchContact();
            if (menu) throw new InvalidOperationException("unexpected menu");
        }
        async Task Pinch(bool enter, bool ended = false)
        {
            var source = ended ? (DependencyObject)EndOverlay : VideoStage;
            Check(CanStartStageGesture(source, PointerDeviceType.Touch, out var only) && only == ended, "contact route");
            var distance = enter ? 100 : 200;
            bool locked = TrackStageTouch(1, new Point(100, 160), PointerDeviceType.Touch, only);
            if (ended) Check(locked && _touchSession == null && !_holdSpeedActive, "single finger suppressed");
            TrackStageTouch(2, new Point(100 + distance, 160), PointerDeviceType.Touch, only);
            TrackStageMove(2, new Point(100 + distance * 0.9, 160));
            Check(!_pinchTriggered && fullscreen() != enter, "small motion ignored");
            TrackStageMove(2, new Point(enter ? 300 : 200, 160));
            Check(_pinchTriggered, "pinch threshold");
            Release(2);
            Release(1);
            await Task.Delay(150);
            Check(_isFullscreen == enter && fullscreen() == enter && !_pinchSessionLocked && !_pinchActive,
                enter ? "enter fullscreen" : "exit fullscreen");
        }

        await PlayLocalFileAsync(clip, "Pinch regression", muted: true);
        await WaitFor(() => _engine?.State == PlaybackState.Playing && _engine.GetStats().RenderedFrames > 0, "playing");
        await Pinch(true);
        await Pinch(false);
        _engine!.Pause();
        await WaitFor(() => _engine.State == PlaybackState.Paused, "paused");
        await Pinch(true);
        await Pinch(false);
        await Pinch(true);
        _engine.Play();
        await WaitFor(() => EndOverlay.Visibility == Visibility.Visible, "natural end overlay");
        await Task.Delay(200);
        var panel = (StackPanel)EndOverlay.Child;
        var replay = panel.Children.OfType<Button>().Single();
        Check(EndOverlay.ActualWidth > 0 && CanStartStageGesture(panel, PointerDeviceType.Touch, out var only) && only,
            "end overlay descendants");
        Check(!CanStartStageGesture(replay, PointerDeviceType.Touch, out _) &&
              !CanStartStageGesture(ControlBar, PointerDeviceType.Touch, out _) &&
              !CanStartStageGesture(EndOverlay, PointerDeviceType.Mouse, out _) &&
              !CanStartStageGesture(EndOverlay, PointerDeviceType.Pen, out _), "controls and non-touch excluded");
        await Pinch(false, ended: true);
        Check(EndOverlay.Visibility == Visibility.Visible && !CanStartStageGesture(EndOverlay, PointerDeviceType.Touch, out _),
            "windowed end overlay stays intact");
        OnReplayClick(replay, new RoutedEventArgs());
        await WaitFor(() => _engine.State == PlaybackState.Playing && EndOverlay.Visibility == Visibility.Collapsed, "replay");
        _engine.Pause();
    }
}
#endif
