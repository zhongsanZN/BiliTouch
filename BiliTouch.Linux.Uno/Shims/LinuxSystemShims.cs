using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BiliTouch.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Services
{
    public sealed class WinUiTrayService : IDisposable
    {
        public static WinUiTrayService Instance { get; } = new();
        private Window? _window;
        private Func<bool>? _shouldMinimizeOnClose;
        private LinuxTrayService? _linuxTray;
        private bool _exiting;

        public bool IsExiting => _exiting;

        public void Attach(Window window, Func<bool>? shouldMinimizeOnClose = null)
        {
            _window = window;
            _shouldMinimizeOnClose = shouldMinimizeOnClose;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (_linuxTray == null && !App.IsAutomatedMode)
                {
                    _linuxTray = new LinuxTrayService(
                        onRestore: () => PostToWindow(RestoreFromTray),
                        onExit: () => PostToWindow(RequestExit));
                    _linuxTray.StartAsync();
                }

                if (window.AppWindow != null)
                {
                    window.AppWindow.Closing -= OnMainWindowClosing;
                    window.AppWindow.Closing += OnMainWindowClosing;
                }
            }
        }

        private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_exiting) return;
            if (_shouldMinimizeOnClose?.Invoke() == true && _linuxTray?.IsRegistered == true)
            {
                args.Cancel = true;
                MinimizeToTray();
            }
        }

        private void PostToWindow(Action action)
        {
            var q = _window?.DispatcherQueue;
            if (q != null) q.TryEnqueue(() => { try { action(); } catch { } });
            else try { action(); } catch { }
        }

        public void MinimizeToTray()
        {
            try
            {
                if (_window == null) return;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && _linuxTray?.IsRegistered == true)
                {
                    // 原生 KDE StatusNotifierItem 已就绪：真正 XUnmapWindow 收进系统托盘（不留任务栏项）
                    BiliTouch.WinUI.Helpers.X11WindowInterop.HideWindow(_window);
                    return;
                }
                if (_window.AppWindow?.Presenter is OverlappedPresenter p) p.Minimize();
            }
            catch { }
        }

        public void RestoreFromTray()
        {
            try
            {
                if (_window == null) return;
                if (_window.AppWindow?.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
                    p.Restore();
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    BiliTouch.WinUI.Helpers.X11WindowInterop.ShowAndActivateWindow(_window);
                _window.Activate();
            }
            catch { }
        }

        public void RequestExit()
        {
            _exiting = true;
            Dispose();
            BiliTouch.WinUI.Helpers.X11ImeFix.ShutdownCleanup();
            try { _window?.Close(); } catch { }
            try { Application.Current.Exit(); } catch { }
        }

        public void Dispose()
        {
            var tray = _linuxTray;
            _linuxTray = null;
            try { tray?.Dispose(); } catch { }
        }
    }

    public static class WinUiThemeAudio
    {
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
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    foreach (var tool in new[] { "pw-play", "paplay", "aplay" })
                    {
                        try
                        {
                            var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                            psi.ArgumentList.Add(path);
                            if (Process.Start(psi) != null) return true;
                        }
                        catch { }
                    }
                }
                return false;
            }
            catch { return false; }
        }

        public static void Stop() { }
    }
}

namespace BiliTouch.WinUI.Helpers
{
    public sealed class WinUiSmtcBridge : IDisposable
    {
        public event Action? PlayRequested;
        public event Action? PauseRequested;
        public event Action? NextRequested;
        public event Action? PreviousRequested;
        public event Action? StopRequested;

        public WinUiSmtcBridge(DispatcherQueue dispatcher) { }
        public bool IsAttached => false;
        public void Attach(nint hwnd) { }
        public void UpdateMetadata(string? title, string? artist, string? coverUrl, bool canNext, bool canPrevious) { }
        public void UpdatePlaybackState(PlaybackState state) { }
        public void UpdateTimeline(TimeSpan position, TimeSpan duration, bool force = false) { }
        public void Clear() { }
        public void Dispose() { }
    }

    public sealed record AudioEndpointProbe(
        string DeviceId, string FriendlyName, bool IsDefault, int MixChannels,
        uint MixSampleRate, int MixBits, bool Supports51SharedPcm,
        bool SupportsExclusiveEac3Bitstream, uint SpatialMaxDynamicObjects);

    public sealed record DolbyAtmosDiagnosticReport(
        AudioEndpointProbe? DefaultEndpoint,
        IReadOnlyList<AudioEndpointProbe> ActiveEndpoints,
        string SummaryHeadline,
        string DetailedReport);

    public static class WinUiAudioDiagnostics
    {
        public static DolbyAtmosDiagnosticReport InspectAudioChain()
        {
            var ep = new AudioEndpointProbe("linux-default", "PipeWire / PulseAudio 默认音频输出", true, 2, 48000, 32, true, false, 0);
            return new DolbyAtmosDiagnosticReport(ep, [ep],
                "Linux PipeWire / PulseAudio 输出就绪（libmpv 原生音频直出）",
                "默认输出：PipeWire / PulseAudio\n说明：Linux 版由 libmpv 直连系统音频服务播放。");
        }
    }

    public sealed record DisplayColorInfo(
        string DeviceName, int BitsPerColor, bool IsHdrActive,
        float MinLuminance, float MaxLuminance, float MaxFullFrameLuminance, string DefaultIccPath)
    {
        public string SummaryText => $"SDR 模式 · {BitsPerColor}-bit · Linux X11/Skia";
    }

    public sealed record SystemIccProfile(string DisplayName, string FilePath);

    public static class WinUiDisplayColorHelper
    {
        public static DisplayColorInfo QueryDisplayForWindow(IntPtr hwnd = default) =>
            new("LinuxDisplay", 8, false, 0f, 203f, 203f, "");

        public static string QueryMonitorDefaultIcc(string deviceName) => "";

        public static List<SystemIccProfile> EnumerateSystemIccProfiles()
        {
            var list = new List<SystemIccProfile>();
            try
            {
                foreach (var dir in new[] { "/usr/share/color/icc", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "icc") })
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.EnumerateFiles(dir, "*.icc", SearchOption.AllDirectories))
                        list.Add(new SystemIccProfile(Path.GetFileName(f), f));
                }
            }
            catch { }
            return list;
        }
    }

    internal readonly struct CardLoadScope : IDisposable
    {
        public CardLoadScope() { }
        public void Dispose() { }
    }
}

namespace Vortice.DXGI
{
    [Flags] public enum AdapterFlags { None = 0, Software = 2 }
    public struct Result { public bool Success => false; }
    public struct AdapterDescription1
    {
        public string Description;
        public AdapterFlags Flags;
        public int VendorId;
        public int DeviceId;
        public long Luid;
        public nuint DedicatedVideoMemory;
    }
    public interface IDXGIAdapter1 : IDisposable { AdapterDescription1 Description1 { get; } }
    public interface IDXGIFactory1 : IDisposable { Result EnumAdapters1(uint i, out IDXGIAdapter1 adapter); }
    public static class DXGI { public static T CreateDXGIFactory1<T>() => throw new PlatformNotSupportedException(); }
}
