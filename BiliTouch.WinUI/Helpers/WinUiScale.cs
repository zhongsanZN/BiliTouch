using System;
using System.Collections.Generic;
using BiliTouch.WinUI.Controls;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 1:1 复刻原版 WPF Helpers/UiScale.cs：全局「软件缩放」（80%–150%），实时驱动所有已注册窗口的 ScaleLayoutHost，
/// 与系统 DPI 独立叠加；100% 时清零变换，窗口关闭后弱引用自动清理。
/// </summary>
public static class WinUiScale
{
    public const int MinPercent = 80;
    public const int MaxPercent = 150;

    public static double Factor { get; private set; } = 1.0;
    public static int Percent => (int)Math.Round(Factor * 100.0);

    public static event Action<double>? ScaleChanged;

    private static readonly List<WeakReference<ScaleLayoutHost>> Hosts = new();

    public static int ClampPercent(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);

    public static void SetPercent(int percent)
    {
        var f = ClampPercent(percent) / 100.0;
        if (Math.Abs(Factor - f) < 0.0001) return;
        Factor = f;
        ApplyAll();
        ScaleChanged?.Invoke(f);
    }

    public static void Register(ScaleLayoutHost? host)
    {
        if (host == null) return;
        lock (Hosts)
        {
            Hosts.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in Hosts)
            {
                if (w.TryGetTarget(out var existing) && ReferenceEquals(existing, host))
                {
                    host.ScaleFactor = Factor;
                    return;
                }
            }
            Hosts.Add(new WeakReference<ScaleLayoutHost>(host));
        }
        host.ScaleFactor = Factor;
    }

    public static void Unregister(ScaleLayoutHost? host)
    {
        if (host == null) return;
        lock (Hosts)
        {
            Hosts.RemoveAll(w => !w.TryGetTarget(out var t) || ReferenceEquals(t, host));
        }
    }

    public static void ApplyAll()
    {
        List<ScaleLayoutHost> alive = new();
        lock (Hosts)
        {
            Hosts.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in Hosts)
                if (w.TryGetTarget(out var t)) alive.Add(t);
        }
        foreach (var h in alive)
        {
            try { h.ScaleFactor = Factor; } catch { }
        }
    }
}
