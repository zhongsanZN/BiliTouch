using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.AppWindows;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using static BiliTouch.WinUI.IslandMotion;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private readonly List<IslandTask> _islands = new(3);
    private IslandTask? _activeIsland;
    private readonly Canvas _ghostLayer = new();
    private PlayerView? ForegroundPlayer => _playerWindow is { IsReusableHidden:false } w ? w.IslandPlayer : null;
    internal bool HasAudioLock(PlayerView player) => (_activeIsland?.AudioLocked==true && ForegroundPlayer==player)
        || _islands.Any(t=>t.AudioLocked && t.Window?.IslandPlayer==player);

    private void ToggleAudioLock(IslandTask task)
    {
        if (!_islands.Contains(task)) return;
        task.AudioLocked=!task.AudioLocked;
        _refreshPeek?.Invoke();
    }

    internal bool BackgroundMusic(PlayerView except) => !HasAudioLock(except) &&
        _islands.Any(t => !t.AudioLocked && t.Playing && t.Window?.IslandPlayer is { Listening:true } p && p != except);

    internal PlayerView? Music => _islands.FirstOrDefault(t => t.Playing && t.Window?.IslandPlayer.Listening == true)?.Window?.IslandPlayer;
    internal void UpdateProgress(PlayerView player)
    {
        if (_drag != null || !_islands.Any(t => t.Window?.IslandPlayer == player)) return;
        if (_previewPlayer==player) _refreshPeek?.Invoke();
        void Update(IEnumerable<Border> tiles)
        {
            foreach (var tile in tiles)
                if (tile.Tag is IslandTask t && t.Window?.IslandPlayer == player &&
                    ((Grid)tile.Child).Children.LastOrDefault() is Border { Tag: "island-progress" } line)
                    line.Width = Math.Max(0,tile.Width - 24)*player.IslandProgress;
        }
        Update(IslandRail.Children.OfType<Border>());
        if (ForegroundPlayer is { } p) Update(p.Targets);
    }
    private void InitIslands()
    {
        Canvas.SetZIndex(_ghostLayer, 1000);
        RootGrid.Children.Add(_ghostLayer);
        Grid.SetColumnSpan(_ghostLayer, 10);
        Grid.SetRowSpan(_ghostLayer, 10);
        RootGrid.Unloaded += (_,_) => { _cancel?.Invoke(); StopCarry(); };
        NavRailHost.SizeChanged += (_,_) => FitRail();
        RailBrand.SizeChanged += (_,_) => FitRail();
        SidebarActions.SizeChanged += (_,_) => FitRail();
        IslandLane.SizeChanged += (_,_) => FitRail();
        NavRail.SizeChanged += (_,_) => FitRail();
        RootGrid.Loaded += (_,_) => FitRail();
        Attach(NavHome, () => new IslandTask("nav:首页","首页") { Page=IslandPage.Home,Navigate=()=>SelectNav(0) });
        Attach(NavMine, () => new IslandTask("nav:我的","我的") { Page=IslandPage.Mine,Navigate=()=>SelectNav(2) });
        Attach(PinFav, () => new IslandTask("mine:2:0","我的收藏") { Page=IslandPage.Favorite,Navigate=()=>OnLibraryShortcut(PinFav,new RoutedEventArgs()) });
        Attach(PinLater, () => new IslandTask("mine:3:0","稍后再看") { Page=IslandPage.Later,Special=3,Navigate=()=>OnLibraryShortcut(PinLater,new RoutedEventArgs()) });
        AttachPage(NavFollow, "动态", () => SelectNav(1));
        AttachPage(NavSettings, "设置", () => SelectNav(3));
        AttachPage(SidebarMessages, "消息", OpenMessagesPage);
        void AttachPage(FrameworkElement el, string title, Action action) =>
            Attach(el, () => new IslandTask("nav:"+title, title) { Navigate=action, Page=el==NavFollow ?
                    IslandPage.Dynamic : el==NavSettings ? IslandPage.Settings : IslandPage.Messages });
    }
    internal IslandTask SearchTask(string? text)
    {
        string query = text?.Trim() ?? "";
        return new IslandTask("search:" + query, query.Length == 0 ? "搜索" : "搜索 · " + query)
        {
            Page = IslandPage.Search,
            Navigate = () =>
            {
                if (query.Length > 0) OpenSearchPage(query);
                else { SelectNav(0); _homePage.FocusIslandSearch(); }
            }
        };
    }
    private int _themeRevision;
    private sealed record TileState(int Revision, bool Locked, bool Playing, bool Muted, bool Live);
    private double _height = 32;
    private void FitRail()
    {
        if (NavRail.ActualHeight<1 || IslandLane.ActualWidth<1 || NavRailHost.ActualHeight<1) return;
        // Keep all four nav buttons and the footer accessible at high software scale.
        var footer=SidebarActions.ActualHeight+SidebarActions.Margin.Top+SidebarActions.Margin.Bottom;
        var minimum=RailBrand.ActualHeight+96+NavRailHost.ActualHeight+footer+2;
        RailScaleHost.ScaleFactor=Math.Min(1,NavRail.ActualHeight/minimum);
        // The lane starts below all skin shortcuts. Reserve all three positions even
        // when empty so picking up a card never shifts the existing targets.
        var gaps=2*IslandRail.Spacing;
        _height=Math.Clamp(Math.Floor((IslandLane.ActualHeight-gaps-12)/3),24,36);
        // Leave room for the 1.09x drop animation on every edge of the stack.
        IslandRail.Height=3*_height+gaps+IslandRail.Padding.Top+IslandRail.Padding.Bottom;
        if (_drag!=null && _from==null)
        {
            foreach (var tile in IslandRail.Children.OfType<Border>())
            {
                tile.Height=_height;
                tile.Width=RailTileWidth;
                tile.CornerRadius=new(_height/2);
            }
        }
        else RenderIslands();
    }
    private double RailTileWidth => Math.Max(42,NavRail.ActualWidth-14);
    internal void RenderIslands()
    {
        if (_drag != null) return;
        if (_peek?.Tag is IslandTask showing && (_previewPlayer!=null || _touchPeek) && _islands.Contains(showing)
            && _peekTheme==_themeRevision && _peek.Parent==(_peekTop ? ForegroundPlayer?.Ghost : _ghostLayer))
            _refreshPeek?.Invoke();
        else HidePeek();
        SyncSlots(IslandRail,0,_islands.Count,false);
        int previous=-1;
        for (int i=0;i<_islands.Count;i++)
        {
            int pos=RailPosition(i,previous);
            ((Border)IslandRail.Children[i]).Margin=new Thickness(0,(pos-previous-1)*(_height+IslandRail.Spacing),0,0);
            previous=pos;
        }
        if (ForegroundPlayer is { } p) RenderTop(p);
    }
    internal void RenderTop(PlayerView p)
    {
        SyncSlots(p.LeftSlot,0,_islands.Count>0 ? 1 : 0,true);
        SyncSlots(p.RightSlot,1,_islands.Count>1 ? 1 : 0,true);
        if (_playerWindow?.IslandPlayer == p) _playerWindow.UpdateDragRects();
    }
    // Keep page visuals on their original XamlRoot. Weak keys let both the panel and
    // the task be collected after a close. Video meters are never cached here.
    private readonly ConditionalWeakTable<Panel,ConditionalWeakTable<IslandTask,Border>> _pageSlots=new();
    private Border SlotTile(Panel panel,IslandTask task,bool top,double width,double height)
    {
        if (task.Page==IslandPage.None) return MakeTile(task,top);
        var cache=_pageSlots.GetOrCreateValue(panel);
        if (cache.TryGetValue(task,out var old))
        {
            if (old.Parent==null && old.Width==width && old.Height==height &&
                old.Child is Grid { Tag:TileState state } && state.Revision==_themeRevision && state.Locked==task.Locked)
            {
                old.Opacity=1;
                var visual=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(old);
                visual.StopAnimation("Scale");
                visual.Scale=System.Numerics.Vector3.One;
                return old;
            }
            cache.Remove(task);
        }
        var tile=MakeTile(task,top);
        cache.Add(task,tile);
        return tile;
    }
    private void SyncSlots(Panel panel,int start,int count,bool top)
    {
        var children=panel.Children;
        while (children.Count>count) children.RemoveAt(children.Count-1);
        for (var i=0;i<count;++i)
        {
            var t=_islands[start+i];
            var w=top ? 76 : RailTileWidth;
            var h=top ? 30 : _height;
            if (i<children.Count && children[i] is Border { Child: Grid { Tag: TileState state } } b
                && b.Tag==t && w==b.Width && h==b.Height && state.Revision==_themeRevision
                && state.Locked==t.Locked && state.Playing==t.Playing && state.Live==(t.Window!=null)
                && state.Muted==(t.Window?.IslandPlayer.IslandMuted==true)) continue;
            if (i<children.Count) children.RemoveAt(i);
            children.Insert(i,SlotTile(panel,t,top,w,h));
        }
    }
    private Border? _peek;
    private Border? _pageAnchor;
    private bool _closingInline;
    private static void AnimatePageWidth(Border panel,double width,bool opening)
    {
        var v=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(panel);
        var c=v.Compositor;
        var clip=c.CreateRectangleClip();
        clip.Bottom=(float)panel.Height;
        clip.Right=(float)panel.Width;
        clip.TopLeftRadius=clip.TopRightRadius=clip.BottomLeftRadius=clip.BottomRightRadius=new((float)panel.Height/2);
        v.Clip=clip;
        var grow=c.CreateScalarKeyFrameAnimation();
        grow.InsertKeyFrame(0,(float)(opening ? width : panel.Width));
        grow.InsertKeyFrame(1,(float)(opening ? panel.Width : width),
            c.CreateCubicBezierEasingFunction(new(.2f,.85f),new(.25f,1)));
        grow.Duration=TimeSpan.FromMilliseconds(opening ? 210 : 145);
        clip.StartAnimation("Right",grow);
    }
    private PlayerView? _previewPlayer;
    private int _peekGen;
    private bool _touchPeek;
    private FrameworkElement? _dismissRoot;
    private PointerEventHandler? _dismissHandler;
    private void DismissOutsidePeek(object sender,PointerRoutedEventArgs e)
    {
        if (!_touchPeek || _peek==null) return;
        for (var node=e.OriginalSource as DependencyObject;node!=null;node=VisualTreeHelper.GetParent(node))
            if (node==_peek || node is Border tile && tile.Tag==_peek.Tag) return;
        HidePeek();
    }
    private void HoldTouchPeek()
    {
        if (_peek==null || _touchPeek) return;
        ++_peekGen;
        _touchPeek=true;
        _dismissRoot=_peekTop ? ForegroundPlayer?.IslandRoot : RootGrid;
        _dismissRoot?.AddHandler(UIElement.PointerPressedEvent,_dismissHandler??=new PointerEventHandler(DismissOutsidePeek),true);
    }
    private void HidePeek()
    {
        ++_peekGen;
        _dismissRoot?.RemoveHandler(UIElement.PointerPressedEvent,_dismissHandler!);
        _dismissRoot=null;
        _touchPeek=false;
        if (_pageAnchor!=null) _pageAnchor.Opacity=1;
        _pageAnchor=null;
        _closingInline=false;
        _refreshPeek=null;
        _previewPlayer?.PreviewIsland(false);
        _previewPlayer=null;
        if (_peek?.Parent is Canvas host) host.Children.Remove(_peek);
        _peek = null;
    }
    private async void LeavePeek()
    {
        if (_touchPeek) return;
        int gen = ++_peekGen;
        await Task.Delay(165);
        if (gen!=_peekGen) return;
        if (_pageAnchor!=null && _peek!=null)
        {
            _closingInline=true;
            AnimatePageWidth(_peek,_pageAnchor.Width,false);
            await Task.Delay(145);
        }
        if (gen == _peekGen) HidePeek();
    }
    private async void ShowPeek(Border b, IslandTask task, bool top, bool immediate=false)
    {
        if (_peek?.Tag==task && _peekTop==top && _pageAnchor==null)
        {
            ++_peekGen; // Returning from the controls cancels their pending dismissal.
            return;
        }
        HidePeek();
        int gen = _peekGen;
        if (!immediate) await Task.Delay(650);
        if (gen != _peekGen || !b.IsLoaded || _drag != null || !_islands.Contains(task)) return;
        var layer = top ? ForegroundPlayer?.Ghost : _ghostLayer;
        if (layer == null || layer.XamlRoot != b.XamlRoot) return;
        _previewPlayer=task.Window?.IslandPlayer;
        _previewPlayer?.PreviewIsland(true);
        var origin = b.TransformToVisual(layer).TransformPoint(default);
        var peek=CreateIslandPeek(task,b,top);
        bool inline=task.Page!=IslandPage.None && !top;
        peek.PointerEntered += (_,e)=>{
            if (e.Pointer.PointerDeviceType!=Microsoft.UI.Input.PointerDeviceType.Mouse) HoldTouchPeek();
            ++_peekGen;
            if (inline && _closingInline)
            {
                _closingInline=false;
                Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(peek).Clip=null;
            }
        };
        peek.PointerExited += (_,e)=> { if (_peek==peek && e.Pointer.PointerDeviceType==Microsoft.UI.Input.PointerDeviceType.Mouse) LeavePeek(); };
        var left=top ? origin.X+(b.ActualWidth-peek.Width)/2 : origin.X+b.ActualWidth+5;
        var y=top ? origin.Y+b.Height+4 : origin.Y-22;
        if (inline)
        {
            left=origin.X;
            y=origin.Y+(b.Height-peek.Height)/2;
            AttachIslandMenu(peek,b,task,false);
        }
        Canvas.SetLeft(peek,Math.Clamp(left,4,Math.Max(4,layer.ActualWidth-peek.Width-4)));
        Canvas.SetTop(peek,Math.Clamp(y,4,Math.Max(4,layer.ActualHeight-peek.Height-4)));
        _peek = peek;
        layer.Children.Add(peek);
        if (inline)
        {
            _pageAnchor=b;
            b.Opacity=0;
            AnimatePageWidth(peek,b.Width,true);
        }
        else Spring(peek,1,.94f);
    }
    private Border MakeTile(IslandTask task, bool top)
    {
        var b = TaskTile(task,top ? 76 : RailTileWidth,top ? 30 : _height);
        b.Tag = task;
        ((Grid)b.Child).Tag = new TileState(_themeRevision,task.Locked,task.Playing,
            task.Window?.IslandPlayer.IslandMuted==true,task.Window!=null);
        b.PointerEntered += (_,e) =>
        {
            if (_drag!=null || _touchPeek || e.Pointer.PointerDeviceType!=Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            Spring(b,1.06f);
            if (top || task.Page==IslandPage.None) ShowPeek(b,task,top);
        };
        b.PointerExited += (_,e) =>
        {
            if (e.Pointer.PointerDeviceType!=Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            Spring(b,1);
            if (_pageAnchor!=b && (_peek==null || _peek.Tag==task)) LeavePeek();
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b,task.Title);
        b.PointerPressed += (_,e) =>
        {
            if (e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) ++_peekGen;
        };
        b.Tapped += (_,e) =>
        {
            e.Handled=true;
            ToggleTile(task,b,top);
            if (e.PointerDeviceType!=Microsoft.UI.Input.PointerDeviceType.Mouse && _peek?.Tag==task) HoldTouchPeek();
        };
        if (task.Page==IslandPage.None)
            b.DoubleTapped += (_,e) =>
            {
                e.Handled=true;
                OpenVideoTile(task,b,top);
            };
        AttachIslandMenu(b,b,task,top);
        return b;
    }
    private void OpenVideoTile(IslandTask task,Border tile,bool top)
    {
        if (_drag==null && task.Page==IslandPage.None) OpenTask(task,tile,top);
    }
    private void ToggleTile(IslandTask task,Border tile,bool top)
    {
        if (_peek?.Tag==task) HidePeek();
        else ExpandTile(task,tile,top);
    }

    private void ExpandTile(IslandTask task,Border tile,bool top)
    {
        if (_drag!=null || !_islands.Contains(task) || _peek?.Tag==task) return;
        ShowPeek(tile,task,top,true);
    }
    private void AttachIslandMenu(Border target,Border b,IslandTask task,bool top)
    {
        target.PointerPressed += (_,e) =>
        {
            if (!e.GetCurrentPoint(target).Properties.IsMiddleButtonPressed) return;
            e.Handled = true;
            HidePeek();
            RemoveTask(task);
        };
        target.RightTapped += (_,e) =>
        {
            e.Handled = true;
            HidePeek();
            var menu = new MenuFlyout();
            void Add(string name, Action action)
            {
                var item = new MenuFlyoutItem { Text = name };
                item.Click += (_,_) => { if (_islands.Contains(task)) action(); };
                menu.Items.Add(item);
            }
            Add(task.Locked ? "解除锁定" : "锁定任务", () => { task.Locked = !task.Locked; RenderIslands(); });
            if (task.Window is { } win)
            {
                Add(task.Playing ? "暂停" : "继续播放", () => win.IslandPlayer.ToggleIslandPlayback());
                if (!top) Add("打开小窗", () => { OpenTask(task,b,false,true); });
            }
            if (!task.Locked) Add("关闭任务", () => RemoveTask(task));
            menu.ShowAt(b);
        };
    }
    private void RemoveTask(IslandTask task)
    {
        if (task.Locked) { ShowToast("请先解除任务锁定"); return; }
        if (_islands.Remove(task)) task.Window?.ForceCloseImmediately();
        RenderIslands();
    }
    private bool Reserve(string key)
    {
        var same = _islands.Find(t => t.Key == key && t.Navigate == null);
        if (same?.Window != null)
        {
            OpenTask(same,(Border)IslandRail.Children[_islands.IndexOf(same)],false);
            return false;
        }
        if ((_activeIsland?.Locked == true || _activeIsland?.AudioLocked==true) && ForegroundPlayer != null) Park(ForegroundPlayer,false);
        _activeSlot=same==null ? -1 : _islands.IndexOf(same);
        if (same != null) _islands.Remove(same);
        if (_islands.Count >= 3)
        {
            var victim = IslandPolicy.Victim(_islands);
            if (victim == null) { ShowToast("三个任务均受保护，请先解锁或暂停一个任务"); return false; }
            RemoveTask(victim);
            ShowToast("已替换「" + victim.Title + "」");
        }
        // Rejected opens must not pause a protected task.
        foreach (var t in _islands) t.Window?.IslandPlayer.YieldIslandBandwidth();
        if (key.Length!=0) ForegroundPlayer?.YieldIslandBandwidth();
        _activeIsland = same;
        RenderIslands();
        return true;
    }
    private int _activeSlot=-1;
    private bool IslandTransitionBusy => WinUiSeamlessTransition.IsEntryMorphRunning || WinUiSeamlessTransition.IsReturnMorphRunning;
    internal bool CanPullHome(PlayerView player) => !IsTabletPortrait && ForegroundPlayer==player && !IslandTransitionBusy && _drag==null && _islands.Count<3;
    internal bool ReturnIslandHome(PlayerView player)
    {
        if (ForegroundPlayer!=player || IslandTransitionBusy) return true;
        if (_activeIsland==null) return false;
        Park(player);
        return true;
    }

    internal void CloseIslandPip(PlayerView player)
    {
        if (_playerWindow is not { } win || win.IslandPlayer!=player) return;
        HidePeek();
        _activeIsland=null;
        _activeSlot=-1;
        _playerWindow=null;
        win.ForceCloseImmediately();
        RenderIslands();
        Activate();
    }

    // A dragged card is metadata until a playback action is requested.
    private void StartIslandPlayback(IslandTask task)
    {
        if (task.Window!=null || task.Page!=IslandPage.None || !_islands.Contains(task)) return;
        var window=new PlayerWindow();
        task.Window=window;
        var player=window.IslandPlayer;
        window.Closed+=(_,_)=>{
            if (_playerWindow==window) _playerWindow=null;
        };
        if (_peek?.Tag==task) _previewPlayer=player;
        player.SetIslandParked(true);
        // This path skips PlayBvidAsync's normal entry animation. Supply the existing
        // decoded cover so a cold player has an image until its first video present.
        var rail=IslandRail.Children.OfType<Border>().FirstOrDefault(t=>t.Tag==task);
        var artwork=(rail?.Child as Grid)?.Children.OfType<Image>().FirstOrDefault()?.Source;
        if (artwork!=null || !string.IsNullOrEmpty(task.Cover) || task.Video?.VideoWidth>0)
            player.PrepareSeamlessHandoffCover(artwork,task.Cover,task.Video?.VideoWidth ?? 0,task.Video?.VideoHeight ?? 0);
        // Starting media doesn't require a visible or maximized HWND.
        // Keep this window out of the shell until the user actually opens it.
        _=_flowPlayback!=null ? _flowPlayback(window,task) : window.PlayBvidAsync(task.Key,task.Title,skipInternalMorph:true);
        if (_peek?.Tag==task) player.PreviewIsland(true);
        RenderIslands();
    }

    // Respect the destination player's actual scroll/dock transform and window DPI.
    private static Rect IslandStage(PlayerWindow destination,Window host,FrameworkElement root)
    {
        var player=destination.IslandPlayer;
        if (WinUiSeamlessTransition.TryGetScreenPixelRect(destination,player.Stage,out var screen) &&
            WinUiSeamlessTransition.TryProjectToLocalDip(screen,host,root,out var projected) &&
            projected.Width>=32 && projected.Height>=32) return projected;
        return player.PredictedStage;
    }

    // Keep the outgoing window visible until the transition finishes. The two
    // players exchange a single slot without going through a three-item rail.
    private void SwitchTopTask(IslandTask task,Border tile,PlayerWindow outgoing)
    {
        var source=outgoing.IslandPlayer;
        var host=source.IslandRoot;
        var slot=_islands.IndexOf(task);
        if (slot<0 || outgoing.IsClosingSeamless) return;
        var cover=(tile.Child as Grid)?.Children.OfType<Image>().FirstOrDefault()?.Source;
        var captured=WinUiSeamlessTransition.Capture(tile,task.Key,task.Cover,cover,tile.Height/2,outgoing)!=null;
        WinUiSeamlessTransition.SeamlessAnchor anchor=null!;
        var measured=captured && WinUiSeamlessTransition.TryConsume(task.Key,outgoing,host,out anchor,out _);
        if (task.Window==null)
        {
            source.YieldIslandBandwidth();
            StartIslandPlayback(task);
        }
        var next=task.Window!;
        next.BeginCloakedPreRenderBehind(outgoing);
        next.IslandPlayer.SetIslandParked(false);
        void Commit()
        {
            if (_playerWindow!=outgoing || outgoing.IsClosingSeamless || slot>=_islands.Count || _islands[slot]!=task)
            {
                if (_islands.Contains(task))
                {
                    next.IslandPlayer.SetIslandParked(true);
                    next.HidePlayer();
                }
                return;
            }
            var previous=SnapshotForRail(source);
            previous.Window=outgoing;
            previous.Locked=_activeIsland?.Locked==true;
            source.SetIslandParked(true);
            _islands[slot]=previous;
            _activeIsland=task;
            _activeSlot=slot;
            _playerWindow=next;
            RenderIslands();
            next.RevealAtomicallyAfterPreRender(animateSide:false);
            outgoing.HidePlayer();
            source.LeftSlot.Children.Clear();
            source.RightSlot.Children.Clear();
        }
        if (measured)
        {
            next.IslandPlayer.UpdateLayout();
            var stage=IslandStage(next,outgoing,host);
            if (WinUiSeamlessTransition.PlayEntryMorph(outgoing,host,anchor,new Rect(0,0,host.ActualWidth,host.ActualHeight),
                stage,targetStageRadius:next.IslandPlayer.IslandRadius,videoTitle:task.Title,onSettled:done=>next.RunWhenPreRenderCommitted(()=>{
                    try { Commit(); }
                    finally { DismissAfterTwoFrames(done); }
                })))
            {
                WinUiSeamlessTransition.TrackEntryStage(next.IslandPlayer.Stage,()=>IslandStage(next,outgoing,host));
                return;
            }
        }
        next.RunWhenPreRenderCommitted(Commit);
    }

    private void OpenTask(IslandTask task, Border b, bool top, bool pip=false)
    {
        if (!_islands.Contains(task) || IslandTransitionBusy) return;
        HidePeek();
        StopCarry();
        task.Used = Environment.TickCount64;
        if (task.Navigate != null)
        {
            void Navigate()
            {
                if (!task.Locked) _islands.Remove(task);
                RenderIslands();
                task.Navigate();
                Activate();
            }
            if (top && ForegroundPlayer is { } current) Park(current,afterHide:Navigate);
            else Navigate();
            return;
        }
        if (top && _playerWindow is { } outgoing)
        {
            SwitchTopTask(task,b,outgoing);
            return;
        }
        if (pip && task.Window==null) StartIslandPlayback(task);
        if (!top && !pip) WinUiSeamlessTransition.Capture(b,task.Key,task.Cover,
            (b.Child as Grid)?.Children.OfType<Image>().FirstOrDefault()?.Source,b.Height/2,this,
            task.Video?.VideoWidth ?? 0,task.Video?.VideoHeight ?? 0);
        if (ForegroundPlayer is { } old && !Park(old,false)) return;
        if (task.Window is not { } win) { OpenVideo(task.Key,task.Title,0,0); return; }
        win.IslandPlayer.PreviewIsland(true);
        _activeSlot=_islands.IndexOf(task);
        _islands.Remove(task);
        _activeIsland = task;
        if (_playerWindow != null && _playerWindow != win) _playerWindow.ForceCloseImmediately();
        _playerWindow = win;
        // 复用已停靠窗口的舞台坐标，先让合成器接手起飞。窗口准备只执行一次，
        // 即使低优先级回调晚于动画完成，揭幕也必须等到两帧预渲染提交。
        bool prepared = false;
        void Prepare()
        {
            if (prepared || _playerWindow != win) return;
            prepared = true;
            RenderTop(win.IslandPlayer);
            if (pip) return;
            win.BeginCloakedPreRenderBehind(this);
            win.IslandPlayer.SetIslandParked(false);
        }
        void Reveal()
        {
            if (_playerWindow != win) return;
            if (pip)
            {
                win.RestoreAndActivate();
                win.IslandPlayer.SetIslandParked(false);
                win.SetIslandPip(true);
            }
            else win.RevealAtomicallyAfterPreRender(animateSide:false);
            RenderIslands();
        }
        void StartCarry()
        {
            if (_playerWindow != win || prepared) return;
            Prepare();
            WinUiSeamlessTransition.RetargetEntryMorph(IslandStage(win,this,RootGrid));
            WinUiSeamlessTransition.TrackEntryStage(win.IslandPlayer.Stage,()=>IslandStage(win,this,RootGrid));
            Carry(win,true);
        }
        void Settle(Action done)
        {
            if (_playerWindow != win) { done(); return; }
            Prepare();
            win.RunWhenPreRenderCommitted(()=>{ Reveal(); DismissAfterTwoFrames(done); });
        }
        if (!top && !pip && WinUiSeamlessTransition.TryConsume(task.Key,this,RootGrid,out var anchor,out _))
        {
            var stage = IslandStage(win,this,RootGrid);
            // 跨屏、窗口移动和首次从后台启动时没有可靠的旧坐标，先按新窗口位置定位。
            var previousPos = win.AppWindow.Position;
            var size = win.AppWindow.Size;
            var pos = AppWindow.Position;
            var bounds = AppWindow.Size;
            if (previousPos.X != pos.X || previousPos.Y != pos.Y || size.Width != bounds.Width || size.Height != bounds.Height ||
                win.IslandPlayer.Stage.ActualWidth < 32 || win.IslandPlayer.Stage.ActualHeight < 32 ||
                Math.Abs(WindowChromeHelper.GetDpiScale(win) - WindowChromeHelper.GetDpiScale(this)) > .001)
            {
                Prepare();
                stage = IslandStage(win,this,RootGrid);
            }
            if (WinUiSeamlessTransition.PlayEntryMorph(this,RootGrid,anchor,new Rect(0,0,RootGrid.ActualWidth,RootGrid.ActualHeight),
                stage,targetStageRadius:win.IslandPlayer.IslandRadius,videoTitle:task.Title,
                onBatchStarted:()=>{ if (prepared) { if (_playerWindow==win) Carry(win,true); } else StartCarry(); },
                onSettled:Settle))
            {
                if (prepared) WinUiSeamlessTransition.TrackEntryStage(win.IslandPlayer.Stage,()=>IslandStage(win,this,RootGrid));
                return;
            }
        }
        Prepare();
        if (pip) Reveal();
        else win.RunWhenPreRenderCommitted(Reveal);
    }
    private IslandTask SnapshotForRail(PlayerView player)
    {
        var current=player.Snapshot();
        current.AudioLocked=_activeIsland?.AudioLocked==true;
        if (_activeIsland is not { } original || original.Key!=current.Key) return current;
        // A quick return can precede delivery of the video detail response.
        if (string.IsNullOrWhiteSpace(current.Cover) && !string.IsNullOrWhiteSpace(original.Cover))
            current=new IslandTask(current.Key,original.Title,original.Cover) { Video=current.Video, AudioLocked=current.AudioLocked };
        current.RailPosition=original.RailPosition;
        current.Video=original.Video ?? current.Video;
        if (current.Cover==original.Cover) current.CoverTint=original.CoverTint;
        return current;
    }

    internal bool Park(PlayerView p, bool animate = true, IslandTask? replace = null, Action? afterHide = null, bool recordDrop = false)
    {
        if (IsTabletPortrait || _playerWindow is not { } win || win.IslandPlayer != p || win.IsClosingSeamless || _islands.Count >= 3) return false;
        int index = replace == null ? (_activeIsland!=null && _activeSlot>=0 ? Math.Min(_activeSlot,_islands.Count) : _islands.Count) : _islands.IndexOf(replace);
        if (index < 0 || replace?.Locked==true || _drag!=null) return false;
        StopCarry();
        var item = SnapshotForRail(p);
        HidePeek();
        item.Locked = _activeIsland?.Locked == true;
        item.Window = win;
        _activeIsland = null;
        _playerWindow = null;
        _activeSlot=-1;
        if (replace==null) _islands.Insert(index,item);
        else _islands[index]=item;
        replace?.Window?.ForceCloseImmediately();
        var pulling=p.HasHomePull;
        if (!pulling) p.SetIslandParked(true);
        win.SetIslandPip(false);
        RenderIslands();
        IslandRail.UpdateLayout();
        var target = (Border)IslandRail.Children[index];
        Action? finishPark = null;
        var hidden=false;
        void Hide()
        {
            if (hidden || !_islands.Contains(item)) return;
            hidden=true;
            if (animate && WinUiSeamlessTransition.IsReturnMorphRunning) Carry(win,false);
            // Put the already composed destination in front before withdrawing the old HWND.
            WindowChromeHelper.PlaceAtTopNoActivate(this);
            Activate();
            if (animate && WinUiSeamlessTransition.IsReturnMorphRunning)
                finishPark = win.BeginParkTransition();
            else win.HidePlayer();
            if (pulling) p.SetIslandParked(true);
            // Hidden windows must not keep other media tasks or running meter visuals alive.
            p.LeftSlot.Children.Clear();
            p.RightSlot.Children.Clear();
            afterHide?.Invoke();
        }
        void RecordDrop()
        {
            if ((recordDrop || pulling) && _islands.Contains(item)) OnIslandRecorded();
        }
        if (animate && WinUiSeamlessTransition.Capture(target,item.Key,item.Cover,cornerRadius:target.Height/2,
            sourceWindow:this,remember:false) is { } destination &&
            p.TriggerReturnMorphToMainWindow(Hide, () => { target.Opacity=1; StopCarry(); finishPark?.Invoke(); RecordDrop(); }, destination))
        {
            target.Opacity=0;
            return true;
        }
        Hide();
        Spring(target,1,.74f);
        RecordDrop();
        return true;
    }
    internal bool KeepLocked(PlayerView p) => _activeIsland?.Locked == true && Park(p);
    internal void FocusAudio(PlayerView source)
    {
        // Protected tasks neither take nor yield automatic audio focus.
        if (HasAudioLock(source))
        {
            RenderIslands();
            return;
        }
        foreach (var t in _islands.ToArray())
        {
            if (t.AudioLocked || t.Window?.IslandPlayer is not { } other || other == source || !t.Playing) continue;
            if (other.Listening && !source.Listening) source.MuteIsland();
            else other.PauseIsland();
        }
        if (ForegroundPlayer is { } front && front != source && !HasAudioLock(front) && _islands.Any(t=>t.Window?.IslandPlayer == source))
        {
            if (source.Listening && !front.Listening) front.MuteIsland();
            else front.PauseIsland();
        }
        RenderIslands();
    }

    private IslandTask? _drag;
    private PlayerView? _from;
    private Canvas? _layer;
    private Border? _ghost;
    private Action? _cancel;
    private Border? _hit;
    private bool _special;
    internal void CancelByKey(KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || _cancel == null) return;
        e.Handled = true;
        _cancel();
    }
    internal void BeginDrag(IslandTask task, PlayerView? from, Action cancel)
    {
        HidePeek();
        _cancel?.Invoke();
        _cancel = cancel;
        _drag = task;
        if (_guideIndex == Tour.Length - 1)
        {
            GuideDock.Child = null;
            GuideDemo.Visibility = Visibility.Collapsed;
        }
        _from = from;
        _layer = from?.Ghost ?? _ghostLayer;
        _ghost = task.Page==IslandPage.None ? Tile(task.Cover,task.Title,112,60) : TaskTile(task,94,40);
        _ghost.IsHitTestVisible=false;
        _ghost.Opacity = .88;
        _layer.Children.Add(_ghost);
        Spring(_ghost,1,.68f);
        if (from == null)
        {
            var positions=QuickSlots();
            for (int i=0;i<positions.Length;i++)
            {
                if (positions[i]!=null)
                {
                    ((Border)IslandRail.Children[i]).Margin=new Thickness(0);
                    continue;
                }
                var slot=Tile(null,"",RailTileWidth,_height);
                slot.Tag="empty-slot";
                slot.Child=new FontIcon { Glyph="\uE710", FontSize=14, Foreground=Ink("BiliTextPrimaryBrush") };
                slot.Background=Ink("BiliControlFillDefaultBrush");
                slot.BorderBrush=Ink("BiliDividerBrush");
                slot.BorderThickness=new(1);
                IslandRail.Children.Insert(i,slot);
            }
        }
        else from.SetTarget(true);
        foreach (var tile in Targets())
        {
            if (task.Video == null || tile.Tag is not IslandTask { Special: >=2 and <=4 } t) continue;
            var face = (Grid)tile.Child;
            var halves = new Grid {Tag="split"};
            halves.ColumnDefinitions.Add(new());
            halves.ColumnDefinitions.Add(new());
            double fontSize=tile.Width<64 ? 10:11.5;
            var a = new Border { Background = Ink("BiliAccentBrush"), Child = Label(PageIsland.Caption(t.Page),fontSize) };
            var b = new Border { Background = Ink("BiliControlFillDefaultBrush"), Child = Label(t.Locked ? "锁定":"替换",fontSize) };
            Grid.SetColumn(b,1);
            halves.Children.Add(a);
            halves.Children.Add(b);
            halves.Visibility = Visibility.Collapsed;
            a.Child.SetValue(TextBlock.ForegroundProperty, Ink("BiliTextOnAccentBrush"));
            face.Children.Add(halves);
        }
    }
    private IEnumerable<Border> Targets()
    {
        if (_from == null) return IslandRail.Children.OfType<Border>();
        return _from.Targets;
    }
    internal void MoveDrag(PointerRoutedEventArgs e)
    {
        if (_layer == null || _ghost == null || _drag == null) return;
        var pos = e.GetCurrentPoint(_layer).Position;
        MoveDragTo(pos);
    }
    private void MoveDragTo(Point pos)
    {
        if (_layer == null || _ghost == null || _drag == null) return;
        var x=pos.X-_ghost.Width/2;
        if (_from==null) x=Math.Max(x,NavRail.ActualWidth+10);
        var y=pos.Y+12;
        if (y+_ghost.Height>_layer.ActualHeight-4) y=pos.Y-_ghost.Height-12;
        _ghost.Translation = new((float)Math.Clamp(x,4,Math.Max(4,_layer.ActualWidth-_ghost.Width-4)),
            (float)Math.Max(4,y),0);
        bool wasLeft = _special;
        Border? next = null;
        _special = false;
        foreach (var b in Targets())
        {
            var pt = _layer.TransformToVisual(b).TransformPoint(pos);
            // The centre pill sits in the title bar. Extend its target vertically to
            // the window edge without widening it into either adjacent task.
            var edge = _from != null && b.Tag is not IslandTask ? Math.Max(0, (PlayerView.CaptionHeightDip - b.ActualHeight) / 2 + 1) : 0d;
            if (!new Rect(0,-edge,b.ActualWidth,b.ActualHeight + 2*edge).Contains(pt)) continue;
            next = b;
            if (b.Tag is IslandTask t)
                _special = IslandPolicy.UseAction(_drag.Video!=null,t.Special,pt.X,b.ActualWidth);
            break;
        }
        if (_hit==next && wasLeft==_special) return;
        if (_hit != next)
        {
            if (_hit != null) { Spring(_hit,1); HighlightSplit(_hit,false,false); }
            _hit = next;
            if (_hit != null) Spring(_hit,1.09f);
        }
        if (next != null) HighlightSplit(next,true,_special);
        _ghost.Opacity = next == null ? .88 : .55;
    }
    private static void HighlightSplit(Border tile,bool show,bool left)
    {
        if (tile.Tag is "empty-slot")
        {
            tile.Background=Ink(show ? "BiliAccentSoftFillBrush" : "BiliControlFillDefaultBrush");
            tile.BorderBrush=Ink(show ? "BiliAccentBrush" : "BiliDividerBrush");
            return;
        }
        if (tile.Child is not Grid face || face.Children.LastOrDefault() is not Grid { Tag: "split" } halves || halves.Children.Count!=2) return;
        foreach (var child in face.Children) if (child!=halves) child.Opacity = show ? 0 : 1;
        halves.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        halves.Children[0].Opacity = left ? 1 : .65;
        halves.Children[1].Opacity = left ? .65 : 1;
        ((Border)halves.Children[1]).Background = Ink(left ? "BiliControlFillDefaultBrush" : "BiliAccentSoftFillBrush");
    }
    internal Action? DropAction()
    {
        if (_hit == null || _drag == null) return null;
        var incoming = _drag;
        var from = _from;
        var target = _hit.Tag as IslandTask;
        var position=from==null ? IslandRail.Children.IndexOf(_hit) : -1;
        if (_special && target != null && incoming.Video is { } video) return () => SendToPage(target,video);
        if (target?.Locked == true) return () => ShowToast("任务已锁定");
        return () =>
        {
            if (from != null)
            {
                if (!Park(from,replace:target,recordDrop:true)) ShowToast("暂时无法收进超级岛，请稍后重试");
                return;
            }
            PlaceIslandTask(incoming,target,position);
        };
    }

    private int RailPosition(int index,int previous) =>
        Math.Clamp(_islands[index].RailPosition,previous+1,Math.Max(previous+1,QuickCapacity-_islands.Count+index));
    internal IslandTask?[] QuickSlots()
    {
        var slots=new IslandTask?[QuickCapacity];
        int previous=-1;
        for (int i=0;i<_islands.Count && i<slots.Length;i++)
        {
            previous=RailPosition(i,previous);
            slots[previous]=_islands[i];
        }
        return slots;
    }
    // Only ask for a replacement when all positions are occupied.
    internal bool NeedsIslandReplacement(IslandTask incoming)
    {
        if (_islands.Any(t=>t.Key==incoming.Key) || _activeIsland?.Key==incoming.Key)
        {
            ShowToast("该任务已在岛中");
            return false;
        }
        var slots=QuickSlots();
        int free=Array.IndexOf(slots,null);
        if (free>=0) PlaceIslandTask(incoming,null,free);
        else if (slots.All(t=>t!.Locked)) ShowToast("所有任务均已锁定，请先解锁一个任务");
        else return true;
        return false;
    }
    internal int QuickCapacity => IslandPolicy.Capacity(ForegroundPlayer!=null);
    internal void PlaceIslandTask(IslandTask incoming,IslandTask? target,int position)
    {
        if (target?.Locked==true || _drag!=null || IslandTransitionBusy) { ShowToast("当前无法替换该任务"); return; }
        if (_islands.Any(t=>t.Key == incoming.Key) || _activeIsland?.Key==incoming.Key) { ShowToast("该任务已在岛中"); return; }
        var slots=QuickSlots();
        if (position<0 || position>=slots.Length || slots[position]!=target) { ShowToast("位置已变化，请重新选择"); return; }
        int index=slots.Take(position).Count(t=>t!=null);
        incoming.RailPosition=position;
        if (target==null)
        {
            if (_islands.Count >= IslandPolicy.Capacity(ForegroundPlayer != null)) return;
            _islands.Insert(index,incoming);
        }
        else
        {
            _islands[index]=incoming;
            target.Window?.ForceCloseImmediately();
        }
        RenderIslands();
        if (index<IslandRail.Children.Count) Spring((Border)IslandRail.Children[index],1,.70f);
        if (incoming.Page == IslandPage.Search)
        {
            _homePage.CloseSearchOverlay();
            _searchPage?.CloseSearchCard();
        }
        OnIslandRecorded();
        OnGuideTaskAdded(incoming);
    }
    internal void EndDrag()
    {
        _cancel = null;
        foreach (var tile in Targets())
        {
            if (tile.Child is not Grid face || face.Children.LastOrDefault() is not Grid halves || halves.Tag as string != "split") continue;
            HighlightSplit(tile,false,false);
            face.Children.Remove(halves);
        }
        for (int i=IslandRail.Children.Count-1;i>=0;i--)
            if (IslandRail.Children[i] is Border { Tag:"empty-slot" }) IslandRail.Children.RemoveAt(i);
        if (_ghost != null) _layer?.Children.Remove(_ghost);
        _layer = null;
        _ghost = null;
        _drag = null;
        if (_hit != null) Spring(_hit,1);
        _hit = null;
        _from?.SetTarget(false);
        _from = null;
        RenderIslands();
        if (_guideIndex == Tour.Length - 1) PositionGuide();
    }
    private async void SendToPage(IslandTask target, VideoItem video)
    {
        try
        {
            if (target.Special != 4 && !CoreSvc.Session.HasLogin) { ShowToast("请先登录账号"); return; }
            var (ok,err,d) = await CoreSvc.Api.GetVideoAsync(video.Bvid);
            if (!ok || d == null) { ShowToast(err ?? "视频不可用"); return; }
            if (target.Special == 4)
            {
                if (d.Cid <= 0) { ShowToast("无法解析分 P"); return; }
                CoreOfflineDownloadService.Instance.Enqueue(video.Bvid,d.Cid,d.Title,d.Owner,d.Pic,CoreSvc.Settings.PreferredQualityQn);
                OnIslandRecorded();
                ShowToast("已加入离线缓存");
                return;
            }
            if (target.Special == 2 && target.Folder <= 0) { ShowToast("请先选择具体收藏夹"); return; }
            var result = target.Special == 2 ? await CoreSvc.Api.DealFavoriteAsync(d.Aid,new[]{target.Folder},null)
                                              : await CoreSvc.Api.AddWatchLaterAsync(d.Aid);
            if (!result.ok) { ShowToast(result.err ?? "操作失败"); return; }
            if (target.Special == 2) CoreSvc.UserState.PublishFavorite(d.Aid,video.Bvid,true);
            else CoreSvc.UserState.PublishWatchLater(d.Aid,video.Bvid,true);
            OnIslandRecorded();
            ShowToast("已加入" + target.Title);
        }
        catch (Exception ex) { CoreHost.ReportError(ex); ShowToast("操作失败，请重试"); }
    }

    private readonly ConditionalWeakTable<IslandTask,Border> _toRail=new(), _toTitle=new();
    private Border MovingTile(IslandTask task,Border rail,Rect end,bool entering)
    {
        if (task.Page==IslandPage.None)
        {
            var image=((Grid)rail.Child).Children.OfType<Image>().FirstOrDefault()?.Source;
            return TaskTile(task,end.Width,end.Height,source:image);
        }
        var cache=entering ? _toTitle : _toRail;
        if (cache.TryGetValue(task,out var old))
        {
            if (old.Parent==null && old.Width==end.Width && old.Height==end.Height &&
                old.Tag is TileState state && state.Revision==_themeRevision && state.Locked==task.Locked) return old;
            cache.Remove(task);
        }
        var tile=TaskTile(task,end.Width,end.Height);
        tile.Tag=new TileState(_themeRevision,task.Locked,false,false,false);
        cache.Add(task,tile);
        return tile;
    }
    private Canvas? _carryLayer;
    private void StopCarry()
    {
        if (_carryLayer==null) return;
        RootGrid.Children.Remove(_carryLayer);
        _carryLayer.Children.Clear();
        _carryLayer=null;
        foreach (var b in IslandRail.Children) b.Opacity=1;
    }

    // Both endpoints are measured in screen pixels first, including per-window DPI and app scale.
    internal void ReturnIslandTiles(PlayerWindow win)
    {
        if (_playerWindow == win && WinUiSeamlessTransition.IsReturnMorphRunning) Carry(win, false);
    }

    private async void Carry(PlayerWindow win, bool entering)
    {
        StopCarry();
        var player = win.IslandPlayer;
        if (_islands.Count==0) return;
        if (entering && player.Targets.Any(t=>t.ActualWidth<1)) player.UpdateLayout();
        var layer = new Canvas { IsHitTestVisible=false };
        Grid.SetColumnSpan(layer,10);
        Grid.SetRowSpan(layer,10);
        Canvas.SetZIndex(layer,10000);
        RootGrid.Children.Add(layer);
        _carryLayer=layer;
        try
        {
            var compositor = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(layer).Compositor;
            var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            var landed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            batch.Completed += (_,_) => landed.TrySetResult(true);
            foreach (var side in player.Targets)
            {
                if (side.Tag is not IslandTask t) continue;
                var rail = IslandRail.Children.OfType<Border>().FirstOrDefault(b=>b.Tag==t);
                if (rail == null || !WinUiSeamlessTransition.TryGetScreenPixelRect(win,side,out var px) ||
                    !WinUiSeamlessTransition.TryProjectToLocalDip(px,this,RootGrid,out var top)) continue;
                var vertical = rail.TransformToVisual(RootGrid).TransformBounds(new Rect(0,0,rail.ActualWidth,rail.ActualHeight));
                var start = entering ? vertical : top;
                var end = entering ? top : vertical;
                var tile = MovingTile(t,rail,end,entering);
                layer.Children.Add(tile);
                rail.Opacity=0;
                var v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(tile);
                var ease = v.Compositor.CreateCubicBezierEasingFunction(new(.22f,.66f),new(.22f,1));
                var travel = v.Compositor.CreateVector3KeyFrameAnimation();
                travel.InsertKeyFrame(0,new((float)start.X,(float)start.Y,0));
                travel.InsertKeyFrame(1,new((float)end.X,(float)end.Y,0),ease);
                travel.Duration = TimeSpan.FromSeconds(entering ? .255 : WinUiSeamlessTransition.ReturnSeconds);
                Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(tile,true);
                // UIElement.Translation and the hand-off visual's Translation are additive.
                // Set only the animated property, otherwise both endpoints include the source offset.
                v.Properties.InsertVector3("Translation",new((float)start.X,(float)start.Y,0));
                v.StartAnimation("Translation",travel);
                // Match both endpoint sizes, so the compact rail does not pop to title-bar size.
                var scale=v.Compositor.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(0,new((float)(start.Width/end.Width),(float)(start.Height/end.Height),1));
                scale.InsertKeyFrame(1,System.Numerics.Vector3.One,ease);
                scale.Duration=travel.Duration;
                v.StartAnimation("Scale",scale);
            }
            batch.End();
            await Task.WhenAny(landed.Task, Task.Delay(740));
        }
        catch (Exception ex) { CoreHost.ReportError(ex); }
        finally { if (_carryLayer==layer) StopCarry(); }
    }
    private async Task AuditIslandDropAsync(string dir, IslandTask task, int slot)
    {
        BeginDrag(task, null, EndDrag);
        RootGrid.UpdateLayout();
        var target = (Border)IslandRail.Children[slot];
        MoveDragTo(target.TransformToVisual(_ghostLayer).TransformPoint(new Point(target.ActualWidth/2, target.ActualHeight/2)));
        var commit = DropAction();
        EndDrag();
        await Task.Yield();
        commit?.Invoke();
        if (QuickSlots()[slot] != task || _drag != null || _ghost != null)
            throw new InvalidOperationException($"Drop failed: {task.Key} -> {slot}");
        System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "manifest.txt"), $"PASS {task.Key} -> {slot}\n");
    }

    private async Task ProbeIslands(string dir, string clip)
    {
        void Check(bool ok, string name)
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir,"probe.txt"), $"{name} {ok}\n");
            if (!ok)
            {
                var report=string.Join(Environment.NewLine,_islands.Select(t=>t.Window?.IslandPlayer.ProbeStatus));
                throw new InvalidOperationException(name+" "+ForegroundPlayer?.ProbeStatus+Environment.NewLine+report);
            }
        }
        await Task.Delay(700);
        if (Environment.GetEnvironmentVariable("BILITOUCH_RAIL_PROBE")=="1")
        {
            CoreSvc.Settings.ThemeMode=AppTheme.Dark;
            var video=IslandTask.From(new VideoItem { Bvid="rail",Title="星轨",
                Cover=System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","Skins","HonkaiStarRail","head_myself_bg.jpg") })!;
            _islands.Add(video);
            Rect Bounds(FrameworkElement e)=>e.TransformToVisual(NavRail).TransformBounds(new Rect(0,0,e.ActualWidth,e.ActualHeight));
            foreach(var skin in new[]{WinUiThemeManager.SkinStarParty,"",WinUiThemeManager.SkinPhantomBlade,WinUiThemeManager.SkinHonkaiStarRail})
            {
                CoreSvc.Settings.SkinId=skin;
                WinUiThemeManager.ApplyAll();
                WinUiThemeManager.NotifySkinChanged();
                foreach(var height in new[]{770,660,440})
                {
                    NavRail.Height=height;
                    NavRail.Width=height==770?68:96;
                    foreach (var label in new[] { NavLabelHome, NavLabelFollow, NavLabelMine, NavLabelSettings })
                        label.Visibility=height==770 ? Visibility.Collapsed : Visibility.Visible;
                    await Task.Delay(280);
                    var first=Bounds((Border)IslandRail.Children[0]);
                    BeginDrag(video,null,EndDrag);
                    await Task.Delay(140);
                    var last=(Border)IslandRail.Children[2];
                    var pt=last.TransformToVisual(_ghostLayer).TransformPoint(new Point(last.ActualWidth/2,last.ActualHeight/2));
                    MoveDragTo(pt);
                    await Task.Delay(220);
                    var name=$"{skin}-{height}";
                    Check((StarPartyWebsite.Visibility==Visibility.Visible)==WinUiThemeManager.IsStarParty &&
                        (!WinUiThemeManager.IsStarParty || Bounds(StarPartyWebsite).Height>0 && Bounds(StarPartyWebsite).Bottom<first.Y),name+" shortcut");
                    Check(_hit==last && _ghost!.Translation.X>=NavRail.ActualWidth,name+" target visible");
                    Check(Math.Abs(first.Y-Bounds((Border)IslandRail.Children[0]).Y)<1,name+" stable");
                    Check(first.Y>=Bounds(RailBrand).Bottom-1 && Bounds(last).Bottom+2<Bounds(NavHome).Y &&
                        Bounds(SidebarTheme).Bottom<=NavRail.ActualHeight+1,name+$" gap={Bounds(NavHome).Y-Bounds(last).Bottom:F1}");
                    await WinUiVisualAudit.CaptureElementPngAsync(NavRail,System.IO.Path.Combine(dir,name+".png"));
                    EndDrag();
                }
            }
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_FLOW_PROBE")=="1")
        {
            await ProbeIslandFlow(dir,clip,Check);
            return;
        }
        if (clip.StartsWith("http://127.0.0.1:",StringComparison.Ordinal))
        {
            if (Environment.GetEnvironmentVariable("BILITOUCH_DASH_PROBE")=="1")
            {
                var player=EnsureDesktopPlayerWindow().IslandPlayer;
                await player.PlayLocalFileAsync(clip+"/video.mp4","DASH",audioUri:clip+"/audio.m4a");
                await Task.Delay(2800);
                Check(player.IsPlayingInIsland && Park(player),"DASH parked");
                await Task.Delay(1200);
                Check(!player.IslandAudioOnly,"brief park keeps video");
                await Task.Delay(3000);
                Check(player.IslandAudioOnly && player.HasAudioForProbe,"DASH audio only");
                var pos=player.IslandProgress;
                await Task.Delay(4700);
                Check(player.IslandProgress>pos && player.IsPlayingInIsland,"audio clock advances");
                var tile=(Border)IslandRail.Children[0];
                ShowPeek(tile,_islands[0],false);
                await Task.Delay(850);
                Check(!player.IslandAudioOnly && player.IsPlayingInIsland,"hover wakes video");
                var before=player.IslandFrames;
                OpenTask(_islands[0],tile,false);
                await Task.Delay(2000);
                Check(player.IslandFrames>before && player.IsPlayingInIsland && player.HasAudioForProbe,"picture and audio restored");
                return;
            }
            OpenLocalVideo(clip+"/old","First");
            await Task.Delay(3000);
            var old=_playerWindow!.IslandPlayer;
            Check(old.IsPlayingInIsland && Park(old),"old playing and parked");
            await Task.Delay(1600);
            var start=Environment.TickCount64;
            OpenLocalVideo(clip+"/new","Second");
            Check(!old.IsPlayingInIsland,"yield on open");
            var next=_playerWindow!.IslandPlayer;
            while (next.IslandFrames==0 && Environment.TickCount64-start<5000) await Task.Delay(20);
            Check(next.IslandFrames>0,"new presentation");
            await Task.Delay(5200);
            Check(next.IsPlayingInIsland && !old.IsPlayingInIsland,"new playing alone");
            OpenTask(_islands[0],(Border)IslandRail.Children[0],false);
            await Task.Delay(600);
            var previous=old.IslandProgress;
            old.ToggleIslandPlayback();
            await Task.Delay(1600);
            Check(old.IsPlayingInIsland && old.IslandProgress>previous && !next.IsPlayingInIsland,"old resumes");
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_CARD_PROBE")=="1")
        {
            var dispatcher = System.Threading.SynchronizationContext.Current;
            using (new CardLoadScope())
            {
                Check(dispatcher!=null && System.Threading.SynchronizationContext.Current?.IsWaitNotificationRequired()==true,
                    "card load wait guard active");
                using var completed = new System.Threading.ManualResetEvent(false);
                _ = Task.Run(() => { System.Threading.Thread.Sleep(10); completed.Set(); });
                Check(completed.WaitOne(2000),"worker notification");
            }
            Check(dispatcher==System.Threading.SynchronizationContext.Current,"dispatcher restored");
            // Exercise Connect on fresh controls while the runtime retires earlier subscriptions.
            var cards = new StackPanel { Width=250,Opacity=0,IsHitTestVisible=false };
            _ghostLayer.Children.Add(cards);
            try
            {
                for (int batch=0;batch<12;batch++)
                {
                    cards.Children.Clear();
                    var gc=Task.Run(()=>GC.Collect());
                    for (int i=0;i<12;i++) cards.Children.Add(new VideoCardControl());
                    cards.Children.Add(new DynamicCardControl());
                    cards.Children.Add(new BangumiCardControl());
                    await gc;
                    await Task.Delay(20);
                }
                Check(cards.Children.Count==14,"168 cards created");
            }
            finally { _ghostLayer.Children.Remove(cards); }
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_SKIN_PROBE")=="1")
        {
            await ProbeIslandSkins(dir);
            return;
        }
        var a = new IslandTask("history","历史") { Page=IslandPage.History, Locked=true, Used=1 };
        var b = new IslandTask("later","稍后") { Page=IslandPage.Later, Special=3, Used=2 };
        var c = new IslandTask("cache","缓存") { Page=IslandPage.Cache, Special=4, Used=3 };
        _islands.AddRange([a,b,c]);
        Check(IslandPolicy.Victim(_islands)==b,"locked excluded");
        b.Locked=c.Locked=true;
        Check(!Reserve("test") && _islands.Count==3,"full protected");
        b.Locked=c.Locked=false;
        Check(IslandPolicy.UseAction(true,3,37.9,76) && !IslandPolicy.UseAction(true,3,38,76),"split");
        foreach (var idx in new[]{0,3,4})
        {
            if (idx==4) OpenMessagesPage(); else SelectNav(idx);
            RenderIslands();
            await Task.Delay(250);
            Check(IslandRail.Children.Count==3 && IslandRail.ActualHeight>0 &&
                IslandRail.TransformToVisual(NavRailHost).TransformPoint(default).Y+IslandRail.ActualHeight <= 0,"rail "+idx);
        }
        SelectNav(0);
        RenderIslands();
        await Task.Delay(200);
        await WinUiVisualAudit.CaptureElementPngAsync(IslandRail,System.IO.Path.Combine(dir,"tasks.png"));
        var testVideo = IslandTask.From(new VideoItem { Bvid="test-source",Title="分区测试" })!;
        BeginDrag(testVideo,null,EndDrag);
        var later = (Border)IslandRail.Children[1];
        Point Local(double ratio) => later.TransformToVisual(_ghostLayer).TransformPoint(new Point(later.ActualWidth*ratio,later.ActualHeight/2));
        MoveDragTo(Local(.2));
        Check(_hit==later && _special && DropAction()!=null,"left action");
        await Task.Delay(200);
        await WinUiVisualAudit.CaptureElementPngAsync(IslandRail,System.IO.Path.Combine(dir,"split.png"));
        MoveDragTo(Local(.8));
        Check(_hit==later && !_special,"right replace");
        MoveDragTo(new Point(-50,-50));
        Check(DropAction()==null,"cancel outside");
        EndDrag();
        OpenLocalVideo(clip,"Island probe");
        await Task.Delay(1800);
        var p = _playerWindow!.IslandPlayer;
        Check(Math.Abs(p.HomeOffset)<1,"home centered");
        Check(_islands.Count==2 && p.LeftSlot.Children.Count==1 && p.RightSlot.Children.Count==1,"two sides");
        await WinUiVisualAudit.CaptureElementPngAsync(p,System.IO.Path.Combine(dir,"player.png"));
        BeginDrag(p.Snapshot(),p,EndDrag);
        var center=p.Targets.Single(t=>t.Tag is not IslandTask);
        MoveDragTo(center.TransformToVisual(p.Ghost).TransformPoint(new Point(center.ActualWidth/2,-4)));
        Check(_hit==center && DropAction()!=null,"title edge accepted");
        MoveDragTo(center.TransformToVisual(p.Ghost).TransformPoint(new Point(center.ActualWidth/2,center.ActualHeight/2)));
        var parkDrop=DropAction();
        EndDrag();
        Check(parkDrop!=null && p.IsPlayingInIsland,"playing detail drag hits center");
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "park-start.txt"), "park");
        DispatcherQueue.TryEnqueue(()=>parkDrop!());
        await Task.Delay(85);
        Check(WinUiSeamlessTransition.IsReturnMorphRunning,"playing drag return morph");
        await Task.Delay(850);
        Check(_islands.Count==3 && _playerWindow==null,"three parked");
        var parkedFrames=p.IslandFrames;
        await Task.Delay(180);
        Check(parkedFrames>0 && p.IslandFrames==parkedFrames,"hidden presentation stopped");
        if (Environment.GetEnvironmentVariable("BILITOUCH_PEEK_PROBE")=="1")
        {
            var parked=_islands[2];
            foreach(var skin in new[]{"HonkaiStarRail","StarParty"})
            {
                CoreSvc.Settings.ThemeMode=skin=="HonkaiStarRail" ? AppTheme.Light : AppTheme.Dark;
                WinUiThemeManager.ApplyAll();
                var art=System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","Skins",skin,
                    "head_myself_bg."+(skin=="StarParty"?"png":"jpg"));
                var example=new IslandTask("sample","夜航 · 星海的另一边  Live Session",art)
                    { Window=parked.Window,Video=new VideoItem { Author="星轨放映室" } };
                _islands[2]=example;
                RenderIslands();
                await Task.Delay(120);
                ShowPeek((Border)IslandRail.Children[2],example,false);
                await Task.Delay(750);
                Check(_peek?.Tag==example,"peek displayed "+skin);
                await WinUiVisualAudit.CaptureElementPngAsync(_peek!,System.IO.Path.Combine(dir,skin+".png"));
                Check(example.CoverTint!=null,"cover sampled "+skin);
                var panel=_peek;
                p.ToggleIslandPlayback();
                await Task.Delay(220);
                Check(panel==_peek,"transport stays open");
                if (!p.IsPlayingInIsland)
                {
                    var body=((Grid)panel!.Child).Children.OfType<StackPanel>().Single();
                    var timeline=(Grid)body.Children.Last();
                    var slider=((Grid)timeline.Children.Last()).Children.OfType<Slider>().Single();
                    slider.Value=470;
                    await Task.Delay(520);
                    Check(Math.Abs(p.IslandProgress-.47)<.05 && !p.IsPlayingInIsland,"seek while paused");
                }
                HidePeek();
            }
            ShowPeek((Border)IslandRail.Children[0],a,false);
            await Task.Delay(960);
            await WinUiVisualAudit.CaptureElementPngAsync(_peek!,System.IO.Path.Combine(dir,"page.png"));
            Check(_pageAnchor?.Opacity==0 && _peek?.Height==40,"page expanded in place");
            LeavePeek();
            await Task.Delay(430);
            Check(_peek==null && _pageAnchor==null && IslandRail.Children[0].Opacity==1,"page anchor restored");
            return;
        }
        var sample=TaskTile(_islands[2],82,36,source:WinUiThemeManager.GetSkinImage("head_bg",WinUiThemeManager.SkinStarParty));
        _ghostLayer.Children.Add(sample);
        ShowPeek((Border)IslandRail.Children[2],_islands[2],false);
        await Task.Delay(960);
        await WinUiVisualAudit.CaptureElementPngAsync(sample,System.IO.Path.Combine(dir,"cover.png"));
        if (_peek!=null) await WinUiVisualAudit.CaptureElementPngAsync(_peek,System.IO.Path.Combine(dir,"peek.png"));
        HidePeek();
        _ghostLayer.Children.Remove(sample);
        await WinUiVisualAudit.CaptureElementPngAsync(UiScaleHost,System.IO.Path.Combine(dir,"rail.png"));
        OpenTask(_islands[2],(Border)IslandRail.Children[2],false);
        await Task.Delay(500);
        Check(p.IslandFrames>parkedFrames,"presentation restored");
        Check(_playerWindow?.IslandPlayer==p && _islands.Count==2,"resume same player");
        Check(p.IsPlayingInIsland && p.IslandProgress>0,"playback active");
        if (Environment.GetEnvironmentVariable("BILITOUCH_MOTION_PROBE")=="1")
        {
            await MeasureMotion(dir,p);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_051_CLOSE") == "1")
        {
            var win = _playerWindow!;
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "close-start.txt"), "close");
            Check(win.RequestSeamlessClose(), "normal close");
            await Task.Delay(120);
            Check(WinUiSeamlessTransition.IsReturnMorphRunning && win.IsReusableHidden, "proxy active, window hidden");
            Check(_carryLayer?.Children.Count == 2, "both side tasks in flight");
            await Task.Delay(620);
            Check(_carryLayer == null && !WinUiSeamlessTransition.IsReturnMorphRunning && !win.IsClosingSeamless &&
                  IslandRail.Children.All(tile => tile.Opacity == 1), "normal close landed");
            return;
        }
        p.StartListenForProbe();
        await Task.Delay(450);
        if (!p.Listening)
        {
            Check(!p.HasAudioForProbe && ForegroundPlayer==p,"silent source stays visible");
            return;
        }
        Check(Music==p,"listen park");
        OpenLocalVideo(clip,"Second");
        Check(p.IsPlayingInIsland,"listening survives admission");
        await Task.Delay(1400);
        var second = _playerWindow!.IslandPlayer;
        Check(second != p && second.IsPlayingInIsland && second.IslandMuted && p.IsPlayingInIsland,"audio focus");
        second.MixWith(p,true);
        await Task.Delay(150);
        Check(!second.IslandMuted && p.IsPlayingInIsland,"mix enabled");
        second.MixWith(p,false);
        await Task.Delay(200);
        Check(!second.IslandMuted && !p.IsPlayingInIsland,"solo paused music");
        p.ToggleIslandPlayback();
        await Task.Delay(250);
        Check(second.IslandMuted && p.IsPlayingInIsland,"music reclaimed focus");
        Check(Park(second),"park second");
        await Task.Delay(600);
        Check(_islands.Count==3 && _islands.Count(t=>t.Playing)==2,"music plus muted video");
        var incoming = IslandTask.From(new VideoItem { Bvid="test",Title="拖拽演练" })!;
        BeginDrag(incoming,null,EndDrag);
        _hit=(Border)IslandRail.Children[0];
        Check(_hit.Tag==a && a.Locked,"locked drop target");
        var attempt = DropAction();
        EndDrag();
        attempt?.Invoke();
        Check(_islands[0]==a && _islands.Count==3,"locked drop protected");
        RemoveTask(_islands[1]);
        OpenLocalVideo(clip,"Third");
        Check(!second.IsPlayingInIsland,"yield before new playback");
        await Task.Delay(1200);
        Check(!second.IsPlayingInIsland && _playerWindow!.IslandPlayer.IsPlayingInIsland,"ordinary video paused");
        _playerWindow!.SetIslandPip(true);
        await Task.Delay(300);
        Check(Park(_playerWindow.IslandPlayer),"pip park");
        await Task.Delay(500);
        Check(_islands.Count==3 && _playerWindow==null,"pip released foreground");
        var third=_islands[2];
        third.Locked=true;
        OpenTask(third,(Border)IslandRail.Children[2],false);
        await Task.Delay(480);
        Check(_playerWindow!=null && _activeIsland==third,"locked task recovered");
        _playerWindow!.RequestSeamlessClose();
        await Task.Delay(480);
        Check(_islands.Count==3 && _islands[2].Locked,"locked return");
        var swap=_islands[1];
        OpenTask(swap,(Border)IslandRail.Children[1],false);
        await Task.Delay(460);
        var peer=_islands[1];
        OpenTask(peer,(Border)_playerWindow!.IslandPlayer.RightSlot.Children[0],true);
        Check(WinUiSeamlessTransition.IsEntryMorphRunning,"side morph started");
        await Task.Delay(550);
        Check(_playerWindow==peer.Window && _islands.Count==2 && _islands[1].Window==swap.Window,"side switch");
        _playerWindow!.IslandPlayer.ReturnFromIsland();
        Check(_playerWindow==null && _islands[1].Window==peer.Window,"return to original slot");
        await Task.Delay(450);
        Check(_islands.Count==3 && _islands.Select(t=>t.Key).Distinct().Count()==3,"unique tasks");
        Check(_carryLayer==null && !WinUiSeamlessTransition.IsReturnMorphRunning && !WinUiSeamlessTransition.IsEntryMorphRunning,"layers released");
    }
}
