using System;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private Border? _pullFrame;
    private readonly CompositeTransform _pullTransform=new();
    private Transform? _priorStageTransform;
    private CornerRadius _priorStageRadius;
    private Brush? _priorStageBackground;
    private double _pullProgress;
    private Pointer? _pullPointer;
    private double _pullOrigin;
    private long _ignoreHomeTap;
    private long _lastPullMove;
    private int _pullGeneration;
    private readonly DispatcherTimer _pullIdle=new() { Interval=TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _pullSettle=new() { Interval=TimeSpan.FromMilliseconds(8) };
    private bool _pullCommit;
    private double _pullStart;
    private long _pullTick;
    private bool CanPull => !_disposed && !_embeddedMode && !_isPip && !_isFullscreen && Owner?.CanPullHome(this)==true;
    private const double CommitPoint=.54;
    private bool _pullHandoff;

    // Precision touchpads deliver logical wheel deltas. Windows' natural scrolling
    // maps fingers travelling down to positive deltas, opposite a wheel notch.
    private static int ReadPullDirection()
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "ScrollDirection",0) is int direction && direction==1 ? -1 : 1;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException) { return 1; }
    }
    private int _pullDirection=1;
    private void SetupHomePull()
    {
        IslandHome.ManipulationMode=ManipulationModes.None;
        IslandHome.IsHoldingEnabled=false;
        IslandHome.PointerPressed+=(_,e)=>{
            if (!CanPull || _pullPointer!=null || _pullSettle.IsEnabled || _pullIdle.IsEnabled || _pullHandoff) return;
            var pt=e.GetCurrentPoint(LayoutRoot);
            if (pt.Properties.IsRightButtonPressed || !pt.IsInContact || !IslandHome.CapturePointer(e.Pointer)) return;
            _pullPointer=e.Pointer;
            _pullOrigin=pt.Position.Y;
            _lastPullMove=Environment.TickCount64;
            _pullIdle.Start();
            e.Handled=true;
        };
        // The player and its child controls may handle an up event before it bubbles.
        LayoutRoot.AddHandler(UIElement.PointerMovedEvent,new PointerEventHandler((_,e)=>{
            if (_pullPointer?.PointerId!=e.Pointer.PointerId) return;
            var pt=e.GetCurrentPoint(LayoutRoot);
            if (!pt.IsInContact) { EndHomePointer(); return; }
            _lastPullMove=Environment.TickCount64;
            TrackHomeDistance(pt.Position.Y-_pullOrigin);
            if (_pullFrame!=null) e.Handled=true;
        }),true);
        LayoutRoot.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler((_,e)=>{
            if (_pullPointer?.PointerId!=e.Pointer.PointerId) return;
            TrackHomeDistance(e.GetCurrentPoint(LayoutRoot).Position.Y-_pullOrigin);
            if (_pullFrame!=null) e.Handled=true;
            EndHomePointer();
        }),true);
        LayoutRoot.AddHandler(UIElement.PointerCanceledEvent,new PointerEventHandler((_,e)=>{
            if (_pullPointer?.PointerId==e.Pointer.PointerId) CancelHomePull();
        }),true);
        LayoutRoot.AddHandler(UIElement.PointerCaptureLostEvent,new PointerEventHandler((_,e)=>{
            if (_pullPointer?.PointerId==e.Pointer.PointerId) QueueHomeRelease(e.Pointer.PointerId);
        }),true);
        IslandHome.PointerEntered+=(_,_)=>_pullDirection=ReadPullDirection();
        IslandHome.PointerWheelChanged+=(_,e)=>{
            var props=e.GetCurrentPoint(IslandHome).Properties;
            if (props.IsHorizontalMouseWheel || _pullPointer!=null || !CanPull || _pullHandoff) return;
            WheelHomePull(props.MouseWheelDelta*_pullDirection);
            e.Handled=true;
        };
        _pullIdle.Tick+=(_,_)=>{
            if (_pullPointer is not { } pointer) { FinishPull(_pullProgress>=CommitPoint); return; }
            if (IslandHome.PointerCaptures?.Any(p=>p.PointerId==pointer.PointerId)!=true) EndHomePointer();
            else if (Environment.TickCount64-_lastPullMove>6000) CancelHomePull();
        };
        _pullSettle.Tick+=(_,_)=>{
            var now=Environment.TickCount64;
            if (_wheelTracking)
            {
                // Coalesce high-frequency wheel packets into a continuous response.
                // Momentum packets must never extend the release deadline.
                var dt=Math.Clamp(now-_pullTick,1,50);
                _pullTick=now;
                _wheelShown+=(_wheelTarget-_wheelShown)*(1-Math.Exp(-dt/35d));
                DrawPull(_wheelShown);
                if (!_wheelTracking) return;
                if ((_wheelCrossed!=0 && now-_wheelCrossed>=58) || now-_lastPullMove>=78)
                    FinishPull(_wheelTarget>=CommitPoint);
                return;
            }
            var t=Math.Clamp((now-_pullTick)/(_pullCommit?112d:175d),0,1);
            if (_pullCommit)
                DrawPull(_pullStart+(1-_pullStart)*t, t);
            else DrawPull(_pullStart*Math.Pow(1-t,3));
            if (t<1 || _pullFrame==null) return;
            _pullSettle.Stop();
            if (!_pullCommit || !CanPull) { ResetPull(); return; }
            _pullHandoff=true;
            try
            {
                if (Owner?.Park(this,afterHide:ResetPull)!=true) ResetPull();
            }
            catch { ResetPull(); throw; }
        };
        IslandHome.Unloaded+=(_,_)=>ResetPull();
        LayoutRoot.PreviewKeyDown+=(_,e)=>{
            if (e.Key!=Windows.System.VirtualKey.Escape || _pullFrame==null) return;
            CancelHomePull();
            e.Handled=true;
        };
    }

    internal void TrackHomeDistance(double dy)
    {
        if (_pullFrame==null && dy<7) return;
        DrawPull(Math.Clamp((dy-7)/110,0,1));
    }

    private bool _wheelTracking;
    private double _wheelTarget,_wheelShown;
    private long _wheelCrossed;
    internal void WheelHomePull(int delta)
    {
        if (!_wheelTracking)
        {
            if (delta<=0 || _pullHandoff || _pullSettle.IsEnabled || !CanPull) return;
            _pullTick=Environment.TickCount64;
            _wheelTarget=_wheelShown=_pullProgress;
            _wheelTracking=true;
            _pullSettle.Start();
        }
        _lastPullMove=Environment.TickCount64;
        _wheelTarget=Math.Clamp(_wheelTarget+delta/300d,0,1);
        if (_wheelTarget<CommitPoint) _wheelCrossed=0;
        else if (_wheelCrossed==0) _wheelCrossed=_lastPullMove;
    }

    // A native WM_POINTERUP may arrive without a XAML PointerReleased. Reconcile
    // after the routed event so the last position and any cancellation win.
    internal void QueueHomeRelease(uint id)
    {
        if (_pullPointer?.PointerId!=id) return;
        var generation=_pullGeneration;
        DispatcherQueue.TryEnqueue(()=>{
            if (_pullGeneration==generation && _pullPointer?.PointerId==id) EndHomePointer();
        });
    }

    private void ReleaseHomeCapture()
    {
        var pointer=_pullPointer;
        _pullPointer=null;
        ++_pullGeneration;
        _pullIdle.Stop();
        if (pointer!=null && IslandHome.PointerCaptures?.Any(p=>p.PointerId==pointer.PointerId)==true)
            IslandHome.ReleasePointerCapture(pointer);
    }

    internal void EndHomePointer()
    {
        ReleaseHomeCapture();
        if (_pullFrame==null) return;
        _ignoreHomeTap=Environment.TickCount64+350;
        FinishPull(_pullProgress>=CommitPoint);
    }

    internal void CancelHomePull()
    {
        if (_pullHandoff) return;
        if (_pullFrame!=null) _ignoreHomeTap=Environment.TickCount64+350;
        ResetPull();
    }

    internal bool HomePullReleased => _pullPointer==null && _pullSettle.IsEnabled;
    internal bool HasHomePull => _pullFrame!=null;
    internal double HomePullScale => _pullTransform.ScaleX;
    private void DrawPull(double progress,double release=0)
    {
        if (!CanPull || VideoStage.ActualWidth<=0 || VideoStage.ActualHeight<=0) { ResetPull(); return; }
        if (_pullFrame==null)
        {
            _priorStageTransform=VideoStage.RenderTransform;
            _priorStageRadius=VideoStage.CornerRadius;
            _priorStageBackground=VideoStageHost.Background;
            VideoStageHost.Background=IslandMotion.Ink("BiliAppBackgroundBrush");
            VideoStage.RenderTransform=_pullTransform;
            _pullFrame=new Border { IsHitTestVisible=false,Height=5,CornerRadius=new CornerRadius(3),
                Background=IslandMotion.Ink("BiliAccentBrush") };
            IslandGhost.Children.Add(_pullFrame);
        }
        _pullProgress=progress;
        var w=VideoStage.ActualWidth;
        var h=VideoStage.ActualHeight;
        var p=progress*(1.22-.22*progress);
        var lift=release*release*(2-release);
        var scale=1-.28*p-.32*lift;
        _pullTransform.CenterX=w*.5;
        _pullTransform.CenterY=h*.5;
        _pullTransform.ScaleX=_pullTransform.ScaleY=scale;
        _pullTransform.TranslateX=-w*(.032*p+.21*lift);
        _pullTransform.TranslateY=Math.Min(42,h*.09)*p-Math.Min(130,h*.20)*lift;
        VideoStage.CornerRadius=new CornerRadius(_priorStageRadius.TopLeft+(32-_priorStageRadius.TopLeft)*p+40*lift);
        var home=IslandHome.TransformToVisual(IslandGhost).TransformPoint(new Point(IslandHome.ActualWidth*.5,IslandHome.ActualHeight));
        var edge=VideoStage.TransformToVisual(IslandGhost).TransformPoint(new Point(w*.5,0));
        _pullFrame.Width=22+26*Math.Sin(Math.PI*progress);
        Canvas.SetLeft(_pullFrame,home.X+(edge.X-home.X)*p-_pullFrame.Width*.5);
        Canvas.SetTop(_pullFrame,home.Y+(edge.Y-12-home.Y)*p);
        _pullFrame.Opacity=Math.Min(1,progress*8)*(1-Math.Pow(progress,5));
        var text=progress>=CommitPoint ? "松手收岛" : "下拉收岛";
        if (IslandHomeText.Text!=text) IslandHomeText.Text=text;
    }

    private void FinishPull(bool commit)
    {
        _pullIdle.Stop();
        if (_pullFrame==null) { ResetPull(); return; }
        _wheelTracking=false;
        _wheelCrossed=0;
        _pullStart=_pullProgress;
        _pullCommit=commit;
        _pullTick=Environment.TickCount64;
        _pullSettle.Start();
    }

    private void ResetPull()
    {
        ReleaseHomeCapture();
        _pullSettle.Stop();
        _wheelTracking=false;
        _wheelCrossed=0;
        _pullHandoff=false;
        _pullProgress=0;
        if (_pullFrame==null) return;
        IslandGhost.Children.Remove(_pullFrame);
        _pullFrame=null;
        VideoStage.RenderTransform=_priorStageTransform;
        VideoStage.CornerRadius=_priorStageRadius;
        VideoStageHost.Background=_priorStageBackground;
        _pullTransform.ScaleX=_pullTransform.ScaleY=1;
        _pullTransform.TranslateX=_pullTransform.TranslateY=0;
        IslandHomeText.Text="主界面";
    }
}
