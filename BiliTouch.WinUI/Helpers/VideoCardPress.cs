using System;
using System.Linq;
using BiliTouch.WinUI.Helpers.Touch;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers;

internal enum CardMotion { Pending, Scroll, Drag, Menu, Tap }

internal sealed class VideoCardPress
{
    internal const int HoldMs=280;
    internal static CardMotion Resolve(long elapsed, double distance, bool released)
    {
        if (distance>=7) return elapsed>=HoldMs ? CardMotion.Drag : CardMotion.Scroll;
        if (!released) return CardMotion.Pending;
        return elapsed>=HoldMs ? CardMotion.Menu : CardMotion.Tap;
    }

    private readonly FrameworkElement _source;
    private readonly FrameworkElement _anchor;
    private readonly Func<IslandTask?> _get;
    private readonly Action<FrameworkElement,Point?> _show;
    private readonly Func<DependencyObject?,bool>? _ignore;
    private readonly DispatcherTimer _timer=new() { Interval=TimeSpan.FromMilliseconds(HoldMs) };
    private Pointer? _pointer;
    private Point _origin;
    private long _down, _suppressUntil;
    private bool _captured, _dragging;
    private MainWindow? _owner;
    internal bool Suppress => _captured || _dragging || Environment.TickCount64<_suppressUntil ||
        (_pointer!=null && Environment.TickCount64-_down>=HoldMs);

    internal VideoCardPress(FrameworkElement source, FrameworkElement anchor, Func<IslandTask?> get,
        Action<FrameworkElement,Point?> show, Func<DependencyObject?,bool>? ignore)
    {
        _source=source;
        _anchor=anchor;
        _get=get;
        _show=show;
        _ignore=ignore;
        source.IsHoldingEnabled=true;
        source.IsRightTapEnabled=true;
        source.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler(Down),true);
        source.AddHandler(UIElement.PointerMovedEvent,new PointerEventHandler(Move),true);
        source.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler(Up),true);
        source.PointerCanceled+=Lost;
        source.PointerCaptureLost+=Lost;
        source.PointerExited+=(_,e)=>{
            if (Matches(e) && !_captured && e.Pointer.PointerDeviceType==PointerDeviceType.Mouse) Cancel();
        };
        source.Unloaded+=(_,_)=>Cancel();
        _timer.Tick+=(_,_)=>{ _timer.Stop(); Arm(); };
        // Holding is raised before release. Only Up decides between dragging and a menu.
        source.Holding+=(_,e)=>{ if (_pointer!=null || Suppress) e.Handled=true; };
        source.RightTapped+=(_,e)=>{
            if (_ignore?.Invoke(e.OriginalSource as DependencyObject)==true) return;
            e.Handled=true;
            if (e.PointerDeviceType==PointerDeviceType.Touch || _pointer!=null || Suppress || _anchor.XamlRoot==null) return;
            _show(_anchor,e.GetPosition(_anchor));
        };
    }

    private bool Matches(PointerRoutedEventArgs e)=>_pointer?.PointerId==e.Pointer.PointerId;
    private void Down(object sender,PointerRoutedEventArgs e)
    {
        if (_pointer!=null) { Cancel(); return; }
        var pt=e.GetCurrentPoint(null);
        if (!pt.IsInContact || pt.Properties.IsRightButtonPressed ||
            (e.Pointer.PointerDeviceType==PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) ||
            _ignore?.Invoke(e.OriginalSource as DependencyObject)==true) return;
        for (var d=e.OriginalSource as DependencyObject; d!=null && d!=_source; d=VisualTreeHelper.GetParent(d))
            if (d is ButtonBase or Slider or TextBox) return;
        _suppressUntil=0;
        _pointer=e.Pointer;
        _down=Environment.TickCount64;
        _origin=pt.Position;
        _timer.Start();
    }

    private void Arm()
    {
        if (_pointer==null || _captured || !_source.IsLoaded) return;
        if (WinUiHorizontalSwipe.AnyTouchHorizontalActive) { Cancel(); return; }
        if (_pointer.PointerDeviceType!=PointerDeviceType.Mouse)
        {
            // Leave normal scrolling alone until the press has stayed still.
            for (var d=VisualTreeHelper.GetParent(_source);d!=null;d=VisualTreeHelper.GetParent(d))
                if (d is ScrollViewer scroll)
                {
                    try { scroll.CancelDirectManipulations(); }
                    catch (System.Runtime.InteropServices.COMException) { Cancel(); return; }
                }
        }
        if (_pointer!=null)
            _captured=_source.PointerCaptures?.Any(p=>p.PointerId==_pointer.PointerId)==true || _source.CapturePointer(_pointer);
    }

    private CardMotion Motion(PointerRoutedEventArgs e,bool released)
    {
        if (_dragging) return CardMotion.Drag;
        var p=e.GetCurrentPoint(null).Position;
        double x=p.X-_origin.X,y=p.Y-_origin.Y;
        return Resolve(Environment.TickCount64-_down,Math.Sqrt(x*x+y*y),released);
    }

    private void Move(object sender,PointerRoutedEventArgs e)
    {
        if (!Matches(e)) return;
        if (!e.GetCurrentPoint(null).IsInContact) { Cancel(); return; }
        var motion=Motion(e,false);
        if (motion==CardMotion.Scroll) { Cancel(); return; }
        if (motion!=CardMotion.Drag) return;
        e.Handled=true;
        if (!_dragging)
        {
            Arm();
            _suppressUntil=Environment.TickCount64+600;
            if (!_captured || _get() is not { } task || WinUiSeamlessTransition.MainWindow is not MainWindow owner ||
                owner.Content.XamlRoot!=_source.XamlRoot) { Cancel(); return; }
            _owner=owner;
            _dragging=true;
            owner.BeginDrag(task,null,Cancel);
        }
        _owner?.MoveDrag(e);
    }

    private void Up(object sender,PointerRoutedEventArgs e)
    {
        if (!Matches(e)) return;
        var motion=Motion(e,true);
        Action? apply=null;
        if (motion==CardMotion.Drag && _dragging && _owner!=null)
        {
            _owner.MoveDrag(e);
            apply=_owner.DropAction();
        }
        else if (motion==CardMotion.Menu && _anchor.XamlRoot!=null && !WinUiHorizontalSwipe.ShouldSuppressTap)
        {
            var pos=e.GetCurrentPoint(_anchor).Position;
            apply=()=>{ if (_anchor.XamlRoot!=null) _show(_anchor,pos); };
        }
        if (motion is CardMotion.Menu or CardMotion.Drag)
        {
            _suppressUntil=Environment.TickCount64+600;
            e.Handled=true;
        }
        Cancel();
        if (apply!=null) _source.DispatcherQueue.TryEnqueue(()=>apply());
    }

    private void Lost(object sender,PointerRoutedEventArgs e) { if (Matches(e)) Cancel(); }
    private void Cancel()
    {
        _timer.Stop();
        var pointer=_pointer;
        _pointer=null;
        if (_captured || _dragging) _suppressUntil=Environment.TickCount64+600;
        if (_dragging) _owner?.EndDrag();
        _owner=null;
        _dragging=false;
        if (_captured && pointer!=null) _source.ReleasePointerCapture(pointer);
        _captured=false;
    }
}
