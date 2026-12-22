using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.DXGI;

namespace BiliTouch.WinUI.Helpers;

public sealed record DisplayColorInfo(
    string DeviceName,
    int BitsPerColor,
    bool IsHdrActive,
    float MinLuminance,
    float MaxLuminance,
    float MaxFullFrameLuminance,
    string DefaultIccPath)
{
    public string SummaryText
    {
        get
        {
            var hdrText = IsHdrActive
                ? $"Windows HDR 已开启 · {BitsPerColor}-bit · 峰值 {MaxLuminance:0} nits"
                : $"SDR 模式 · {BitsPerColor}-bit";
            var iccName = string.IsNullOrWhiteSpace(DefaultIccPath)
                ? "未绑定 ICC"
                : Path.GetFileName(DefaultIccPath);
            return $"{hdrText} · 系统默认配置：{iccName}";
        }
    }
}

public sealed record SystemIccProfile(string DisplayName, string FilePath);

/// <summary>
/// 读取显示器实时 HDR 状态、DXGI Output6 峰值亮度以及系统已安装的 .icc/.icm 色彩配置文件。
/// </summary>
public static class WinUiDisplayColorHelper
{
    private const uint MonitorDefaultToNearest = 2;

    public static DisplayColorInfo QueryDisplayForWindow(IntPtr hwnd = default)
    {
        var targetMon = hwnd != IntPtr.Zero ? MonitorFromWindow(hwnd, MonitorDefaultToNearest) : IntPtr.Zero;
        DisplayColorInfo? fallback = null;

        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint ai = 0; factory.EnumAdapters1(ai, out var adapter).Success; ai++)
            {
                using (adapter)
                {
                    for (uint oi = 0; adapter.EnumOutputs(oi, out var output).Success; oi++)
                    {
                        using (output)
                        {
                            using var out6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                            if (out6 == null) continue;
                            var d = out6.Description1;
                            if (!d.AttachedToDesktop) continue;
                            var isHdr = d.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020
                                || d.ColorSpace == ColorSpaceType.RgbFullG10NoneP709;
                            var devName = d.DeviceName?.TrimEnd('\0') ?? "";
                            var icc = QueryMonitorDefaultIcc(devName);
                            var info = new DisplayColorInfo(
                                devName,
                                (int)Math.Max(8, d.BitsPerColor),
                                isHdr,
                                d.MinLuminance,
                                d.MaxLuminance > 10f ? d.MaxLuminance : (isHdr ? 400f : 203f),
                                d.MaxFullFrameLuminance,
                                icc);

                            if (targetMon != IntPtr.Zero && d.Monitor == targetMon)
                                return info;
                            fallback ??= info;
                        }
                    }
                }
            }
        }
        catch { }

        return fallback ?? new DisplayColorInfo("", 8, false, 0f, 203f, 203f, "");
    }

    public static string QueryMonitorDefaultIcc(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return "";
        IntPtr hdc = IntPtr.Zero;
        try
        {
            hdc = CreateDC(null, deviceName, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero) return "";
            uint size = 512;
            var sb = new StringBuilder((int)size);
            if (GetICMProfile(hdc, ref size, sb))
                return sb.ToString();
        }
        catch { }
        finally
        {
            if (hdc != IntPtr.Zero) DeleteDC(hdc);
        }
        return "";
    }

    public static List<SystemIccProfile> EnumerateSystemIccProfiles()
    {
        var list = new List<SystemIccProfile>();
        try
        {
            var colorDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color");
            if (!Directory.Exists(colorDir)) return list;
            foreach (var file in Directory.EnumerateFiles(colorDir, "*.*", SearchOption.TopDirectoryOnly))
            {
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".icc", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".icm", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(new SystemIccProfile(Path.GetFileName(file), file));
            }
            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        }
        catch { }
        return list;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string? driver, string device, string? output, IntPtr initData);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetICMProfile(IntPtr hdc, ref uint size, StringBuilder name);
}
