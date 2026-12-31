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
            RemoveStageContact(id);
            var menu = _twoFingerTap.Release(id, p.X, p.Y, Environment.TickCount64, _activeTouches.Count, _pinchTriggered);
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

        var zoomMode = Environment.GetEnvironmentVariable("BILITOUCH_ZOOM_AUDIT");
        bool auditZoom = zoomMode is "1" or "portrait";
        async Task AuditZoom(bool inFullscreen)
        {
            await Task.Delay(350);
            if (zoomMode == "portrait" && !inFullscreen)
                Check(LayoutRoot.ActualHeight > LayoutRoot.ActualWidth, "portrait window");
            var engine = _engine!;
            var w = VideoStage.ActualWidth;
            var h = VideoStage.ActualHeight;
            var aspect = engine.DisplayAspectRatio ?? w / h;
            var vw = Math.Min(w, h * aspect);
            var vh = vw / aspect;
            var x = w / 2 + vw * 0.16;
            var y = h / 2 - vh * 0.12;
            var radius = Math.Min(vw, vh) * 0.16;
            var anchor = new Point(x, y);
            var before = await engine.ProbePureVideoFrameAsync();
            Check(before.Bgra != null && radius > 12, $"video surface {before.Width}x{before.Height} aspect {aspect:F3}");
            void Contacts(double k, bool press = false)
            {
                var r = radius * k;
                Point[] points = [new(x - r, y + r / 2), new(x + r, y + r / 2), new(x, y - r)];
                for (int i = 0; i < 3; i++)
                {
                    if (press) TrackStageTouch((uint)i, points[i], PointerDeviceType.Touch, false);
                    else TrackStageMove((uint)i, points[i]);
                }
            }
            Contacts(1, true);
            Contacts(2);
            Release(2);
            TrackStageMove(1, new Point(x - radius * 0.6, y + radius));
            Release(0);
            Release(1);
            Check(Math.Abs(_viewport.Scale - 2) < 0.001 && fullscreen() == inFullscreen &&
                !_threeFingerSession && !_pinchSessionLocked, "three contacts zoom without fullscreen toggle");
            await Task.Delay(300);
            Check(GestureHud.Visibility == Visibility.Visible && GestureHudText.Text.Contains("200%") &&
                !GestureHud.IsHitTestVisible && GestureHud.HorizontalAlignment == HorizontalAlignment.Center &&
                GestureHud.VerticalAlignment == VerticalAlignment.Center, "centered touch zoom HUD");
            var after = await engine.ProbePureVideoFrameAsync();
            Check(after.Bgra != null && after.Width == before.Width && after.Height == before.Height, "stable zoom surface");
            // Compare actual GPU pixels with the expected source coordinates for 2x around a noncentral point.
            double Error(byte[] pixels, double factor)
            {
                double sum = 0;
                int count = 0;
                int width = before.Width, height = before.Height;
                for (int j = height / 10; j < height * 9 / 10; j += 5)
                for (int i = width / 10; i < width * 9 / 10; i += 5)
                {
                    int u = (int)Math.Round(i * factor + (1 - factor) * width * x / w);
                    int v = (int)Math.Round(j * factor + (1 - factor) * height * y / h);
                    for (int c = 0; c < 3; c++)
                    {
                        sum += Math.Abs(before.Bgra![(v * width + u) * 4 + c] - pixels[(j * width + i) * 4 + c]);
                        count++;
                    }
                }
                return sum / count;
            }
            var anchored = Error(after.Bgra!, 0.5);
            var unchanged = Error(after.Bgra!, 1);
            Check(anchored < unchanged * 0.5, $"anchored GPU zoom error {anchored:F2} vs unscaled {unchanged:F2}");
            SetControlBarVisible(false);
            await Task.Delay(260);
            Check(ResetZoomButton.Opacity == 0 && !ResetZoomButton.IsHitTestVisible, "reset hidden with controls");
            _touchTapTimer ??= CreateTouchSingleTapTimer();
            _touchTapTimer.Start();
            await Task.Delay(580);
            Check(ResetZoomButton.Opacity == 1 && ResetZoomButton.IsHitTestVisible &&
                ResetZoomButton.ActualHeight >= 44 && ResetZoomButton.Visibility == Visibility.Visible &&
                ResetZoomButton.Margin.Bottom >= ControlBar.ActualHeight, "reset above controls");
            await Task.Delay(650);
            Check(GestureHud.Visibility == Visibility.Collapsed, "zoom HUD expires");
            ZoomWithWheel(120, anchor);
            Check(Math.Abs(_viewport.Scale - 2.24) < 0.001 && Math.Abs(_viewport.X + 0.16 * (1 - 1 / 2.24)) < 0.001,
                "wheel up at pointer");
            ZoomWithWheel(-120, anchor);
            Check(Math.Abs(_viewport.Scale - 2) < 0.001, "wheel down");
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(ResetZoomButton);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
            await Task.Delay(300);
            var reset = await engine.ProbePureVideoFrameAsync();
            Check(_viewport == new Viewport(1, 0, 0) && ResetZoomButton.Visibility == Visibility.Collapsed &&
                reset.Bgra != null && Error(reset.Bgra, 1) < 2, "reset restores original pixels");
            Contacts(1, true);
            Contacts(1.8);
            await Task.Delay(150);
            Contacts(0.9);
            Release(0);
            Release(1);
            Release(2);
            await Task.Delay(160);
            Check(_viewport.Scale == 1 && GestureHudText.Text.Contains("100%") &&
                GestureHud.Visibility == Visibility.Visible, "three-finger pinch returns to 100%");
            ZoomWithWheel(3600, anchor);
            Check(_viewport.Scale == 4, "upper zoom limit");
            ZoomWithWheel(-3600, anchor);
            Check(_viewport.Scale == 1 && fullscreen() == inFullscreen, "lower zoom limit");
        }

        await PlayLocalFileAsync(clip, "Pinch regression", muted: true);
        await WaitFor(() => _engine?.State == PlaybackState.Playing && _engine.GetStats().RenderedFrames > 0, "playing");
        await Pinch(true);
        await Pinch(false);
        _engine!.Pause();
        await WaitFor(() => _engine.State == PlaybackState.Paused, "paused");
        if (auditZoom)
            await AuditZoom(false);
        await Pinch(true);
        if (auditZoom)
            await AuditZoom(true);
        await Pinch(false);
        await Pinch(true);
        _engine.Play();
        if (auditZoom)
        {
            await WaitFor(() => _engine.State == PlaybackState.Playing, "playing before touch zoom");
            TrackStageTouch(1, new(180, 160), PointerDeviceType.Touch, false);
            TrackStageTouch(2, new(300, 160), PointerDeviceType.Touch, false);
            TrackStageTouch(3, new(240, 250), PointerDeviceType.Touch, false);
            TrackStageMove(3, new(240, 310));
            Release(1);
            Release(2);
            Release(3);
            await Task.Delay(160);
            Check(_viewport.Scale > 1 && fullscreen() && !_viewportPending, "zoom while playing");
        }
        await WaitFor(() => EndOverlay.Visibility == Visibility.Visible, "natural end overlay");
        await Task.Delay(200);
        Check(_viewport.Scale == 1 && ResetZoomButton.Visibility == Visibility.Collapsed, "end clears zoom");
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
