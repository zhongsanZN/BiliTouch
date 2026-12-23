using System.Runtime.CompilerServices;
using BiliTouch.Services;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

// 用于列表、弹出菜单和顶栏。每个窗口只留一个短反馈，列表回收或滚走时立即撤下。
internal static class ActionReaction
{
    private static readonly ConditionalWeakTable<XamlRoot, Action> Active = new();

    internal static bool Show(FrameworkElement? anchor, BrandCue cue)
    {
        const double size = 48, gap = 5;
        if (!WinUiThemeReactionHost.DefaultEnabled || BrandMotion.ActionClip(cue) is not { } clip ||
            anchor?.XamlRoot is not { } root || !anchor.IsLoaded || anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0 ||
            anchor.Visibility != Visibility.Visible || root.Size.Width < size + 2 * gap || root.Size.Height < size + 2 * gap) return false;

        Rect Bounds() => anchor.TransformToVisual(null).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        Rect bounds;
        try { bounds = Bounds(); }
        catch (ArgumentException) { return false; }
        if (bounds.Right <= 0 || bounds.Bottom <= 0 || bounds.Left >= root.Size.Width || bounds.Top >= root.Size.Height) return false;
        if (Active.TryGetValue(root, out var previous)) previous();
        var mark = new BrandMark();
        var popup = new Popup
        {
            XamlRoot = root, IsHitTestVisible = false,
            Child = new Viewbox { Width = size, Height = size, Child = mark, IsHitTestVisible = false },
            HorizontalOffset = Math.Clamp(bounds.X + (bounds.Width - size) / 2, gap, root.Size.Width - size - gap),
            VerticalOffset = Math.Clamp(bounds.Top >= size + 2 * gap ? bounds.Top - size - gap : bounds.Bottom + gap,
                                        gap, root.Size.Height - size - gap)
        };
        bool closed = false;
        void Close()
        {
            if (closed) return;
            closed = true;
            Active.Remove(root);
            WinUiThemeManager.SkinChanged -= Close;
            popup.Closed -= Unload;
            anchor.Unloaded -= Unload;
            anchor.LayoutUpdated -= CheckPosition;
            popup.IsOpen = false;
            popup.Child = null;
        }
        void Unload(object? sender, object args) => Close();
        void CheckPosition(object? sender, object args)
        {
            if (!anchor.IsLoaded || anchor.XamlRoot != root || anchor.Visibility != Visibility.Visible) { Close(); return; }
            Rect at;
            try { at = Bounds(); }
            catch (ArgumentException) { Close(); return; }
            if (Math.Abs(at.X - bounds.X) > 4 || Math.Abs(at.Y - bounds.Y) > 4) Close();
        }
        Active.Add(root, Close);
        WinUiThemeManager.SkinChanged += Close;
        popup.Closed += Unload;
        anchor.Unloaded += Unload;
        anchor.LayoutUpdated += CheckPosition;
        mark.PlaybackChanged += playing => { if (!playing) Close(); };
        mark.Loaded += (_, _) => { if (!closed) { mark.Play(clip); if (!mark.Busy) Close(); } };
        try { popup.IsOpen = true; }
        catch { Close(); return false; }
        return true;
    }

    // 输入框旁保留固定位置。输入期间只续计时，避免每个字符重建图集和时间轴。
    internal static void AttachTyping(TextBox input, Viewbox slot)
    {
        BrandMark? mark = null;
        var pause = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(820) };
        void Stop()
        {
            pause.Stop();
            mark?.SetHeld(null);
        }
        void Refresh()
        {
            Stop();
            slot.Visibility = WinUiThemeReactionHost.DefaultEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        input.Loaded += (_, _) => { WinUiThemeManager.SkinChanged += Refresh; Refresh(); };
        input.Unloaded += (_, _) => { WinUiThemeManager.SkinChanged -= Refresh; Stop(); };
        input.LostFocus += (_, _) => Stop();
        pause.Tick += (_, _) => Stop();
        input.TextChanged += (_, _) =>
        {
            if (!input.IsLoaded || input.FocusState == FocusState.Unfocused || string.IsNullOrWhiteSpace(input.Text) ||
                !WinUiThemeReactionHost.DefaultEnabled) { Stop(); return; }
            slot.Visibility = Visibility.Visible;
            pause.Stop();
            pause.Start();
            if (mark == null)
            {
                mark = new BrandMark();
                mark.Loaded += (_, _) => { if (pause.IsEnabled) mark.SetHeld(BrandClip.Typing); };
                slot.Child = mark;
            }
            mark.SetHeld(BrandClip.Typing);
        };
    }
}
