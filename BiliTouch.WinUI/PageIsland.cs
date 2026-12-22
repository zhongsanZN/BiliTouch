using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Services;
using Theme = BiliTouch.WinUI.Services.WinUiThemeManager;
using static BiliTouch.WinUI.IslandMotion;

namespace BiliTouch.WinUI;

internal enum IslandPage { None, History, Favorite, Later, Cache, Dynamic, Post, Messages, Settings, Search, Mine, Home }

// One renderer for sidebar, title bar, previews and the two moving replicas.
internal static class PageIsland
{
    internal static string Caption(IslandPage page) => page switch
    {
        IslandPage.History => "历史", IslandPage.Favorite => "收藏",
        IslandPage.Later => "稍后", IslandPage.Cache => "缓存",
        IslandPage.Dynamic or IslandPage.Post => "动态", IslandPage.Messages => "消息",
        IslandPage.Search => "搜索", IslandPage.Mine => "我的", IslandPage.Home => "首页",
        IslandPage.Settings => "设置", _ => ""
    };

    private static Color Mix(Color a, Color b, double amount, byte alpha=255)
    {
        byte Blend(byte x,byte y) => (byte)Math.Round(x+(y-x)*amount);
        return Color.FromArgb(alpha,Blend(a.R,b.R),Blend(a.G,b.G),Blend(a.B,b.B));
    }

    private static LinearGradientBrush Wash(Color start,Color end)
    {
        var brush = new LinearGradientBrush { StartPoint=new(0,0),EndPoint=new(1,.65) };
        brush.GradientStops.Add(new GradientStop { Offset=0,Color=start });
        brush.GradientStops.Add(new GradientStop { Offset=1,Color=end });
        return brush;
    }

    internal static Border Create(IslandTask task,double width,double height,bool iconOnly=false,
        Button? open=null,Button? pin=null,Button? close=null)
    {
        var page=task.Page;
        var dark=Theme.IsDark;
        var accent=Theme.CurrentAccent;
        var basis=((SolidColorBrush)Ink("BiliCardBackgroundBrush")).Color;
        var text=((SolidColorBrush)Ink("BiliTextPrimaryBrush")).Color;
        var tint=Mix(accent,text,dark ? .34 : .36);
        var glyphInk=new SolidColorBrush(tint);
        var dense=width<63 || height<24;
        var locked=task.Locked && !iconOnly;
        double size=Math.Min(height-5, dense ? 18 : height>=34 ? 20 : 18);
        var face=new Grid();
        var shell=new Border
        {
            Child=face, Width=width,Height=height,CornerRadius=new(height/2),
            Background=Wash(Mix(basis,accent,dark ? .22 : .15,250),Mix(basis,accent,dark ? .055 : .025,243)),
            BorderThickness=new(1),
            BorderBrush=Wash(Mix(accent,text,.12,locked?(byte)165:(byte)92),Mix(accent,text,.18,locked?(byte)112:(byte)38))
        };
        if (Theme.IsPhantomBlade && Theme.GetSkinImage("foil") is { } foil)
        {
            // Reuse the rail texture without allocating a canvas or decoding per tile.
            face.Children.Add(new Image {Source=foil,Stretch=Stretch.UniformToFill,
                Opacity=dark ? .095 : .12, IsHitTestVisible=false });
        }
        if (open!=null && pin!=null && close!=null)
        {
            var heading=page switch
            {
                IslandPage.History=>"历史记录",IslandPage.Later=>"稍后再看",IslandPage.Cache=>"离线缓存",
                _=>task.Title
            };
            var layout=new Grid { Margin=new(5,0,6,0) };
            layout.ColumnDefinitions.Add(new());
            layout.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
            layout.ColumnDefinitions.Add(new() { Width=GridLength.Auto });
            var content=new StackPanel { Orientation=Orientation.Horizontal,Spacing=7,Margin=new(6,0,5,0) };
            content.Children.Add(Icon(task,21,glyphInk));
            var name=Label(heading,14);
            name.CharacterSpacing=20;
            name.MaxWidth=width-128;
            content.Children.Add(name);
            open.Content=content;
            open.Width=double.NaN;
            open.Height=height-6;
            open.HorizontalAlignment=HorizontalAlignment.Stretch;
            open.HorizontalContentAlignment=HorizontalAlignment.Left;
            ToolTipService.SetToolTip(open,heading);
            foreach(var btn in new[]{pin,close})
            {
                btn.Width=btn.Height=32;
                if (btn.Content is FontIcon symbol)
                {
                    symbol.FontSize=14;
                    symbol.Foreground=btn==pin ? glyphInk : Ink("BiliTextPrimaryBrush");
                }
            }
            Grid.SetColumn(pin,1);
            Grid.SetColumn(close,2);
            layout.Children.Add(open);
            layout.Children.Add(pin);
            layout.Children.Add(close);
            face.Children.Add(layout);
            shell.Tag=task;
            shell.RequestedTheme=dark ? ElementTheme.Dark : ElementTheme.Light;
            return shell;
        }
        var row=new StackPanel { Orientation=Orientation.Horizontal,Spacing=locked?4:5,
            VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center };
        face.Children.Add(row);
        row.Children.Add(Icon(task,iconOnly?Math.Min(24,height-5):size,glyphInk));
        if (!dense && !iconOnly)
        {
            var shortName=Caption(page);
            if (page==IslandPage.Favorite && task.Title.Length is 1 or 2) shortName=task.Title;
            var label=Label(shortName,locked && width<78 ? 12 : 13);
            label.CharacterSpacing=20;
            label.Tag="page-label";
            row.Children.Add(label);
        }
        if (locked)
        {
            row.Children.Add(Vector("M6 10 H18 V20 H6 Z M8 10 V7 A4 4 0 0 1 16 7 V10 M12 14 V16",
                Math.Min(height-6,13),glyphInk,2.4));
        }
        return shell;
    }

    private static FrameworkElement Icon(IslandTask task,double size,Brush tint)
    {
        var page=task.Page;
        var fallback=Vector(PathFor(page),size,tint,Theme.IsPhantomBlade?2.15:1.95);
        if (page==IslandPage.Post && !string.IsNullOrWhiteSpace(task.Cover))
        {
            var avatar=new Image { Stretch=Stretch.UniformToFill };
            var body=new Grid();
            body.Children.Add(fallback);
            body.Children.Add(avatar);
            avatar.ImageOpened += (_,_)=>fallback.Visibility=Visibility.Collapsed;
            WinUiImageCache.SetDecodeWidth(avatar,80);
            WinUiImageCache.SetUrl(avatar,task.Cover);
            return new Border { Child=body, Width=size,Height=size,CornerRadius=new(size/2) };
        }
        if (Theme.IsPhantomBlade && page is IslandPage.Settings or IslandPage.Dynamic or IslandPage.Favorite)
        {
            return new SkinGlyphControl { Kind=page.ToString(),IconSize=size,Width=size,Height=size,
                Tint=tint,FallbackContent=fallback };
        }
        var asset=page switch
        {
            IslandPage.Dynamic when Theme.IsStarParty => "tail_icon_dynamic",
            IslandPage.Favorite when Theme.IsStarParty || Theme.IsHonkaiStarRail => "action_favorite",
            _ => null
        };
        if (asset==null || Theme.GetSkinImage(asset) is not BitmapImage bmp) return fallback;
        // Cached transparent PNGs can already be decoded before Loaded; never draw a second glyph behind them.
        var host=new Border { Width=size+3,Height=size+3 };
        var img=new Image { Stretch=Stretch.Uniform };
        img.ImageFailed += (_,_)=>host.Child=fallback;
        host.Child=img;
        img.Source=bmp;
        return host;
    }

    private static Viewbox Vector(string data,double size,Brush brush,double thickness)
    {
        bool pinwheel=data==BiliIcons.DynamicPath;
        var art=new Canvas { Width=pinwheel?20:24, Height=pinwheel?21:24 };
        art.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data=(Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry),data),Stroke=brush,
            StrokeThickness=pinwheel ? 1.55 : thickness,StrokeLineJoin=PenLineJoin.Round,
            StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round
        });
        return new Viewbox { Child=art,Width=size,Height=size,Stretch=Stretch.Uniform };
    }

    // The app pinwheel keeps its native coordinates. Other outlines use a 24 unit box.
    private static string PathFor(IslandPage page) => page switch
    {
        IslandPage.Search => "M16 16 L22 22 M18 10 A8 8 0 1 1 2 10 A8 8 0 1 1 18 10",
        IslandPage.Home => "M3 10 L12 2 L21 10 V21 H15 V15 H9 V21 H3 Z",
        IslandPage.Mine => "M17 7 A5 5 0 1 1 7 7 A5 5 0 1 1 17 7 M3 22 Q3 14 12 14 Q21 14 21 22",
        IslandPage.History when Theme.IsPhantomBlade =>
            "M3 10 A9 9 0 1 1 4 16 M2 6 L3 11 L8 10 M12 5 L12 12 L17 15 M9 3 L12 1 L15 3",
        IslandPage.History => "M3 10 A9 9 0 1 1 4 16 M2.5 5.5 V10.5 H7.5 M12 7 V12 L16 14",
        IslandPage.Favorite => "M12 2.5 L15 8.5 L22 9.5 L17 14.5 L18 21 L12 18 L6 21 L7 14.5 L2 9.5 L9 8.5 Z",
        IslandPage.Later when Theme.IsPhantomBlade => "M5 3 H19 M5 21 H19 M7 4 Q7 9 12 12 Q17 15 17 20 M17 4 Q17 9 12 12 Q7 15 7 20 M9 7 H15 M10 17 H14",
        IslandPage.Later => "M6 3 H18 Q20 3 20 5 V21 L12 16.5 L4 21 V5 Q4 3 6 3 Z M9 9 H15 M12 6 V12",
        IslandPage.Cache when Theme.IsPhantomBlade => "M12 2 V15 M7 10 L12 15 L17 10 M3 14 L5 20 H19 L21 14 M2 17 H5 M19 17 H22",
        IslandPage.Cache => "M12 3 V15 M7 10 L12 15 L17 10 M3 15 V18 Q3 21 6 21 H18 Q21 21 21 18 V15",
        IslandPage.Messages when Theme.IsPhantomBlade => "M3 5 H21 V19 H3 Z M3 6 L10 12 M21 6 L14 12 M3 19 L9 13 M21 19 L15 13 M12 10 L15 13 L12 16 L9 13 Z",
        IslandPage.Messages => "M5 5 H19 Q22 5 22 8 V16 Q22 19 19 19 H5 Q2 19 2 16 V8 Q2 5 5 5 Z M3 7 L12 13 L21 7",
        IslandPage.Settings => "M9 4 L10 2 H14 L15 4 L18 5 L20 5 L22 9 L20 11 V13 L22 15 L20 19 L17 19 L15 20 L14 22 H10 L9 20 L6 19 L4 19 L2 15 L4 13 V11 L2 9 L4 5 L7 5 Z M15.5 12 A3.5 3.5 0 1 1 8.5 12 A3.5 3.5 0 1 1 15.5 12",
        _ => BiliIcons.DynamicPath
    };
}
