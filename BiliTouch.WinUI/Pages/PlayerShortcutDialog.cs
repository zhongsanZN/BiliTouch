using System;
using System.Collections.Generic;
using System.Linq;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace BiliTouch.WinUI.Pages;

internal static class PlayerShortcutDialog
{
    public static ContentDialog Create()
    {
        var draft = PlayerShortcuts.Snapshot();
        var buttons = new Dictionary<PlayerChord, Button>();
        var rows = new StackPanel { Spacing = 6 };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var reset = new Button { Content = "恢复默认值" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(hint);
        panel.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 340 });
        panel.Children.Add(reset);
        var dialog = new ContentDialog
        {
            Title = "播放器快捷键", Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消"
        };
        PlayerChord? editing = null;

        void Refresh()
        {
            editing = null;
            hint.Text = "点击按键后输入新组合，可搭配 Ctrl 和 Shift。Delete 清除，Esc 取消录入。直播共用适用的按键。";
            foreach (var (id, button) in buttons) button.Content = draft[id].ToString();
        }

        foreach (var (id, label) in PlayerShortcuts.Labels)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap });
            var button = new Button { MinWidth = 130, MinHeight = 40 };
            buttons.Add(id, button);
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
            rows.Children.Add(row);
            button.Click += (_, _) =>
            {
                Refresh();
                editing = id;
                button.Content = "请按键…";
                button.Focus(FocusState.Programmatic);
            };
        }

        panel.PreviewKeyDown += (_, e) =>
        {
            if (editing is not PlayerChord id) return;
            e.Handled = true;
            if (e.Key == VirtualKey.Escape) { Refresh(); return; }
            if (e.Key is VirtualKey.Control or VirtualKey.Shift) return;
            var input = PlayerChord.Read(e.Key);
            if (e.Key == VirtualKey.Delete) input = default;
            else if (!input.Allowed) { hint.Text = "请使用字母、数字、方向键或功能键。"; return; }
            else if (draft.Any(p => p.Key != id && p.Value == input))
            {
                var other = draft.First(p => p.Value == input).Key;
                hint.Text = $"已用于「{PlayerShortcuts.Labels[other]}」，请换一个按键或先清除原绑定。";
                return;
            }
            draft[id] = input;
            Refresh();
        };
        reset.Click += (_, _) => { draft = PlayerShortcuts.Defaults(); Refresh(); };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try { PlayerShortcuts.Save(draft); }
            catch (Exception) { args.Cancel = true; hint.Text = "无法保存，请检查本地数据目录的写入权限。"; }
        };
        Refresh();
        return dialog;
    }
}
