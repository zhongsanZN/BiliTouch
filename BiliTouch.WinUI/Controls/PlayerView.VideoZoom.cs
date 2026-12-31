using System;
using BiliTouch.Playback;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    // mpv 的平移量以缩放后的视频宽高为单位，和窗口 DPI、黑边无关。
    private readonly record struct Viewport(double Scale, double X, double Y);
    private readonly record struct ZoomStart(Viewport View, Point Center, double Radius);
    private Viewport _viewport = new(1, 0, 0);
    private ZoomStart? _zoomStart;
    private bool _threeFingerSession, _touchOnly, _viewportPending, _zoomHintPending;

    private bool CanZoomVideo => !_disposed && !_listenMode && !_isPip && !_webDocked &&
        EndOverlay.Visibility != Visibility.Visible && ErrorOverlay.Visibility != Visibility.Visible &&
        _engine is { IsInitialized: true, State: PlaybackState.Playing or PlaybackState.Paused };

    private (Point Center, double Radius) ThreeFingerGeometry()
    {
        double x = 0, y = 0;
        foreach (var p in _activeTouches.Values) { x += p.X; y += p.Y; }
        x /= 3;
        y /= 3;
        double sum = 0;
        foreach (var p in _activeTouches.Values)
            sum += (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
        return (new Point(x, y), Math.Sqrt(sum / 3));
    }

    private void StartVideoZoom()
    {
        // 第三指加入后直到全部抬起都不再判定全屏，避免先后抬指时误触。
        _threeFingerSession = true;
        _pinchActive = false;
        _zoomStart = null;
        if (_activeTouches.Count != 3 || !_touchOnly || _pinchTriggered || !CanZoomVideo) return;
        var (center, radius) = ThreeFingerGeometry();
        if (radius >= 12) _zoomStart = new(_viewport, center, radius);
    }

    private bool RemoveStageContact(uint id)
    {
        if (!_activeTouches.Remove(id)) return false;
        _zoomStart = null;
        if (_activeTouches.Count < 2) _pinchActive = false;
        if (_activeTouches.Count == 0 && _threeFingerSession)
        {
            _threeFingerSession = false;
            if (_controlBarVisible) StartControlAutoHideCountdown();
        }
        return true;
    }

    private void MoveVideoZoom()
    {
        if (_zoomStart is not { } start || _activeTouches.Count != 3 || !CanZoomVideo) return;
        var (center, radius) = ThreeFingerGeometry();
        var scale = start.View.Scale * radius / start.Radius;
        if (start.View.Scale == 1 && scale < 1.025) scale = 1;
        var previousScale = _viewport.Scale;
        ZoomAt(start.View, start.Center, center, scale);
        if (_viewport.Scale != previousScale) _zoomHintPending = true;
    }

    private void ZoomWithWheel(int delta, Point position)
    {
        _wheelAccum = 0;
        _pinchVolumeSuppressUntil = Environment.TickCount64 + 520;
        if (!CanZoomVideo || _activeTouches.Count != 0 || delta == 0) return;
        ZoomAt(_viewport, position, position, _viewport.Scale * Math.Pow(1.12, delta / 120.0));
        ResetControlAutoHide();
    }

    private void ZoomAt(Viewport from, Point origin, Point current, double scale)
    {
        var w = VideoStage.ActualWidth;
        var h = VideoStage.ActualHeight;
        if (w <= 0 || h <= 0 || _engine == null) return;
        scale = Math.Clamp(scale, 1, 4);
        if (scale < 1.00001) scale = 1;
        var aspect = _engine.AspectMode switch
        {
            "16:9" => 16.0 / 9,
            "4:3" => 4.0 / 3,
            _ => _engine.DisplayAspectRatio ?? w / h
        };
        if (_engine.VideoRotation is 90 or 270) aspect = 1 / aspect;
        var videoWidth = _engine.AspectMode == "fill" ? Math.Max(w, h * aspect) : Math.Min(w, h * aspect);
        var videoHeight = videoWidth / aspect;

        // 保持起始触点下的视频内容跟随三指重心；边界最多回到原有黑边。
        double Pan(double pan, double a, double b, double stage, double video)
        {
            double anchor = (a - stage / 2) / (video * from.Scale) - pan;
            double offset = (b - stage / 2) / (video * scale) - anchor;
            double limit = (1 - 1 / scale) / 2;
            return Math.Clamp(offset, -limit, limit);
        }
        var next = new Viewport(scale, Pan(from.X, origin.X, current.X, w, videoWidth),
            Pan(from.Y, origin.Y, current.Y, h, videoHeight));
        if (_viewport == next) return;
        _viewport = next;
        if (_viewportPending) return;
        _viewportPending = true;
        CompositionTarget.Rendering += ApplyVideoZoom;
    }

    // 三个触点各自派发移动事件，每个显示帧只把最后一次结果交给播放器。
    private void ApplyVideoZoom(object? sender, object args)
    {
        CompositionTarget.Rendering -= ApplyVideoZoom;
        _viewportPending = false;
        if (_disposed) return;
        _engine?.SetVideoViewport(_viewport.Scale, _viewport.X, _viewport.Y);
        ResetZoomButton.Visibility = _viewport.Scale > 1 ? Visibility.Visible : Visibility.Collapsed;
        var percent = $"{_viewport.Scale * 100:0}%";
        ZoomPercent.Text = percent;
        if (_zoomHintPending)
        {
            _zoomHintPending = false;
            ShowHud(_viewport.Scale > 1 ? $"画面缩放 · {percent}" : "已还原画面 · 100%", "\uE71E");
        }
    }

    private void ResetVideoZoom()
    {
        _zoomStart = null;
        _zoomHintPending = false;
        if (_viewport.Scale == 1 && !_viewportPending) return;
        _viewport = new(1, 0, 0);
        ApplyVideoZoom(null, EventArgs.Empty);
    }

    private void OnResetZoomClick(object sender, RoutedEventArgs args)
    {
        ResetVideoZoom();
        ShowHud("已还原画面 · 100%", "\uE72C");
        ResetControlAutoHide();
    }
}
