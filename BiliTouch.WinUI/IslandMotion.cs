using System;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using BiliTouch.WinUI.Services;
using Windows.Foundation;

namespace BiliTouch.WinUI;

internal static class IslandMotion
{
    internal static Brush Ink(string name) => (Brush)Application.Current.Resources[name];
    internal static TextBlock Label(string text, double size = 12) => new()
    {
        Text = text, FontSize = size, FontFamily = WinUiThemeManager.CurrentFontFamily,
        FontWeight = CoreSvc.Settings.FontId is "JingNan" or "BoBoHei" or "HarmonyOS"
            ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ink("BiliTextPrimaryBrush")
    };
    internal static Border TaskTile(IslandTask task,double width,double height,bool preview=false,ImageSource? source=null)
    {
        if (task.Page!=IslandPage.None) return PageIsland.Create(task,width,height,preview);
        var tile = Tile(source==null ? task.Cover : null,task.Title,width,height);
        var face=(Grid)tile.Child;
        if (source!=null) face.Children.Add(new Image { Source=source,Stretch=Stretch.UniformToFill });
        if (preview)
        {
            face.Children[0]=new FontIcon { Glyph="\uE714",FontSize=19,Foreground=Ink("BiliAccentBrush") };
            tile.CornerRadius=new(10);
        }
        else
        {
            // Keep the cover legible on the left and reserve a quiet area for status.
            var accent = WinUiThemeManager.CurrentAccent;
            var shade = new LinearGradientBrush { StartPoint=new(0,.5),EndPoint=new(1,.5) };
            void Stop(double offset, byte alpha) => shade.GradientStops.Add(new GradientStop {
                Offset=offset, Color=Windows.UI.Color.FromArgb(alpha,(byte)(9+accent.R/9),
                    (byte)(12+accent.G/9),(byte)(18+accent.B/9)) });
            Stop(0,0);
            Stop(.26,8);
            Stop(.56,94);
            Stop(.80,209);
            Stop(1,250);
            face.Children.Add(new Border { Background=shade,IsHitTestVisible=false });
            if (task.Window!=null && face.Children[0] is TextBlock caption)
            {
                caption.Margin=new Thickness(task.Locked ? 21 : 7,0,24,0);
                caption.Foreground=new SolidColorBrush(Colors.White);
                tile.Background=new SolidColorBrush(shade.GradientStops.Last().Color);
            }
            Badge(face,task,width);
        }
        return tile;
    }
    internal static Border Tile(string? url, string title, double width, double height)
    {
        var face = new Grid();
        var caption=Label(title,11);
        caption.Margin=new Thickness(6,0,6,0);
        face.Children.Add(caption);
        if (!string.IsNullOrWhiteSpace(url))
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(img, 240);
            WinUiImageCache.SetUrl(img, url);
            face.Children.Add(img);
        }
        return new Border { Width = width, Height = height, CornerRadius = new(height / 2),
            Background = Ink("BiliFloatingFillBrush"), Child = face };
    }
    internal static void Spring(FrameworkElement el, float to, float? from = null)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        v.CenterPoint = new((float)el.Width / 2, (float)el.Height / 2, 0);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.Duration = TimeSpan.FromMilliseconds(from.HasValue ? 310 : 160);
        if (from.HasValue) a.InsertKeyFrame(0, new(from.Value, from.Value, 1));
        var ease = v.Compositor.CreateCubicBezierEasingFunction(new(.18f,.8f), new(.28f,1.18f));
        a.InsertKeyFrame(1,new(to,to,1),ease);
        v.StartAnimation("Scale", a);
    }
    internal static void Badge(Grid face, IslandTask task, double width)
    {
        if (task.Locked)
        {
            var l = Label("\uE72E", 10);
            l.FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
            l.Foreground = new SolidColorBrush(Colors.White);
            face.Children.Add(new Border { Child = l, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(180,14,17,23)),
                Width = 15, Height = 15, CornerRadius = new(8), HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, Margin = new(5,0,0,0) });
        }
        if (task.Window == null) return;
        var player = task.Window.IslandPlayer;
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (task.Playing && !player.IslandMuted)
        {
            for (int i = 0; i < 4; i++)
            {
                var b = new Border { Width = 2, Height = 10, CornerRadius = new(1), Background = new SolidColorBrush(Colors.White) };
                bars.Children.Add(b);
                var v = ElementCompositionPreview.GetElementVisual(b);
                v.CenterPoint = new(1,5,0);
                var a = v.Compositor.CreateScalarKeyFrameAnimation();
                a.InsertKeyFrame(0, .3f); a.InsertKeyFrame(.5f, 1); a.InsertKeyFrame(1,.3f);
                a.Duration = TimeSpan.FromMilliseconds(480 + 83*i);
                a.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
                v.StartAnimation("Scale.Y", a);
            }
        }
        else
        {
            var icon = Label(task.Playing ? "\uE74F" : "\uE769",12);
            icon.FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
            icon.Foreground = new SolidColorBrush(Colors.White);
            bars.Children.Add(icon);
        }
        face.Children.Add(new Border { Child = bars, Width = 22, Height = 15, CornerRadius = new(8),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new(0,0,5,0) });
        face.Children.Add(new Border { Tag = "island-progress", Height = 2, Background = Ink("BiliAccentBrush"), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new(12,0,0,1), Width = Math.Max(0, width - 24) * player.IslandProgress });
    }

    // Capture only after movement. A stationary right click keeps the existing context menu.
    internal static void Attach(FrameworkElement source, Func<IslandTask?> get, Controls.PlayerView? player = null)
    {
        Point start = default;
        MainWindow? owner = null;
        UIElement? root = null;
        Pointer? active = null;
        IslandTask? drag = null;
        long suppressed = 0;
        PointerEventHandler move = null!, release = null!, cancel = null!;
        move = Move;
        release = Release;
        cancel = CancelPointer;
        void Cancel()
        {
            if (root == null || active == null) return;
            var surface = root;
            var pointer = active;
            root = null;
            active = null;
            surface.RemoveHandler(UIElement.PointerMovedEvent, move);
            surface.RemoveHandler(UIElement.PointerReleasedEvent, release);
            surface.RemoveHandler(UIElement.PointerCanceledEvent, cancel);
            surface.PointerCaptureLost -= Lost;
            surface.PointerExited -= Exit;
            if (drag == null) return;
            suppressed = Environment.TickCount64;
            drag = null;
            owner?.EndDrag();
            surface.ReleasePointerCapture(pointer);
        }
        void CancelPointer(object sender, PointerRoutedEventArgs e)
        {
            if (active?.PointerId == e.Pointer.PointerId) Cancel();
        }
        void Exit(object sender, PointerRoutedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, root) && drag == null) CancelPointer(sender,e);
        }
        void Lost(object sender, PointerRoutedEventArgs e)
        {
            // A ButtonBase or TextBox may lose *its own* capture during the
            // transfer. Keep the root subscription until this press ends.
            if (!ReferenceEquals(e.OriginalSource,root) || active?.PointerId != e.Pointer.PointerId) return;
            var properties = e.GetCurrentPoint(root).Properties;
            // Some mouse drivers report capture loss before PointerReleased, with
            // PointerUpdateKind.Other. Only commit an actual button-up on a live drag.
            if (drag != null && !properties.IsCanceled && !properties.IsRightButtonPressed &&
                properties.PointerUpdateKind is Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased or
                    Microsoft.UI.Input.PointerUpdateKind.Other)
                Release(sender,e);
            else Cancel();
        }
        void Release(object sender, PointerRoutedEventArgs e)
        {
            if (active?.PointerId != e.Pointer.PointerId || owner == null) return;
            if (drag == null) { Cancel(); return; }
            e.Handled = true;
            owner.MoveDrag(e);
            var apply = owner.DropAction();
            Cancel();
            if (apply != null) source.DispatcherQueue.TryEnqueue(() => apply());
        }
        void Move(object sender, PointerRoutedEventArgs e)
        {
            if (root == null || active?.PointerId != e.Pointer.PointerId || owner == null) return;
            var p = e.GetCurrentPoint(root);
            if (!p.Properties.IsRightButtonPressed) { Release(sender,e); return; }
            if (drag == null)
            {
                if (Math.Abs(p.Position.X-start.X)+Math.Abs(p.Position.Y-start.Y)<6) return;
                var item = get();
                if (item == null) { Cancel(); return; }
                root.CapturePointer(e.Pointer);
                if (root == null) return;
                drag = item;
                owner.BeginDrag(item, player, Cancel);
                (root as FrameworkElement)?.UpdateLayout();
            }
            suppressed = Environment.TickCount64;
            owner.MoveDrag(e);
            e.Handled = true;
        }
        source.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_,e) =>
        {
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                !e.GetCurrentPoint(source).Properties.IsRightButtonPressed) return;
            Cancel();
            owner = Helpers.WinUiSeamlessTransition.MainWindow as MainWindow;
            var xamlRoot = source.XamlRoot;
            if (owner == null || xamlRoot?.Content is not UIElement content ||
                (player == null && owner.Content?.XamlRoot != xamlRoot)) return;
            root = content;
            active = e.Pointer;
            start = e.GetCurrentPoint(root).Position;
            root.AddHandler(UIElement.PointerMovedEvent, move, true);
            root.AddHandler(UIElement.PointerReleasedEvent, release, true);
            root.AddHandler(UIElement.PointerCanceledEvent, cancel, true);
            root.PointerCaptureLost += Lost;
            root.PointerExited += Exit;
        }), true);
        source.Unloaded += (_,_) => Cancel();
        source.RightTapped += (_,e) => { if (drag != null || Environment.TickCount64 - suppressed < 180) e.Handled = true; };
    }
}
