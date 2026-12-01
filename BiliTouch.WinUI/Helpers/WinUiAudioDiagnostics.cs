using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BiliTouch.WinUI.Helpers;

public sealed record AudioEndpointProbe(
    string DeviceId,
    string FriendlyName,
    bool IsDefault,
    int MixChannels,
    uint MixSampleRate,
    int MixBits,
    bool Supports51SharedPcm,
    bool SupportsExclusiveEac3Bitstream,
    uint SpatialMaxDynamicObjects);

public sealed record DolbyAtmosDiagnosticReport(
    AudioEndpointProbe? DefaultEndpoint,
    IReadOnlyList<AudioEndpointProbe> ActiveEndpoints,
    string SummaryHeadline,
    string DetailedReport);

/// <summary>
/// 检测本机 WASAPI 共享 5.1 PCM、独占 E-AC-3 源码直通（HDMI 功放/回音壁）
/// 以及 Windows Spatial Audio（Dolby Atmos for Built-in Speakers / Headphones）链路状态。
/// </summary>
public static class WinUiAudioDiagnostics
{
    public static DolbyAtmosDiagnosticReport InspectAudioChain()
    {
        var endpoints = new List<AudioEndpointProbe>();
        AudioEndpointProbe? defProbe = null;

        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            string defaultId = "";
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var defDev) == 0 && defDev != null)
            {
                defDev.GetId(out defaultId);
            }

            if (enumerator.EnumAudioEndpoints(0, 1, out var col) == 0 && col != null)
            {
                col.GetCount(out var count);
                for (uint i = 0; i < count; i++)
                {
                    if (col.Item(i, out var dev) != 0 || dev == null) continue;
                    var p = ProbeDevice(dev, defaultId);
                    endpoints.Add(p);
                    if (p.IsDefault) defProbe = p;
                }
            }
        }
        catch (Exception ex)
        {
            return new DolbyAtmosDiagnosticReport(null, endpoints, "音频链路检测失败", ex.Message);
        }

        var sb = new StringBuilder();
        string headline;

        if (defProbe == null)
        {
            headline = "未检测到可用的 Windows 音频输出设备";
            sb.AppendLine(headline);
        }
        else
        {
            if (defProbe.SupportsExclusiveEac3Bitstream)
            {
                headline = $"当前设备支持 E-AC-3 源码直通（推荐开启「源码直通」，功放可直接点亮全景声）";
            }
            else if (defProbe.SpatialMaxDynamicObjects > 0 && defProbe.Supports51SharedPcm)
            {
                headline = $"当前设备已开启空间音频 ({defProbe.SpatialMaxDynamicObjects} 动态对象) 且支持 5.1 PCM，推荐开启「多声道 5.1 直出」";
            }
            else if (defProbe.Supports51SharedPcm)
            {
                var otherSpatial = endpoints.Find(x => !x.IsDefault && x.SpatialMaxDynamicObjects > 0);
                headline = otherSpatial != null
                    ? $"当前设备「{defProbe.FriendlyName}」未开启空间音效；但「{otherSpatial.FriendlyName}」已就绪 ({otherSpatial.SpatialMaxDynamicObjects} 对象)"
                    : $"当前设备支持 5.1 PCM，但未在 Windows 声音设置中启用空间音效（Dolby Atmos）";
            }
            else
            {
                headline = "当前设备仅支持双声道 PCM，播放杜比轨时将自动兼容下混为立体声";
            }

            sb.AppendLine($"默认输出：{defProbe.FriendlyName}");
            sb.AppendLine($"WASAPI 混音格式：{defProbe.MixChannels} 声道 · {defProbe.MixSampleRate} Hz · {defProbe.MixBits}-bit");
            sb.AppendLine($"• 5.1 多声道 PCM 共享输出：{(defProbe.Supports51SharedPcm ? "支持（可绕过 mpv 提前 2.0 下混，直喂杜比空间音效）" : "不支持（驱动仅接受双声道）")}");
            sb.AppendLine($"• HDMI / 功放 E-AC-3 源码直通：{(defProbe.SupportsExclusiveEac3Bitstream ? "支持（WASAPI 独占可直通完整 JOC 全景声码流）" : "不支持（普通扬声器/耳机/蓝牙不支持 IEC61937 源码）")}");
            sb.AppendLine($"• Windows 空间音频 (ISpatialAudioClient)：{(defProbe.SpatialMaxDynamicObjects > 0 ? $"已启用（最大 {defProbe.SpatialMaxDynamicObjects} 个动态空间对象）" : "未启用（动态对象=0，请在 Windows 声音设置 → 空间音效 中开启 Dolby Atmos）")}");

            foreach (var ep in endpoints)
            {
                if (ep.IsDefault) continue;
                var spTag = ep.SpatialMaxDynamicObjects > 0 ? $"空间音频 {ep.SpatialMaxDynamicObjects} 对象" : "无空间音频";
                var bitTag = ep.SupportsExclusiveEac3Bitstream ? "支持源码直通" : (ep.Supports51SharedPcm ? "支持 5.1 PCM" : "仅 2.0");
                sb.AppendLine($"其他活跃设备：{ep.FriendlyName}（{bitTag} / {spTag}）");
            }

            sb.AppendLine("说明：libmpv 使用 FFmpeg 解码 E-AC-3 时会解出 5.1 环绕床；若接 HDMI 功放/回音壁，选「源码直通」可 100% 保留完整 JOC 全景声；笔记本内置杜比扬声器/杜比耳机选「多声道 5.1 直出」可避免提前下混 2.0，由 Dolby Access 空间音效进行虚拟环绕。");
        }

        return new DolbyAtmosDiagnosticReport(defProbe, endpoints, headline, sb.ToString().TrimEnd());
    }

    private static AudioEndpointProbe ProbeDevice(IMMDevice dev, string defaultId)
    {
        dev.GetId(out var id);
        id ??= "";
        var name = ReadFriendlyName(dev);
        if (string.IsNullOrWhiteSpace(name)) name = id;

        int mixCh = 2, mixBits = 32;
        uint mixRate = 48000;
        bool supports51 = false, supportsEac3 = false;
        uint maxDyn = 0;

        try
        {
            var iidAudio = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            if (dev.Activate(ref iidAudio, 23, IntPtr.Zero, out var objA) == 0 && objA is IAudioClient ac)
            {
                if (ac.GetMixFormat(out var pMix) == 0 && pMix != IntPtr.Zero)
                {
                    try
                    {
                        var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(pMix);
                        mixCh = wfx.nChannels;
                        mixRate = wfx.nSamplesPerSec;
                        mixBits = wfx.wBitsPerSample;
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pMix);
                    }
                }

                // 探测 WASAPI Exclusive IEC61937 E-AC-3 源码直通
                var eac3 = new WAVEFORMATEXTENSIBLE
                {
                    Format = new WAVEFORMATEX
                    {
                        wFormatTag = 0xFFFE,
                        nChannels = 2,
                        nSamplesPerSec = 192000,
                        wBitsPerSample = 16,
                        nBlockAlign = 4,
                        nAvgBytesPerSec = 192000 * 4,
                        cbSize = 22
                    },
                    wValidBitsPerSample = 16,
                    dwChannelMask = 3,
                    SubFormat = new Guid("0000000a-0cea-0010-8000-00aa00389b71")
                };
                var pEac3 = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>());
                try
                {
                    Marshal.StructureToPtr(eac3, pEac3, false);
                    var hr = ac.IsFormatSupported(1, pEac3, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    supportsEac3 = hr == 0;
                }
                finally { Marshal.FreeHGlobal(pEac3); }

                // 探测 WASAPI Shared 5.1 Float PCM
                var pcm51 = new WAVEFORMATEXTENSIBLE
                {
                    Format = new WAVEFORMATEX
                    {
                        wFormatTag = 0xFFFE,
                        nChannels = 6,
                        nSamplesPerSec = 48000,
                        wBitsPerSample = 32,
                        nBlockAlign = 24,
                        nAvgBytesPerSec = 48000 * 24,
                        cbSize = 22
                    },
                    wValidBitsPerSample = 32,
                    dwChannelMask = 0x3F,
                    SubFormat = new Guid("00000003-0000-0010-8000-00aa00389b71")
                };
                var p51 = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>());
                try
                {
                    Marshal.StructureToPtr(pcm51, p51, false);
                    var hr = ac.IsFormatSupported(0, p51, out var closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    supports51 = hr == 0;
                }
                finally { Marshal.FreeHGlobal(p51); }
            }
        }
        catch { }

        try
        {
            var iidSpatial = new Guid("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F");
            if (dev.Activate(ref iidSpatial, 23, IntPtr.Zero, out var objSp) == 0 && objSp is ISpatialAudioClient sp)
            {
                sp.GetMaxDynamicObjectCount(out maxDyn);
            }
        }
        catch { }

        return new AudioEndpointProbe(
            id,
            name,
            string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
            mixCh,
            mixRate,
            mixBits,
            supports51,
            supportsEac3,
            maxDyn);
    }

    private static string ReadFriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0, out var store) != 0 || store == null) return "";
            var key = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
            if (store.GetValue(ref key, out var pv) == 0)
            {
                try
                {
                    if (pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR
                        return Marshal.PtrToStringUni(pv.p) ?? "";
                }
                finally
                {
                    PropVariantClear(ref pv);
                }
            }
        }
        catch { }
        return "";
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out int pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, int StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
    }

    [ComImport, Guid("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpatialAudioClient
    {
        [PreserveSig] int GetStaticObjectPosition(uint type, out float x, out float y, out float z);
        [PreserveSig] int GetNativeStaticObjectTypeMask(out uint mask);
        [PreserveSig] int GetMaxDynamicObjectCount(out uint value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt, r1, r2, r3;
        public IntPtr p;
        public IntPtr p2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }
}
