using System;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using static BiliTouch.WinUI.IslandMotion;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private Action? _refreshPeek;
    internal static string IslandEndLabel(double duration,string? listed)
    {
        if (duration<=0) return string.IsNullOrWhiteSpace(listed) ? "--:--" : listed;
        // Cards use whole seconds. Preserve their label across fractional stream metadata.
        if (TimeSpan.TryParseExact(listed,new[]{@"m\:ss",@"mm\:ss",@"h\:mm\:ss",@"hh\:mm\:ss"},
            System.Globalization.CultureInfo.InvariantCulture,out var card) && Math.Abs(card.TotalSeconds-duration)<=1)
            return listed!;
        var total=TimeSpan.FromSeconds(Math.Ceiling(duration));
        return total.ToString(total.TotalHours>=1 ? @"h\:mm\:ss" : @"mm\:ss");
    }

    private int _peekTheme;
    private bool _peekTop;

    private static Color WithAlpha(Color color,byte alpha) => Color.FromArgb(alpha,color.R,color.G,color.B);
    private static SolidColorBrush PeekInk(byte alpha=245) =>
        new(WithAlpha(((SolidColorBrush)Ink("BiliTextPrimaryBrush")).Color,alpha));

    private static LinearGradientBrush Fade(bool vertical,params (double At,Color Color)[] stops)
    {
        var brush=new LinearGradientBrush { StartPoint=new(0,0), EndPoint=vertical ? new(0,1) : new(1,0) };
        foreach(var (at,color) in stops) brush.GradientStops.Add(new GradientStop { Offset=at,Color=color });
        return brush;
    }

    // Sample the already decoded thumbnail only once per task. Prefer a saturated midtone over white captions.
    private static async void SampleIslandCover(Image image,IslandTask task,Action<Color> paint)
    {
        if (!image.IsLoaded || image.ActualWidth<=0 || task.CoverTint.HasValue) return;
        try
        {
            var bitmap=new RenderTargetBitmap();
            await bitmap.RenderAsync(image,12,12);
            var pixels=(await bitmap.GetPixelsAsync()).ToArray();
            double best=0;
            Color? pick=null;
            for(int i=0;i+3<pixels.Length;i+=4)
            {
                int r=pixels[i+2],g=pixels[i+1],b=pixels[i];
                int hi=Math.Max(r,Math.Max(g,b)),lo=Math.Min(r,Math.Min(g,b));
                double score=(hi-lo)*(1-Math.Abs((hi+lo)/2-125)/180d);
                if (pixels[i+3]<200 || score<=best || hi-lo<28) continue;
                best=score;
                byte Tone(int c)=>(byte)(12+213*(c-lo)/(hi-lo));
                pick=Color.FromArgb(255,Tone(r),Tone(g),Tone(b));
            }
            task.CoverTint=pick;
            if (image.IsLoaded && pick is Color tint) paint(tint);
        }
        catch (Exception) { /* A thumbnail can unload during the asynchronous readback. */ }
    }

    private static Button PeekButton(string name,FrameworkElement icon,Action action)
    {
        var button=new Button { Content=icon, Background=PeekInk(0), BorderThickness=new(0),
            Padding=new(0),Width=40,Height=40,MinWidth=0,MinHeight=0,CornerRadius=new(20),
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center };
        button.Resources["ButtonBackgroundPointerOver"]=PeekInk(32);
        button.Resources["ButtonBackgroundPressed"]=PeekInk(55);
        AutomationProperties.SetName(button,name);
        ToolTipService.SetToolTip(button,name);
        button.Click+=(_,_)=>action();
        return button;
    }

    private static FontIcon PeekIcon(string glyph,double size=18) =>
        new() { Glyph=glyph,FontSize=size,Foreground=PeekInk(), FontFamily=new("Segoe Fluent Icons, Segoe MDL2 Assets") };

    private static Viewbox SkipIcon(bool forward)
    {
        var canvas=new Canvas { Width=24,Height=24 };
        var path="M2 5 Q2 3.8 3.3 4.6 L12 10.7 V5 Q12 3.8 13.3 4.6 L22.5 11.2 Q23.6 12 22.5 12.8 L13.3 19.4 Q12 20.2 12 19 V13.3 L3.3 19.4 Q2 20.2 2 19 Z";
        canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Fill=PeekInk(),
            Data=(Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),path) });
        if (!forward) canvas.RenderTransform=new ScaleTransform { ScaleX=-1,CenterX=12 };
        return new Viewbox { Child=canvas,Width=23,Height=23 };
    }

    private static Viewbox TransportIcon(bool pause)
    {
        var canvas=new Canvas { Width=24,Height=24 };
        var path=pause ? "M5 3 Q5 2 6 2 H9 Q10 2 10 3 V21 Q10 22 9 22 H6 Q5 22 5 21 Z M15 3 Q15 2 16 2 H19 Q20 2 20 3 V21 Q20 22 19 22 H16 Q15 22 15 21 Z"
            : "M5 3 Q5 1 7 2 L22 11 Q24 12 22 13 L7 22 Q5 23 5 21 Z";
        canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Fill=PeekInk(),
            Data=(Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),path) });
        return new Viewbox { Child=canvas,Width=26,Height=26 };
    }

    private Border CreateIslandPeek(IslandTask task,Border tile,bool top)
    {
        _peekTheme=_themeRevision;
        _peekTop=top;
        var player=task.Window?.IslandPlayer;
        void Run(Action action)
        {
            HidePeek();
            if (_islands.Contains(task)) action();
        }
        Border Anchor() => (top ? ForegroundPlayer?.Targets : IslandRail.Children.OfType<Border>())
            ?.FirstOrDefault(x=>x.Tag==task) ?? tile;
        void Open() => Run(()=>OpenTask(task,Anchor(),top));
        var open=PeekButton("打开详情",new Grid(),Open);
        var pin=PeekButton(task.Locked?"解锁":"锁定",PeekIcon(task.Locked?"\uE72E":"\uE785"),
            ()=>Run(()=> { task.Locked=!task.Locked; RenderIslands(); }));
        var close=task.Locked ? PeekButton("收起",PeekIcon("\uE70D"),HidePeek)
            : PeekButton("关闭任务",PeekIcon("\uE711",16),()=>Run(()=>RemoveTask(task)));
        if (task.Page!=IslandPage.None)
        {
            double width=task.Title.Length>5 ? Math.Min(284,140+task.Title.Length*15) : 202;
            return PageIsland.Create(task,width,40,open:open,pin:pin,close:close);
        }

        var dark=WinUiThemeManager.IsDark;
        var surface=new Grid { CornerRadius=new(29), RequestedTheme=dark ? ElementTheme.Dark : ElementTheme.Light };
        var basis=((SolidColorBrush)Ink("BiliCardBackgroundBrush")).Color;
        var tint=dark ? Color.FromArgb(255,20,19,25) : basis;
        var glass=new AcrylicBrush { TintColor=tint,TintOpacity=.60,FallbackColor=basis };
        surface.Background=glass;
        var glow=new Border { IsHitTestVisible=false };
        void Paint(Color color)
        {
            var full=WithAlpha(color,dark ? (byte)246 : (byte)135);
            var soft=WithAlpha(color,dark ? (byte)124 : (byte)60);
            var mist=Color.FromArgb(18,color.R,color.G,color.B);
            var wash=new RadialGradientBrush { Center=new(.17,1.17),GradientOrigin=new(.17,1.17),RadiusX=1.14,RadiusY=1 };
            wash.GradientStops.Add(new GradientStop { Offset=0,Color=full });
            wash.GradientStops.Add(new GradientStop { Offset=.35,Color=full });
            wash.GradientStops.Add(new GradientStop { Offset=.74,Color=soft });
            wash.GradientStops.Add(new GradientStop { Offset=1,Color=mist });
            glow.Background=wash;
        }
        Paint(task.CoverTint ?? WinUiThemeManager.CurrentAccent);
        surface.Children.Add(glow);
        surface.Children.Add(new Border { IsHitTestVisible=false, Background=Fade(true,
            (0,WithAlpha(tint,210)),(.28,WithAlpha(tint,172)),
            (.58,WithAlpha(tint,dark ? (byte)120 : (byte)157)),(1,WithAlpha(tint,24))) });
        var outer=new Border { Tag=task,Child=surface,Width=360,Height=168,
            CornerRadius=new(30),BorderThickness=new(1),BorderBrush=Fade(false,(0,PeekInk(65).Color),(.47,PeekInk(23).Color),(1,PeekInk(46).Color)) };
        var body=new StackPanel { Margin=new(16,14,16,0) };
        surface.Children.Add(body);
        var header=new Grid { ColumnSpacing=12,Height=53 };
        header.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
        body.Children.Add(header);
        var art=TaskTile(task,52,52,true);
        {
            art.CornerRadius=new(12);
            art.Background=PeekInk(27);
            var face=(Grid)art.Child;
            if (face.Children[0] is FontIcon icon) icon.Foreground=PeekInk();
            if (face.Children.OfType<Image>().FirstOrDefault() is { } cover)
            {
                cover.ImageOpened+=(_,_)=>SampleIslandCover(cover,task,Paint);
                cover.Loaded+=async (_,_)=>
                {
                    // A memory-cache hit can predate Loaded, or fire before the first layout.
                    await System.Threading.Tasks.Task.Delay(80);
                    if (cover.IsLoaded && !task.CoverTint.HasValue && cover.Source!=null)
                        SampleIslandCover(cover,task,Paint);
                };
            }
        }
        header.Children.Add(art);
        var info=new StackPanel { Spacing=2,VerticalAlignment=VerticalAlignment.Center };
        Grid.SetColumn(info,1);
        header.Children.Add(info);
        var title=Label(task.Title,18);
        if (string.IsNullOrWhiteSpace(CoreSvc.Settings.FontId) || CoreSvc.Settings.FontId=="System")
            title.FontWeight=Microsoft.UI.Text.FontWeights.Bold;
        title.Foreground=PeekInk();
        title.HorizontalAlignment=HorizontalAlignment.Stretch;
        info.Children.Add(title);
        var author=player?.IslandAuthor ?? task.Video?.Author;
        var sub=Label(!string.IsNullOrWhiteSpace(author) ? author :
            task.Key.StartsWith("local:") ? "本地视频" : "视频",12.5);
        sub.Foreground=PeekInk(dark ? (byte)174 : (byte)187);
        sub.HorizontalAlignment=HorizontalAlignment.Stretch;
        info.Children.Add(sub);
        open.Width=double.NaN;
        open.Height=53;
        open.HorizontalAlignment=HorizontalAlignment.Stretch;
        open.CornerRadius=new(12);
        Grid.SetColumnSpan(open,2);
        header.Children.Add(open);
        bool pip=!top;
        var expand=PeekButton(pip?"打开小窗":"打开",PeekIcon(pip?"\uEE49":"\uE8A7",16),
            ()=> { if(pip) Run(()=>OpenTask(task,Anchor(),false,true)); else Open(); });
        expand.Background=PeekInk(32);
        expand.Width=expand.Height=35;
        Grid.SetColumn(expand,2);
        header.Children.Add(expand);
        var buttons=new Grid { Height=42,Margin=new(-13,12,-13,0) };
        body.Children.Add(buttons);
        void Add(Button btn)
        {
            Grid.SetColumn(btn,buttons.Children.Count);
            buttons.ColumnDefinitions.Add(new());
            buttons.Children.Add(btn);
        }
        Add(pin);
        {
            void Skip(int delta)
            {
                if (task.Window?.IslandPlayer is { } current) current.SeekIsland(current.IslandSeconds+delta);
            }
            var back=PeekButton("后退 10 秒",SkipIcon(false),()=>Skip(-10));
            Add(back);
            bool playing=task.Playing;
            var play=PeekButton(playing?"暂停":"播放",TransportIcon(playing),()=>
            {
                if (!_islands.Contains(task)) return;
                if (task.Window==null) StartIslandPlayback(task);
                else task.Window.IslandPlayer.ToggleIslandPlayback();
            });
            Add(play);
            var forward=PeekButton("前进 10 秒",SkipIcon(true),()=>Skip(10));
            Add(forward);
            var refresh=IslandTimeline(body,task);
            _refreshPeek=()=>
            {
                if (playing!=task.Playing)
                {
                    playing=task.Playing;
                    play.Content=TransportIcon(playing);
                    AutomationProperties.SetName(play,playing?"暂停":"播放");
                    ToolTipService.SetToolTip(play,playing?"暂停":"播放");
                }
                bool ready=task.Window?.IslandPlayer.IslandDuration>0;
                back.IsEnabled=forward.IsEnabled=ready;
                back.Opacity=forward.Opacity=ready ? 1 : .42;
                refresh();
            };
            _refreshPeek();
        }
        Add(close);
        return outer;
    }

    private Action IslandTimeline(StackPanel body, IslandTask task)
    {
        var row=new Grid { Height=31,ColumnSpacing=10,Margin=new(6,1,6,0) };
        row.ColumnDefinitions.Add(new() {Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() {Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new() {Width=GridLength.Auto});
        body.Children.Add(row);
        var speaker=PeekIcon("\uE767",14);
        speaker.Margin=new(-4,0,0,0);
        var latch=PeekIcon("\uE785",9);
        latch.HorizontalAlignment=HorizontalAlignment.Right;
        latch.VerticalAlignment=VerticalAlignment.Bottom;
        var glyph=new Grid { Width=23,Height=20 };
        glyph.Children.Add(speaker);
        glyph.Children.Add(latch);
        var audio=PeekButton("锁定音频",glyph,()=>ToggleAudioLock(task));
        audio.Width=audio.Height=28;
        Grid.SetColumn(audio,3);
        row.Children.Add(audio);
        bool? lastLock=null;
        void SyncLock()
        {
            if (lastLock==task.AudioLocked) return;
            lastLock=task.AudioLocked;
            var label=task.AudioLocked ? "解除音频锁定" : "锁定音频";
            AutomationProperties.SetName(audio,label);
            ToolTipService.SetToolTip(audio,task.AudioLocked ? label : "锁定此视频的音频，其他视频播放时不中断");
            latch.Glyph=task.AudioLocked ? "\uE72E" : "\uE785";
            audio.Background=PeekInk(task.AudioLocked ? (byte)46 : (byte)0);
        }
        var now=Label("",12.5);
        var end=Label("",12.5);
        now.Foreground=end.Foreground=PeekInk(205);
        Grid.SetColumn(end,2);
        row.Children.Add(now);
        row.Children.Add(end);
        var track=new Grid();
        Grid.SetColumn(track,1);
        row.Children.Add(track);
        var line=new Grid { Height=6,CornerRadius=new(3),Background=PeekInk(62),Margin=new(6,0,6,0) };
        track.Children.Add(line);
        // Light mode keeps a dark halo, while dark mode uses a luminous tip.
        var tip=WinUiThemeManager.IsDark ? Microsoft.UI.Colors.White : PeekInk().Color;
        var fill=new Border { HorizontalAlignment=HorizontalAlignment.Left,CornerRadius=new(3),
            Background=Fade(false,(0,PeekInk(159).Color),(.76,PeekInk(197).Color),(1,tip)) };
        line.Children.Add(fill);
        var halo=new RadialGradientBrush();
        halo.GradientStops.Add(new GradientStop { Offset=0,Color=WithAlpha(tip,206) });
        halo.GradientStops.Add(new GradientStop { Offset=.38,Color=WithAlpha(tip,68) });
        halo.GradientStops.Add(new GradientStop { Offset=1,Color=WithAlpha(tip,0) });
        var light=new Border { Width=36,Height=15,Background=halo,IsHitTestVisible=false,
            HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Center };
        track.Children.Add(light);
        var slider=new Slider { Minimum=0,Maximum=1000,StepFrequency=1,SmallChange=10,LargeChange=100,
            Opacity=0,IsThumbToolTipEnabled=false,VerticalAlignment=VerticalAlignment.Center };
        AutomationProperties.SetName(slider,"视频进度");
        track.Children.Add(slider);
        static string Clock(double sec) => TimeSpan.FromSeconds(Math.Max(0,sec)).ToString(sec>=3600?@"h\:mm\:ss":@"mm\:ss");
        double lastDuration=-1;
        bool updating=false;
        var commit=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(125) };
        void Draw()
        {
            var duration=task.Window?.IslandPlayer.IslandDuration ?? 0;
            now.Text=Clock(duration*slider.Value/1000);
            if (duration!=lastDuration)
            {
                lastDuration=duration;
                end.Text=IslandEndLabel(duration,task.Video?.Duration);
            }
            fill.Width=Math.Min(line.ActualWidth,Math.Max(6,line.ActualWidth*slider.Value/1000));
            light.Translation=new((float)fill.Width-16,0,0);
        }
        commit.Tick+=(_,_)=> { commit.Stop(); if (slider.IsLoaded && task.Window?.IslandPlayer is { } current) current.SeekIsland(current.IslandDuration*slider.Value/1000); };
        slider.Unloaded+=(_,_)=>commit.Stop();
        slider.ValueChanged+=(_,_)=>{
            Draw();
            if (updating) return;
            commit.Stop();
            commit.Start();
        };
        line.SizeChanged+=(_,_)=>Draw();
        void Sync()
        {
            SyncLock();
            if (commit.IsEnabled) return;
            updating=true;
            slider.IsEnabled=task.Window?.IslandPlayer.IslandDuration>0;
            slider.Value=(task.Window?.IslandPlayer.IslandProgress ?? 0)*1000;
            updating=false;
            Draw();
        }
        Sync();
        return Sync;
    }
}
