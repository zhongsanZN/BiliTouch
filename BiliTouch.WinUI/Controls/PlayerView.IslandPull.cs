using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    private Border? _pullFrame;
    private double _pullProgress;
    private uint? _pullPointer;
    private bool _pullDragged;
    private long _ignoreHomeTap;
    private readonly DispatcherTimer _pullIdle=new() { Interval=TimeSpan.FromMilliseconds(115) };
    private readonly DispatcherTimer _pullSettle=new() { Interval=TimeSpan.FromMilliseconds(9) };
    private bool _pullCommit;
    private double _pullStart;
    private long _pullTick;
    private bool CanPull => !_disposed && !_embeddedMode && !_isPip && !_isFullscreen && Owner?.CanPullHome(this)==true;

    private void SetupHomePull()
    {
        double startY=0;
        IslandHome.ManipulationMode=Microsoft.UI.Xaml.Input.ManipulationModes.None;
        IslandHome.PointerPressed+=(_,e)=>{
            if (!CanPull || _pullPointer!=null || _pullSettle.IsEnabled || _pullIdle.IsEnabled) return;
            var pt=e.GetCurrentPoint(IslandGhost);
            if (pt.Properties.IsRightButtonPressed || !pt.IsInContact || !IslandHome.CapturePointer(e.Pointer)) return;
            _pullPointer=e.Pointer.PointerId;
            _pullDragged=false;
            startY=pt.Position.Y;
            e.Handled=true;
        };
        IslandHome.PointerMoved+=(_,e)=>{
            if (_pullPointer!=e.Pointer.PointerId) return;
            var dy=e.GetCurrentPoint(IslandGhost).Position.Y-startY;
            if (!_pullDragged && dy<7) return;
            _pullDragged=true;
            DrawPull(Math.Clamp((dy-7)/110,0,1));
            e.Handled=true;
        };
        IslandHome.PointerReleased+=(_,e)=>{
            if (_pullPointer!=e.Pointer.PointerId) return;
            _pullPointer=null;
            IslandHome.ReleasePointerCapture(e.Pointer);
            if (!_pullDragged) return;
            _ignoreHomeTap=Environment.TickCount64+350;
            FinishPull(_pullProgress>=.56);
            e.Handled=true;
        };
        IslandHome.PointerCaptureLost+=(_,e)=>{
            if (_pullPointer!=e.Pointer.PointerId) return;
            _pullPointer=null;
            FinishPull(false);
        };
        IslandHome.PointerWheelChanged+=(_,e)=>{
            var props=e.GetCurrentPoint(IslandHome).Properties;
            if (props.IsHorizontalMouseWheel || _pullPointer!=null || _pullSettle.IsEnabled || !CanPull) return;
            if (props.MouseWheelDelta>=0 && _pullFrame==null) return;
            DrawPull(Math.Clamp(_pullProgress-props.MouseWheelDelta/300d,0,1));
            _pullIdle.Stop();
            _pullIdle.Start();
            e.Handled=true;
        };
        _pullIdle.Tick+=(_,_)=>FinishPull(_pullProgress>=.56);
        _pullSettle.Tick+=(_,_)=>{
            var t=Math.Clamp((Environment.TickCount64-_pullTick)/(_pullCommit?145d:185d),0,1);
            DrawPull(_pullStart+((_pullCommit?1:0)-_pullStart)*(1-Math.Pow(1-t,3)));
            if (t<1) return;
            _pullSettle.Stop();
            if (_pullCommit && CanPull) Owner?.Park(this);
            ResetPull();
        };
        IslandHome.Unloaded+=(_,_)=>ResetPull();
        LayoutRoot.PreviewKeyDown+=(_,e)=>{
            if (e.Key!=Windows.System.VirtualKey.Escape || _pullFrame==null) return;
            ResetPull();
            e.Handled=true;
        };
    }

    internal void DrawPull(double progress)
    {
        if (!CanPull || VideoStageHost.ActualWidth<=0 || VideoStageHost.ActualHeight<=0) { ResetPull(); return; }
        if (_pullFrame==null)
        {
            _pullFrame=new Border { IsHitTestVisible=false,BorderBrush=IslandMotion.Ink("BiliAccentBrush"),
                BorderThickness=new Thickness(2),Background=IslandMotion.Ink("BiliAccentSoftFillBrush") };
            IslandGhost.Children.Add(_pullFrame);
        }
        _pullProgress=progress;
        var start=IslandHome.TransformToVisual(IslandGhost).TransformBounds(new Rect(0,0,IslandHome.ActualWidth,IslandHome.ActualHeight));
        var end=VideoStageHost.TransformToVisual(IslandGhost).TransformBounds(new Rect(0,0,VideoStageHost.ActualWidth,VideoStageHost.ActualHeight));
        // The lower edge leads. The shoulders spread, then the top catches the stage.
        static double Ease(double v) => v*v*(3-2*v);
        static double Lerp(double a,double b,double v) => a+(b-a)*v;
        var spread=Ease(Math.Min(1,progress*1.16));
        var top=Lerp(start.Top,end.Top,Ease(progress));
        var bottom=Lerp(start.Bottom,end.Bottom,1-Math.Pow(1-progress,2));
        Canvas.SetLeft(_pullFrame,Lerp(start.Left,end.Left,spread));
        Canvas.SetTop(_pullFrame,top);
        _pullFrame.Width=Lerp(start.Width,end.Width,spread);
        _pullFrame.Height=Math.Max(1,bottom-top);
        _pullFrame.CornerRadius=new CornerRadius(15+22*Math.Sin(Math.PI*progress));
        _pullFrame.Opacity=Math.Min(1,progress*6);
        IslandHomeText.Text=progress>=.56 ? "松手收岛" : "下拉收岛";
    }

    internal void FinishPull(bool commit)
    {
        _pullIdle.Stop();
        if (_pullFrame==null) return;
        _pullStart=_pullProgress;
        _pullCommit=commit;
        _pullTick=Environment.TickCount64;
        _pullSettle.Start();
    }

    private void ResetPull()
    {
        _pullIdle.Stop();
        _pullSettle.Stop();
        _pullPointer=null;
        _pullProgress=0;
        if (_pullFrame!=null) IslandGhost.Children.Remove(_pullFrame);
        _pullFrame=null;
        IslandHomeText.Text="主界面";
    }
}
