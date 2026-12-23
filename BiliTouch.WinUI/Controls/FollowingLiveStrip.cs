using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Controls;

internal static class FollowingLiveStrip
{
    internal static int Populate(StackPanel panel, IEnumerable<VideoItem>? lives, bool compact)
    {
        panel.Children.Clear();
        if (lives == null) return 0;
        var seen = new HashSet<long>();
        foreach (var item in lives)
        {
            if (item.RoomId <= 0 || !seen.Add(item.RoomId)) continue;
            var name = string.IsNullOrWhiteSpace(item.Author) ? "直播间 " + item.RoomId : item.Author;
            var avatar = new Image { Stretch = Stretch.UniformToFill };
            WinUiImageCache.SetDecodeWidth(avatar, 96);
            WinUiImageCache.SetUrl(avatar, string.IsNullOrWhiteSpace(item.AuthorFace) ? item.Cover : item.AuthorFace);

            var face = new Grid();
            face.Children.Add(new TextBlock
            {
                Text = System.Globalization.StringInfo.GetNextTextElement(name),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = IslandMotion.Ink("BiliTextSecondaryBrush")
            });
            face.Children.Add(avatar);
            var ring = new Border
            {
                Width = 42, Height = 42, CornerRadius = new(21), BorderThickness = new(2),
                BorderBrush = IslandMotion.Ink("BiliAccentBrush"),
                Background = IslandMotion.Ink("BiliPlaceholderBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, Child = face
            };
            var text = new StackPanel { Width = compact ? 118 : 96, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var align = compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            text.Children.Add(new TextBlock
            {
                Text = name, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = IslandMotion.Ink("BiliTextPrimaryBrush"),
                HorizontalAlignment = align, TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Title) ? "正在直播" : item.Title, FontSize = 11,
                Foreground = IslandMotion.Ink("BiliTextTertiaryBrush"),
                HorizontalAlignment = align, TextTrimming = TextTrimming.CharacterEllipsis
            });
            var body = new StackPanel
            {
                Orientation = compact ? Orientation.Horizontal : Orientation.Vertical,
                Spacing = compact ? 8 : 4
            };
            body.Children.Add(ring);
            body.Children.Add(text);
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["BiliSubtleButtonStyle"],
                Background = IslandMotion.Ink("BiliControlFillDefaultBrush"),
                CornerRadius = new(10), Padding = new(8, 6, 8, 6), Content = body
            };
            var label = $"{name} 正在直播 · {item.Title}";
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => AppShell.OpenLiveRoom(item.RoomId, item.Title);
            panel.Children.Add(button);
        }
        return seen.Count;
    }
}
