using System;
using System.Linq;
using System.Windows.Input;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;
using static BiliTouch.WinUI.IslandMotion;

namespace BiliTouch.WinUI.Helpers;

public static partial class VideoCardContextMenuHelper
{
    private sealed class MenuAction(Action run) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add {} remove {} }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }

    private static Button ActionButton(string name, object face, Action run)
    {
        var button=new Button { Content=face, Padding=new Thickness(8,5,8,5), BorderThickness=new Thickness(0),
            CornerRadius=new CornerRadius(9), HorizontalAlignment=HorizontalAlignment.Stretch,
            Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        AutomationProperties.SetName(button,name);
        button.Click+=(_,_)=>run();
        return button;
    }

    internal static StackPanel VideoActions(MenuFlyout menu,Action dismiss,Action choose)
    {
        var panel=new StackPanel { Width=246,Spacing=2 };
        var shortcuts=new Grid { ColumnSpacing=4 };
        panel.Children.Add(shortcuts);
        void Primary(string title,string glyph,Action action)
        {
            var content=new StackPanel { Spacing=6 };
            if (title=="超级岛")
            {
                var capsule=new Border { Width=27,Height=16,CornerRadius=new CornerRadius(8),
                    BorderBrush=Ink("BiliAccentTextBrush"),BorderThickness=new Thickness(2),Margin=new Thickness(0,3,0,2),
                    Child=new Border { Width=6,Height=6,CornerRadius=new CornerRadius(3),Background=Ink("BiliAccentTextBrush"),
                        HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(3,0,0,0) } };
                content.Children.Add(capsule);
            }
            else content.Children.Add(new FontIcon { Glyph=glyph,FontSize=21,Foreground=Ink("BiliAccentTextBrush") });
            content.Children.Add(Label(title,12));
            var button=ActionButton(title,content,action);
            button.Height=66;
            button.Background=Ink("BiliControlFillDefaultBrush");
            Grid.SetColumn(button,shortcuts.ColumnDefinitions.Count);
            shortcuts.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            shortcuts.Children.Add(button);
        }
        Primary("超级岛","\uE91B",choose);
        var commands=menu.Items.OfType<MenuFlyoutItem>().ToArray();
        void Run(MenuFlyoutItem cmd) { dismiss(); cmd.Command?.Execute(null); }
        var later=commands.FirstOrDefault(c=>c.Text=="加入稍后再看");
        var copy=commands.FirstOrDefault(c=>c.Text=="复制链接");
        if (later!=null) Primary("稍后再看","\uE823",()=>Run(later));
        if (copy!=null) Primary("复制链接","\uE8C8",()=>Run(copy));
        bool divider=true;
        foreach (var entry in menu.Items)
        {
            if (entry is not MenuFlyoutItem cmd) { divider=true; continue; }
            if (cmd==later || cmd==copy) continue;
            if (divider) panel.Children.Add(new Border { Height=1,Margin=new Thickness(5,4,5,4),Background=Ink("BiliDividerBrush") });
            divider=false;
            var row=new Grid { ColumnSpacing=12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new FontIcon { Glyph=(cmd.Icon as FontIcon)?.Glyph??"", FontSize=16 });
            var label=Label(cmd.Text,14);
            label.HorizontalAlignment=HorizontalAlignment.Left;
            Grid.SetColumn(label,1);
            row.Children.Add(label);
            var button=ActionButton(cmd.Text,row,()=>Run(cmd));
            button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            button.MinHeight=36;
            panel.Children.Add(button);
        }
        return panel;
    }

    internal static StackPanel SlotPicker(MainWindow owner,IslandTask incoming,Action dismiss)
    {
        var panel=new StackPanel { Width=236,Spacing=5 };
        var caption=Label("选择要替换的任务",15);
        caption.Margin=new Thickness(0,2,0,6);
        panel.Children.Add(caption);
        var slots=owner.QuickSlots();
        for (int i=0;i<owner.QuickCapacity;i++)
        {
            var position=i;
            var target=slots[i];
            var face=new StackPanel { Orientation=Orientation.Horizontal,Spacing=12 };
            if (target==null) continue;
            face.Children.Add(TaskTile(target,64,36));
            var info=new StackPanel { Width=132,Spacing=2,VerticalAlignment=VerticalAlignment.Center };
            var title=Label(target.Title,13);
            title.HorizontalAlignment=HorizontalAlignment.Left;
            info.Children.Add(title);
            var status=Label(target.Locked ? "已锁定" : "替换此任务",11);
            status.Opacity=.68;
            status.HorizontalAlignment=HorizontalAlignment.Left;
            info.Children.Add(status);
            face.Children.Add(info);
            var button=ActionButton($"位置 {i+1} {title.Text}",face,()=>{dismiss();owner.PlaceIslandTask(incoming,target,position);});
            button.Background=Ink("BiliControlFillDefaultBrush");
            button.IsEnabled=!target.Locked;
            panel.Children.Add(button);
        }
        return panel;
    }

    private static void ShowVideoActions(FrameworkElement anchor,Point? position,MenuFlyout menu,MainWindow owner,IslandTask task)
    {
        var flyout=new Flyout();
        bool picking=false;
        var actions=VideoActions(menu,flyout.Hide,()=>{picking=true;flyout.Hide();});
        if (!string.IsNullOrWhiteSpace(task.Title))
        {
            var heading=new TextBlock { Text=task.Title, TextWrapping=TextWrapping.Wrap,
                FontSize=13, Margin=new Thickness(8,4,8,8) };
            heading.Measure(new Size(actions.Width, double.PositiveInfinity));
            if (heading.DesiredSize.Height > 36) actions.Children.Insert(0,heading);
        }
        flyout.Content=new ScrollViewer { VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            MaxHeight=Math.Max(100,anchor.XamlRoot.Size.Height-80), Content=actions };
        flyout.Closed+=(_,_)=>{
            if (!picking || !owner.NeedsIslandReplacement(task) || anchor.XamlRoot==null) return;
            var picker=new Flyout();
            picker.Content=SlotPicker(owner,task,picker.Hide);
            var root=anchor.XamlRoot;
            var right=anchor.TransformToVisual(root.Content).TransformPoint(new Point(anchor.ActualWidth,0)).X;
            picker.ShowAt(anchor,new FlyoutShowOptions { Placement=root.Size.Width-right>=286 ?
                FlyoutPlacementMode.RightEdgeAlignedTop : FlyoutPlacementMode.LeftEdgeAlignedTop });
        };
        if (position is Point pt && double.IsFinite(pt.X) && double.IsFinite(pt.Y))
            flyout.ShowAt(anchor,new FlyoutShowOptions { Position=pt });
        else if (anchor.XamlRoot is { } root)
        {
            var origin = anchor.TransformToVisual(root.Content).TransformPoint(new Point(0, 0));
            var right = root.Size.Width - origin.X - anchor.ActualWidth;
            var placement = right >= 286 ? FlyoutPlacementMode.RightEdgeAlignedTop
                : origin.X >= 286 ? FlyoutPlacementMode.LeftEdgeAlignedTop
                : origin.Y > root.Size.Height / 2 ? FlyoutPlacementMode.Top : FlyoutPlacementMode.Bottom;
            flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = placement });
        }
    }
}
