using System;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Helpers;

// 调音直接作用于播放器，连续按键和滚轮共用一次设置快照。退出时 Settings.Flush 保留最后一档。
internal static class VolumePreference
{
    [ThreadStatic] private static DispatcherTimer? _pending;

    internal static void Remember(int value)
    {
        if (CoreSvc.Settings.PlayerVolume == value) return;
        CoreSvc.Settings.PlayerVolume = value;
        if (_pending == null)
        {
            _pending = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _pending.Tick += static (sender, _) =>
            {
                ((DispatcherTimer)sender!).Stop();
                CoreSvc.Settings.Save();
            };
        }
        _pending.Stop();
        _pending.Start();
    }
}
