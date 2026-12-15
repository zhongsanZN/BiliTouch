using System;
using System.Collections.Generic;
using System.Linq;
using BiliTouch.Models;
using BiliTouch.WinUI.AppWindows;

namespace BiliTouch.WinUI;

internal sealed class IslandTask(string key, string title, string? cover = null)
{
    internal readonly string Key = key;
    internal readonly string Title = title;
    internal readonly string? Cover = cover;
    internal Windows.UI.Color? CoverTint;
    internal IslandPage Page;
    internal VideoItem? Video;
    internal PlayerWindow? Window;
    internal Action? Navigate;
    internal int Special;
    internal long Folder;
    internal bool Locked;
    internal bool AudioLocked;
    internal int RailPosition=-1;
    internal long Used = Environment.TickCount64;
    internal bool Playing => Window?.IslandPlayer.IsPlayingInIsland == true;
    internal static IslandTask? From(VideoItem? v) => v == null || string.IsNullOrEmpty(v.Bvid)
        ? null : new(v.Bvid, v.Title, v.Cover) { Video = v };
}

internal static class IslandPolicy
{
    internal static int Capacity(bool detail) => detail ? 2 : 3;
    internal static bool UseAction(bool incomingVideo, int special, double x, double width) =>
        incomingVideo && special is 2 or 3 or 4 && x >= 0 && x < width * .5;

    internal static IslandTask? Victim(IEnumerable<IslandTask> tasks) =>
        tasks.Where(t => !t.Locked && !t.Playing)
             .OrderByDescending(t => t.Window?.IslandPlayer.IsFinishedInIsland == true)
             .ThenBy(t => t.Used).FirstOrDefault();
}
