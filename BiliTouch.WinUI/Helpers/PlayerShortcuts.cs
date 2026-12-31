using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliTouch.Helpers;
using BiliTouch.Services;
using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;

namespace BiliTouch.WinUI.Helpers;

internal readonly record struct PlayerChord(VirtualKey Key, bool Ctrl = false, bool Shift = false)
{
    private static bool Down(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    public static PlayerChord Read(VirtualKey key) =>
        Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)
            ? default : new(key, Down(VirtualKey.Control), Down(VirtualKey.Shift));

    public bool Allowed => (int)Key is >= 48 and <= 57 or >= 65 and <= 90 or >= 96 and <= 123
        or 13 or 32 or >= 33 and <= 40 or >= 186 and <= 192 or >= 219 and <= 222;

    public override string ToString() => (Ctrl ? "Ctrl + " : "") + (Shift ? "Shift + " : "") +
        ((int)Key switch
        {
            0 => "未绑定", 32 => "空格", 37 => "←", 38 => "↑", 39 => "→", 40 => "↓",
            188 => ",", 190 => ".", 219 => "[", 221 => "]",
            >= 48 and <= 57 or >= 65 and <= 90 => ((char)Key).ToString(),
            _ => Key.ToString()
        });
}

internal static class PlayerShortcuts
{
    // The original chord identifies an action independently of its translated label.
    public static readonly Dictionary<PlayerChord, string> Labels = new()
    {
        [new(VirtualKey.Space)] = "播放 / 暂停", [new(VirtualKey.Enter)] = "播放 / 暂停（备用 1）",
        [new(VirtualKey.K)] = "播放 / 暂停（备用 2）", [new(VirtualKey.S, Ctrl: true)] = "截图",
        [new(VirtualKey.Left)] = "快退 5 秒", [new(VirtualKey.Right)] = "快进 5 秒 / 长按加速",
        [new(VirtualKey.Left, Shift: true)] = "快退 30 秒", [new(VirtualKey.Right, Shift: true)] = "快进 30 秒",
        [new(VirtualKey.Up)] = "提高音量", [new(VirtualKey.Down)] = "降低音量",
        [new(VirtualKey.F)] = "全屏", [new(VirtualKey.W)] = "铺满窗口", [new(VirtualKey.P)] = "画中画",
        [new(VirtualKey.D)] = "弹幕", [new(VirtualKey.I)] = "统计信息", [new(VirtualKey.M)] = "静音",
        [new(VirtualKey.L)] = "单集循环", [new((VirtualKey)219)] = "减慢倍速",
        [new((VirtualKey)221)] = "加快倍速", [new((VirtualKey)188)] = "后退一帧", [new((VirtualKey)190)] = "前进一帧"
    };

    private static string FileName => Path.Combine(AppPaths.DataDir, "player-shortcuts.json");
    private static Dictionary<PlayerChord, PlayerChord> bindings;

    static PlayerShortcuts()
    {
        for (int i = 0; i < 10; i++) Labels.Add(new((VirtualKey)(48 + i)), $"跳转至 {10 * i}%");
        bindings = Load();
    }

    public static Dictionary<PlayerChord, PlayerChord> Defaults() => Labels.Keys.ToDictionary(k => k);
    public static Dictionary<PlayerChord, PlayerChord> Snapshot() => new(bindings);
    public static string Help => string.Join("\n", Labels.Select(p => $"{bindings[p.Key]}    {p.Value}"));

    public static PlayerChord Resolve(PlayerChord input)
    {
        if (input.Key == VirtualKey.Escape) return new(VirtualKey.Escape);
        return input.Allowed ? bindings.FirstOrDefault(p => p.Value == input).Key : default;
    }

    internal record Binding(PlayerChord Action, PlayerChord Input);

    internal static Dictionary<PlayerChord, PlayerChord> Load()
    {
        var map = Defaults();
        try
        {
            if (!File.Exists(FileName)) return map;
            foreach (var row in JsonSerializer.Deserialize<Binding[]>(File.ReadAllText(FileName)) ?? [])
            {
                if (row == null || !map.ContainsKey(row.Action) || (!row.Input.Allowed && row.Input != default))
                    return Defaults();
                map[row.Action] = row.Input;
            }
            if (map.Values.Where(v => v != default).GroupBy(v => v).Any(g => g.Count() > 1)) return Defaults();
            return map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Defaults();
        }
    }

    public static void Save(Dictionary<PlayerChord, PlayerChord> draft)
    {
        var rows = draft.Select(p => new Binding(p.Key, p.Value)).ToArray();
        AtomicFile.WriteAllText(FileName, JsonSerializer.Serialize(rows));
        bindings = new(draft);
    }
}
