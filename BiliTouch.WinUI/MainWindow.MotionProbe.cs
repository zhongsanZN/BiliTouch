using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    // UI submission timings only. CompositionTarget.Rendering cannot measure DWM presents.
    private async Task MeasureMotion(string folder,PlayerView player)
    {
        var firstPage=player.LeftSlot.Children[0];
        var rows = new List<string> { "pair,direction,sync_ms,sync_bytes,completion_ms,ui_callbacks,p95_gap_ms,max_gap_ms" };
        for (int pair=0;pair<7;pair++)
        {
            foreach (var enter in new[]{false,true})
            {
                var gaps = new List<double>(80);
                long begin = Stopwatch.GetTimestamp(), last = begin;
                void Frame(object? sender,object args)
                {
                    var now = Stopwatch.GetTimestamp();
                    gaps.Add(Stopwatch.GetElapsedTime(last,now).TotalMilliseconds);
                    last=now;
                }
                CompositionTarget.Rendering += Frame;
                try
                {
                    begin = last = Stopwatch.GetTimestamp();
                    long prior = GC.GetAllocatedBytesForCurrentThread();
                    if (enter) OpenTask(_islands[2],(Border)IslandRail.Children[2],false);
                    else if (!Park(player)) throw new InvalidOperationException("Cannot park");
                    long bytes = GC.GetAllocatedBytesForCurrentThread()-prior;
                    var setup = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    bool Running() => enter ? WinUiSeamlessTransition.IsEntryMorphRunning : WinUiSeamlessTransition.IsReturnMorphRunning;
                    if (!Running()) throw new InvalidOperationException("Skipped morph "+enter);
                    while (Running() && Stopwatch.GetElapsedTime(begin).TotalSeconds<2) await Task.Delay(8);
                    var end = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    if (Running() || gaps.Count==0 || (enter ? ForegroundPlayer!=player : _islands.Count!=3))
                        throw new InvalidOperationException("Motion did not settle");
                    if (enter && !ReferenceEquals(firstPage,player.LeftSlot.Children[0]))
                        throw new InvalidOperationException("Page tile recreated during a shared transition");
                    gaps.Sort();
                    rows.Add(FormattableString.Invariant($"{pair},{(enter?"entry":"return")},{setup:F3},{bytes},{end:F2},{gaps.Count},{gaps[(int)Math.Ceiling(.95*gaps.Count)-1]:F2},{gaps[^1]:F2}"));
                }
                finally { CompositionTarget.Rendering -= Frame; }
                await Task.Delay(85);
            }
        }
        File.WriteAllLines(Path.Combine(folder,"motion.csv"),rows);
    }
}
