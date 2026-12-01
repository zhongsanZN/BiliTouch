using System;
using System.IO;
using System.Runtime.InteropServices;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 1:1 复刻原版 WPF Services/ThemeAudio.cs：
/// 影之刃零主题开启「主题互动效果」时，点赞播放独立的短促刀锋音效 (Assets/Audio/PhantomBladeZero/like.wav)，
/// 使用 Win32 PlaySoundW 异步非阻塞通道，不干扰 libmpv 视频音轨且内置 800ms 防抖与自动化静音保护。
/// </summary>
public static class WinUiThemeAudio
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;

    private static long _lastLikeTick = long.MinValue / 2;

    public static bool IsEnabled =>
        WinUiThemeManager.IsPhantomBlade && CoreSvc.Settings.SkinEffects && !App.IsAutomatedMode;

    public static bool PlayLike()
    {
        if (!IsEnabled) return false;
        var now = Environment.TickCount64;
        if (now - _lastLikeTick < 800) return false;

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Audio", "PhantomBladeZero", "like.wav");
            if (!File.Exists(path)) return false;
            _lastLikeTick = now;
            return PlaySoundW(path, IntPtr.Zero, SndFilename | SndAsync | SndNoDefault);
        }
        catch
        {
            return false;
        }
    }

    public static void Stop()
    {
        try { PlaySoundW(null, IntPtr.Zero, 0); } catch { }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? pszSound, IntPtr hmod, uint fdwSound);
}
