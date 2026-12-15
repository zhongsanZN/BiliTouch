using System;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.AppWindows;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    // Used only by the isolated --ui-audit run. Exercise the normal window lifecycle with a local clip.
    private Func<PlayerWindow,IslandTask,Task>? _flowPlayback;
    private async Task ProbeIslandFlow(string dir,string clip,Action<bool,string> check)
    {
        CoreSvc.Settings.ThemeMode=AppTheme.Light;
        CoreSvc.Settings.SkinId=WinUiThemeManager.SkinStarParty;
        CoreSvc.Settings.PlayerDefaultMaximized=true;
        WinUiThemeManager.ApplyAll();
        var vertical=Environment.GetEnvironmentVariable("BILITOUCH_MODE_PROBE");
        if (vertical!=null)
        {
            check(new AppSettings().UseWebPlayerLayout && new BiliTouch.Services.SettingsStore().UseWebPlayerLayout,"web default");
            CoreSvc.Settings.UseWebPlayerLayout=true;
            CoreSvc.Settings.PortraitVideoOptimization=true;
        }
        _flowPlayback=(window,task)=>window.PlayLocalFileAsync(vertical!=null && task.Title=="远方的灯火" ? vertical : clip,task.Title);
        static Button? Find(DependencyObject element,string name)
        {
            if (element is Button b && AutomationProperties.GetName(b)==name) return b;
            for (int i=0;i<VisualTreeHelper.GetChildrenCount(element);i++)
                if (Find(VisualTreeHelper.GetChild(element,i),name) is { } child) return child;
            return null;
        }
        static void Invoke(DependencyObject element,string name)
        {
            var button=Find(element,name) ?? throw new InvalidOperationException("Missing "+name);
            var peer=new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }
        async Task Drop(string title)
        {
            var task=IslandTask.From(new VideoItem { Bvid=title,Title=title,Author="星轨放映室",Duration="00:12",
                Cover=Path.Combine(AppContext.BaseDirectory,"Assets","Skins","HonkaiStarRail","head_myself_bg.jpg") })!;
            BeginDrag(task,null,EndDrag);
            _hit=(Border)IslandRail.Children[_islands.Count];
            var drop=DropAction();
            EndDrag();
            drop!();
            await Task.Delay(160);
        }
        if (vertical!=null)
        {
            var sample=new VideoItem { Bvid="夜航 · 星海的另一边",Title="夜航 · 星海的另一边",Author="星轨放映室",Duration="00:12",
                Cover=Path.Combine(AppContext.BaseDirectory,"Assets","Skins","HonkaiStarRail","head_myself_bg.jpg") };
            check(VideoCardPress.Resolve(60,1,true)==CardMotion.Tap,"quick tap");
            check(VideoCardPress.Resolve(110,12,false)==CardMotion.Scroll,"early motion scrolls");
            check(VideoCardPress.Resolve(750,0,false)==CardMotion.Pending,"hold keeps menu closed");
            check(VideoCardPress.Resolve(760,2,true)==CardMotion.Menu,"stationary release opens menu");
            check(VideoCardPress.Resolve(340,12,false)==CardMotion.Drag,"held press drags");
            check(VideoCardPress.Resolve(620,20,true)==CardMotion.Drag,"drag release skips menu");
            var incoming=IslandTask.From(sample)!;
            bool? choose=null;
            var actions=VideoCardContextMenuHelper.VideoActions(VideoCardContextMenuHelper.BuildFlyout(sample),()=>{},()=>choose=NeedsIslandReplacement(incoming));
            actions.Background=IslandMotion.Ink("BiliAppBackgroundBrush");
            _ghostLayer.Children.Add(actions);
            await Task.Delay(180);
            await WinUiVisualAudit.CaptureElementPngAsync(actions,Path.Combine(dir,"menu.png"));
            Invoke(actions,"超级岛");
            await Task.Delay(160);
            check(choose==false && Find(actions,"稍后再看")!=null && _islands.Count==1 && QuickSlots()[0]==incoming,"one tap fills first slot");
            _ghostLayer.Children.Remove(actions);
            var third=new IslandTask("third","第三个任务");
            PlaceIslandTask(third,null,2);
            var middle=new IslandTask("middle","中间任务");
            check(!NeedsIslandReplacement(middle) && QuickSlots()[1]==middle,"direct fill gap");
            var extra=new IslandTask("extra","新任务");
            third.Locked=true;
            check(NeedsIslandReplacement(extra) && _islands.Count==3,"full rail requires replacement");
            var slots=VideoCardContextMenuHelper.SlotPicker(this,extra,()=>{});
            slots.Background=IslandMotion.Ink("BiliAppBackgroundBrush");
            _ghostLayer.Children.Add(slots);
            await Task.Delay(160);
            await WinUiVisualAudit.CaptureElementPngAsync(slots,Path.Combine(dir,"slots.png"));
            check(Find(slots,"位置 3 第三个任务")?.IsEnabled==false,"locked replacement disabled");
            Invoke(slots,"位置 2 中间任务");
            await Task.Delay(160);
            _ghostLayer.Children.Remove(slots);
            check(QuickSlots()[1]==extra && QuickSlots()[2]==third,"replace selected only");
            _islands.RemoveRange(1,2);
            RenderIslands();
        }
        else await Drop("夜航 · 星海的另一边");
        await Drop("远方的灯火");
        if (vertical==null) await Drop("山间漫步");
        var first=_islands[0];
        var chip=(Border)IslandRail.Children[0];
        if (Environment.GetEnvironmentVariable("BILITOUCH_PULL_PROBE")=="1")
        {
            IslandRail.UpdateLayout();
            if (!WinUiSeamlessTransition.TryGetScreenPixelRect(this,chip,out var rect)) throw new InvalidOperationException("missing chip");
            File.WriteAllText(Path.Combine(dir,"input0.txt"),$"{Math.Round(rect.X+rect.Width*.5)} {Math.Round(rect.Y+rect.Height*.5)} 0");
            for (int i=0;i<300 && !_touchPeek;i++) await Task.Delay(10);
            await Task.Delay(420);
            RenderIslands();
            check(_touchPeek && _peek?.Tag==first,"touch panel survives lift and redraw");
            HidePeek();
        }
        ShowPeek(chip,first,false);
        await Task.Delay(380);
        check(_peek==null,"no premature hover");
        await Task.Delay(620);
        check(_peek?.Height==168 && first.Window==null,"queued hover full panel without stream");
        await WinUiVisualAudit.CaptureElementPngAsync(_peek!,Path.Combine(dir,"queued.png"));
        ToggleTile(first,chip,false);
        check(_peek==null,"tap collapses hover panel");
        ToggleTile(first,chip,false);
        check(IslandEndLabel(11.85,"00:12")=="00:12" && IslandEndLabel(11,"00:12")=="00:12","stable end time");
        check(_peek?.Tag==first && ForegroundPlayer==null,"tap only expands");
        if (vertical!=null)
        {
            Invoke(_peek!,"锁定音频");
            check(first.AudioLocked && !first.Locked && first.Window==null,"independent audio lock");
        }
        Invoke(_peek!,"播放");
        check(!first.Window!.AppWindow.IsVisible && !first.Window.AppWindow.IsShownInSwitchers,"never shown on audio start");
        await Task.Delay(1500);
        check(!first.Window.AppWindow.IsVisible && !first.Window.AppWindow.IsShownInSwitchers,"no shell entry during playback");
        check(first.Playing && ForegroundPlayer==null && _peek?.Tag==first,"play in background");
        if (vertical!=null)
        {
            await WinUiVisualAudit.CaptureElementPngAsync(_peek!,Path.Combine(dir,"audio.png"));
            var music=first.Window.IslandPlayer;
            HidePeek();
            OpenLocalVideo(clip,"网页");
            await Task.Delay(1250);
            var web=ForegroundPlayer!;
            check(web.IslandLayout=="Web" && web.IsPlayingInIsland && !web.IslandMuted && music.IsPlayingInIsland && !music.IslandMuted,"web and locked audio play together");
            music.ToggleIslandPlayback();
            await Task.Delay(300);
            check(!music.IsPlayingInIsland && web.IsPlayingInIsland && !web.IslandMuted,"pause leaves web playing");
            music.ToggleIslandPlayback();
            await Task.Delay(400);
            check(music.IsPlayingInIsland && !music.IslandMuted && web.IsPlayingInIsland && !web.IslandMuted,"resume leaves web audible");
            var portrait=_islands[0]==first?_islands[1]:_islands[0];
            check(portrait.Title=="远方的灯火","portrait queued");
            async Task Swap(string layout)
            {
                var src=ForegroundPlayer!;
                var tile=(Border)src.RightSlot.Children[0];
                check(tile.IsLoaded && tile.ActualWidth>4,"measured side tile");
                OpenTask(_islands[1],tile,true);
                check(WinUiSeamlessTransition.IsEntryMorphRunning,"morph to "+layout);
                for(int t=0;t<120 && IslandTransitionBusy;t++) await Task.Delay(20);
                await Task.Delay(350);
                var dst=ForegroundPlayer!;
                var stage=dst.Stage;
                check(dst!=src && dst.IslandLayout==layout && !IslandTransitionBusy,
                    $"expected {layout} actual {dst.IslandLayout} {stage.ActualWidth}x{stage.ActualHeight}");
                check(layout=="Portrait" ? stage.ActualWidth<stage.ActualHeight : stage.ActualWidth>stage.ActualHeight,"stage aspect "+layout);
            }
            await Swap("Portrait");
            var tall=ForegroundPlayer!;
            check(!tall.IslandMuted && music.IsPlayingInIsland && !music.IslandMuted,"lock survives switch");
            tall.ToggleLayoutForProbe();
            await Task.Delay(250);
            check(tall.IslandLayout=="Web" && tall.Stage.ActualWidth>tall.Stage.ActualHeight,"vertical to web");
            tall.ToggleLayoutForProbe();
            await Task.Delay(250);
            check(tall.IslandLayout=="Portrait" && tall.Stage.ActualWidth<tall.Stage.ActualHeight,"web to vertical");
            await Swap("Web");
            await Swap("Portrait");
            ExpandTile(first,(Border)ForegroundPlayer!.LeftSlot.Children[0],true);
            Invoke(_peek!,"解除音频锁定");
            await Task.Delay(300);
            check(!first.AudioLocked && !tall.IslandMuted && music.IsPlayingInIsland && !music.IslandMuted,"unlock preserves both streams");
            tall.MuteIsland();
            Invoke(_peek!,"锁定音频");
            check(first.AudioLocked && tall.IslandMuted && music.IsPlayingInIsland,"lock respects manual mute");
            Invoke(_peek!,"解除音频锁定");
            check(!first.AudioLocked && tall.IslandMuted,"unlock respects manual mute");
            HidePeek();
            tall.WheelHomePull(-240);
            check(!tall.HasHomePull,"reverse wheel ignored");
            tall.WheelHomePull(135);
            await Task.Delay(48);
            check(tall.HasHomePull && tall.HomePullScale<1,"down scroll moves live picture");
            tall.WheelHomePull(-160);
            await Task.Delay(415);
            check(!tall.HasHomePull && tall.HomePullScale==1,"wheel reversal settles");
            tall.TrackHomeDistance(85);
            tall.CancelHomePull();
            check(!tall.HasHomePull && tall.HomePullScale==1,"lost focus resets");
            bool externalTouch=Environment.GetEnvironmentVariable("BILITOUCH_PULL_PROBE")=="1";
            async Task Pull(int number,int distance)
            {
                if (!externalTouch)
                {
                    tall.TrackHomeDistance(distance);
                    await Task.Delay(65);
                    check(tall.HasHomePull && tall.HomePullScale<1,"live pull "+number);
                    tall.EndHomePointer();
                    return;
                }
                if (_playerWindow==null || !WinUiSeamlessTransition.TryGetScreenPixelRect(_playerWindow,tall.IslandBar,out var bar))
                    throw new InvalidOperationException("No visible island bar");
                File.WriteAllText(Path.Combine(dir,$"input{number}.txt"),
                    $"{Math.Round(bar.X+bar.Width*.5)} {Math.Round(bar.Y+bar.Height*.5)} {Math.Round(distance*bar.Height/30)}");
                for (int i=0;i<300 && !tall.HasHomePull;i++) await Task.Delay(10);
                check(tall.HasHomePull,"touch entered "+number);
                for (int i=0;i<300 && !tall.HomePullReleased;i++) await Task.Delay(10);
                check(tall.HomePullReleased,"touch released "+number);
            }
            await Pull(1,48);
            await Task.Delay(320);
            check(ForegroundPlayer==tall && _islands.Count==2 && !tall.HasHomePull,"pull cancellation");
            await Pull(2,92);
            await Task.Delay(205);
            check(WinUiSeamlessTransition.IsReturnMorphRunning,"pull hands off to return morph");
            await Task.Delay(695);
            check(_islands.Count==3 && ForegroundPlayer==null && !tall.HasHomePull && tall.HomePullScale==1,"portrait return");
            var returned=_islands.Single(t=>t.Window?.IslandPlayer==tall);
            OpenVideoTile(returned,(Border)IslandRail.Children[_islands.IndexOf(returned)],false);
            check(WinUiSeamlessTransition.IsEntryMorphRunning,"portrait reopen morph");
            await Task.Delay(650);
            check(ForegroundPlayer==tall && tall.IslandLayout=="Portrait","portrait restored");
            var wheelStart=Environment.TickCount64;
            for (int i=0;i<60 && ForegroundPlayer==tall;i++)
            {
                tall.WheelHomePull(i==0?240:12);
                await Task.Delay(10);
            }
            var elapsed=Environment.TickCount64-wheelStart;
            File.WriteAllText(Path.Combine(dir,"wheel-ms.txt"),elapsed.ToString());
            check(elapsed<500 && ForegroundPlayer==null && WinUiSeamlessTransition.IsReturnMorphRunning,"wheel momentum commits without waiting for idle");
            await Task.Delay(600);
            check(!tall.HasHomePull && !WinUiSeamlessTransition.IsReturnMorphRunning,"wheel settles");
            return;
        }
        Invoke(_peek!,"暂停");
        await Task.Delay(350);
        check(!first.Playing,"paused in rail");
        await WinUiVisualAudit.CaptureElementPngAsync((Border)IslandRail.Children[0],Path.Combine(dir,"pause.png"));
        Invoke(_peek!,"打开详情");
        await Task.Delay(640);
        check(ForegroundPlayer==first.Window.IslandPlayer && _islands.Count==2,"open through header");
        check(first.Window.AppWindow.IsShownInSwitchers,"visible player in switchers");
        var original=ForegroundPlayer!;
        await WinUiVisualAudit.CaptureElementPngAsync(original.IslandRoot.Children[0] as FrameworkElement ?? original,Path.Combine(dir,"header.png"));
        original.ReturnFromIsland();
        await Task.Delay(620);
        check(_playerWindow==null && _islands[0].Window==first.Window,"unlocked automatic return");
        check(!first.Window.AppWindow.IsShownInSwitchers && !first.Window.AppWindow.IsVisible,"parked player hidden");
        var target=(Border)IslandRail.Children[0];
        ToggleTile(_islands[0],target,false);
        OpenVideoTile(_islands[0],target,false);
        await Task.Delay(690);
        check(ForegroundPlayer==original && _peek==null,"double tap enters detail after tap");
        for (int i=0;i<6;i++)
        {
            var current=ForegroundPlayer!;
            var home=current.Targets.Single(b=>b.Tag is not IslandTask);
            BeginDrag(current.Snapshot(),current,EndDrag);
            var point=home.TransformToVisual(current.Ghost).TransformPoint(new Windows.Foundation.Point(home.ActualWidth/2,home.ActualHeight/2));
            MoveDragTo(point);
            var drop=DropAction();
            EndDrag();
            check(drop!=null,"center hit "+i);
            DispatcherQueue.TryEnqueue(()=>drop!());
            await Task.Delay(90);
            check(WinUiSeamlessTransition.IsReturnMorphRunning,"drag morph "+i);
            for(int k=0;k<80 && IslandTransitionBusy;k++) await Task.Delay(20);
            check(!IslandTransitionBusy && _islands.Count==3 && !first.Window.AppWindow.IsVisible &&
                !first.Window.AppWindow.IsShownInSwitchers && AppWindow.IsVisible,"drag parked "+i);
            OpenVideoTile(_islands[0],(Border)IslandRail.Children[0],false);
            for(int k=0;k<80 && IslandTransitionBusy;k++) await Task.Delay(20);
            check(!IslandTransitionBusy && ForegroundPlayer==original && first.Window.AppWindow.IsVisible &&
                first.Window.AppWindow.IsShownInSwitchers,"drag restored "+i);
        }
        for (int n=0;n<10;n++)
        {
            int index=n%2;
            var before=ForegroundPlayer!;
            var next=_islands[index];
            var tile=(Border)(index==0 ? before.LeftSlot : before.RightSlot).Children[0];
            ExpandTile(next,tile,true);
            check(_peek?.Tag==next && ForegroundPlayer==before,"side panel "+n);
            Invoke(_peek!,"打开详情");
            await Task.Delay(80);
            check(WinUiSeamlessTransition.IsEntryMorphRunning,"side animation "+n);
            OpenTask(next,tile,true);
            for (int tick=0;tick<75 && IslandTransitionBusy;tick++) await Task.Delay(20);
            check(ForegroundPlayer==next.Window?.IslandPlayer && _islands[index].Window?.IslandPlayer==before &&
                _islands.Count==2 && !IslandTransitionBusy,$"swap {n} busy={IslandTransitionBusy} count={_islands.Count} next={ForegroundPlayer==next.Window?.IslandPlayer}");
        }
        ForegroundPlayer!.ReturnFromIsland();
        await Task.Delay(550);
        var pipTask=_islands[0];
        ExpandTile(pipTask,(Border)IslandRail.Children[0],false);
        Invoke(_peek!,"打开小窗");
        await Task.Delay(510);
        var pip=ForegroundPlayer!;
        check(pip.PipActions.ActualWidth>0 && pip.PipActions.Visibility==Visibility.Visible,"pip actions visible");
        await WinUiVisualAudit.CaptureElementPngAsync(pip.PipActions,Path.Combine(dir,"pip.png"));
        Invoke(pip.PipActions,"恢复详情页");
        await Task.Delay(400);
        check(pip.PipActions.Visibility==Visibility.Collapsed && Math.Abs(pip.HomeOffset)<1,"restore centered");
        _playerWindow!.SetIslandPip(true);
        await Task.Delay(400);
        Invoke(pip.PipActions,"收回超级岛");
        await Task.Delay(650);
        check(ForegroundPlayer==null && _islands[0].Window==pipTask.Window,"pip button parks");
        OpenTask(_islands[0],(Border)IslandRail.Children[0],false,true);
        await Task.Delay(450);
        Invoke(pip.PipActions,"关闭视频");
        await Task.Delay(550);
        check(_playerWindow==null && _islands.Count==2 && !_islands.Any(t=>t.Window==pipTask.Window),"pip closes directly");
    }
}
