using System;
using System.IO;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Theme = BiliTouch.WinUI.Services.WinUiThemeManager;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private async Task ProbeIslandSkins(string dir)
    {
        // Only reached via --ui-audit and the isolated audit profile. No settings writes.
        var settings=CoreSvc.Settings;
        var saved=(settings.SkinId,settings.ThemeMode,settings.FontId,settings.SkinUseAccent);
        var board=new StackPanel {Spacing=10,Padding=new(12),HorizontalAlignment=HorizontalAlignment.Left,
            VerticalAlignment=VerticalAlignment.Top, IsHitTestVisible=false};
        Grid.SetColumnSpan(board,2);
        Canvas.SetZIndex(board,12000);
        RootGrid.Children.Add(board);
        IslandPage[] pages=[IslandPage.History,IslandPage.Dynamic,IslandPage.Favorite,IslandPage.Later,
            IslandPage.Cache,IslandPage.Messages,IslandPage.Settings];
        try
        {
            foreach(var mode in new[]{AppTheme.Light,AppTheme.Dark})
            foreach(var font in new[]{"System","HarmonyOS","JingNan"})
            {
                board.Children.Clear();
                foreach(var skin in new[]{"",Theme.SkinPhantomBlade,Theme.SkinStarParty,Theme.SkinHonkaiStarRail})
                {
                    settings.SkinId=skin;
                    settings.ThemeMode=mode;
                    settings.FontId=font;
                    settings.SkinUseAccent=true;
                    Theme.ApplyAll();
                    var row=new StackPanel { Spacing=6,Padding=new(10),Background=IslandMotion.Ink("BiliSideBarBackgroundBrush") };
                    board.Children.Add(row);
                    foreach(var (width,height) in new[]{(82,36),(76,30),(54,24)})
                    {
                        var strip=new StackPanel { Orientation=Orientation.Horizontal,Spacing=6 };
                        row.Children.Add(strip);
                        foreach(var page in pages)
                        {
                            var task=new IslandTask(page.ToString(),page==IslandPage.Favorite?"我的游戏攻略":PageIsland.Caption(page))
                                { Page=page,Locked=page==IslandPage.History };
                            strip.Children.Add(IslandMotion.TaskTile(task,width,height));
                        }
                    }
                    await Task.Delay(240);
                    row.UpdateLayout();
                    int count=0,loadedIcons=0;
                    void Verify(DependencyObject parent)
                    {
                        if (parent is Image {Visibility:Visibility.Visible,Source:BitmapSource bitmap} img &&
                            bitmap.PixelWidth>0 && img.ActualHeight>0 && img.Opacity>=.9) ++loadedIcons;
                        if (parent is TextBlock { Tag:"page-label" } tb)
                        {
                            if(tb.IsTextTrimmed || tb.FontFamily.Source!=Theme.CurrentFontFamily.Source || tb.ActualHeight<1)
                                throw new InvalidOperationException($"Invalid caption {mode} {skin} {font} {tb.Text}");
                            ++count;
                        }
                        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++) Verify(VisualTreeHelper.GetChild(parent,i));
                    }
                    Verify(row);
                    if(count!=14) throw new InvalidOperationException($"Expected 14 labels, got {count}");
                    int expected=skin switch {Theme.SkinPhantomBlade=>9,Theme.SkinStarParty=>6,Theme.SkinHonkaiStarRail=>3,_=>0};
                    if (loadedIcons!=expected) throw new InvalidOperationException($"Missing {skin} icons {loadedIcons}/{expected}");
                    var pair=new StackPanel { Orientation=Orientation.Horizontal,Spacing=9 };
                    row.Children.Add(pair);
                    foreach(var type in new[]{IslandPage.History,IslandPage.Favorite})
                    {
                        var example=new IslandTask(type.ToString(),type==IslandPage.History?"历史":"我的游戏攻略")
                            { Page=type, Locked=type==IslandPage.History };
                        var chip=IslandMotion.TaskTile(example,82,36);
                        var expanded=CreateIslandPeek(example,chip,false);
                        if (expanded.Height!=40 || expanded.RequestedTheme!=(Theme.IsDark?ElementTheme.Dark:ElementTheme.Light))
                            throw new InvalidOperationException("Incorrect page peek theme");
                        pair.Children.Add(chip);
                        pair.Children.Add(expanded);
                    }
                    await Task.Delay(90);
                    row.UpdateLayout();
                    if (font=="JingNan" && (skin==Theme.SkinPhantomBlade || skin==""))
                        await WinUiVisualAudit.CaptureElementPngAsync(pair,Path.Combine(dir,$"pair-{mode}-{skin}.png"));
                    // Preserve the actual rendered theme before applying another palette.
                    var snapshot=new RenderTargetBitmap();
                    await snapshot.RenderAsync(row);
                    board.Children.Remove(row);
                    board.Children.Add(new Image {Source=snapshot, Width=row.ActualWidth>0?row.ActualWidth:630, Stretch=Stretch.Uniform});
                    File.AppendAllText(Path.Combine(dir,"skins.txt"),$"{mode} {font} {(skin==""?"Default":skin)} {count} labels, {loadedIcons} native icons OK\n");
                }
                await Task.Delay(140);
                await WinUiVisualAudit.CaptureElementPngAsync(board,Path.Combine(dir,$"{mode}-{font}.png"));
            }
        }
        finally
        {
            RootGrid.Children.Remove(board);
            (settings.SkinId,settings.ThemeMode,settings.FontId,settings.SkinUseAccent)=saved;
            Theme.ApplyAll();
        }
    }
}
