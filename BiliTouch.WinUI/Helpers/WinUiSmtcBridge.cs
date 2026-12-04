using System;
using System.Runtime.InteropServices;
using BiliTouch.Playback;
using Microsoft.UI.Dispatching;
using Windows.Media;
using Windows.Storage.Streams;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// Windows 10/11 系统媒体传输控件 (SMTC) 桥接器（适配 Unpackaged WinUI 3）：
/// 通过 WinRT ISystemMediaTransportControlsInterop.GetForWindow(HWND) 绑定播放器/直播窗口，
/// 支持键盘媒体键、蓝牙耳机线控、锁屏与任务栏快速设置媒体卡片的播放/暂停/切集与封面进度同步。
/// </summary>
public sealed class WinUiSmtcBridge : IDisposable
{
    private static readonly Guid IidSmtcInterop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
    private static readonly Guid IidSmtc = new("99fa3ff4-1742-42a6-902e-087d41f965ec");

    private readonly DispatcherQueue _dispatcher;
    private SystemMediaTransportControls? _smtc;
    private nint _hwnd;
    private bool _disposed;
    private long _lastTimelineSyncTick;
    private double _lastTimelineDuration;
    private string _lastCoverUrl = "";

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action? StopRequested;

    public WinUiSmtcBridge(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public bool IsAttached => _smtc != null;

    public void Attach(nint hwnd)
    {
        if (_disposed || hwnd == 0) return;
        if (_smtc != null && _hwnd == hwnd) return;

        DetachCore();
        try
        {
            var smtc = GetForWindow(hwnd);
            if (smtc == null) return;
            _hwnd = hwnd;
            _smtc = smtc;
            _smtc.ButtonPressed += OnButtonPressed;
            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsStopEnabled = true;
            _smtc.IsNextEnabled = false;
            _smtc.IsPreviousEnabled = false;
            _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        }
        catch
        {
            // 非支持环境或无交互桌面时静默降级，绝不影响播放
            _smtc = null;
            _hwnd = 0;
        }
    }

    public void UpdateMetadata(string? title, string? artist, string? coverUrl, bool canNext, bool canPrevious)
    {
        if (_disposed || _smtc == null) return;
        try
        {
            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsStopEnabled = true;
            _smtc.IsNextEnabled = canNext;
            _smtc.IsPreviousEnabled = canPrevious;

            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Video;
            updater.VideoProperties.Title = string.IsNullOrWhiteSpace(title) ? "BiliTouch" : title;
            updater.VideoProperties.Subtitle = artist ?? "";

            var normalizedCover = NormalizeCoverUri(coverUrl);
            if (!string.Equals(normalizedCover, _lastCoverUrl, StringComparison.Ordinal))
            {
                _lastCoverUrl = normalizedCover;
                if (!string.IsNullOrEmpty(normalizedCover) && Uri.TryCreate(normalizedCover, UriKind.Absolute, out var uri))
                    updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
                else
                    updater.Thumbnail = null;
            }
            updater.Update();
        }
        catch { }
    }

    public void UpdatePlaybackState(PlaybackState state)
    {
        if (_disposed || _smtc == null) return;
        try
        {
            _smtc.PlaybackStatus = state switch
            {
                PlaybackState.Playing => MediaPlaybackStatus.Playing,
                PlaybackState.Paused => MediaPlaybackStatus.Paused,
                PlaybackState.Opening or PlaybackState.Buffering => MediaPlaybackStatus.Changing,
                PlaybackState.Ended or PlaybackState.Idle => MediaPlaybackStatus.Stopped,
                _ => MediaPlaybackStatus.Closed
            };
        }
        catch { }
    }

    public void UpdateTimeline(TimeSpan position, TimeSpan duration, bool force = false)
    {
        if (_disposed || _smtc == null || duration <= TimeSpan.Zero) return;
        var now = Environment.TickCount64;
        if (!force && now - _lastTimelineSyncTick < 2500 && Math.Abs(duration.TotalSeconds - _lastTimelineDuration) < 1.0)
            return;
        _lastTimelineSyncTick = now;
        _lastTimelineDuration = duration.TotalSeconds;
        try
        {
            var clamped = position < TimeSpan.Zero ? TimeSpan.Zero : (position > duration ? duration : position);
            var props = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = clamped,
                MaxSeekTime = duration,
                EndTime = duration
            };
            _smtc.UpdateTimelineProperties(props);
        }
        catch { }
    }

    public void Clear()
    {
        _lastCoverUrl = "";
        _lastTimelineSyncTick = 0;
        _lastTimelineDuration = 0;
        if (_smtc == null) return;
        try
        {
            _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
            _smtc.IsNextEnabled = false;
            _smtc.IsPreviousEnabled = false;
            _smtc.DisplayUpdater.ClearAll();
            _smtc.DisplayUpdater.Update();
            _smtc.IsEnabled = false;
        }
        catch { }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (_disposed) return;
        var btn = args.Button;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            switch (btn)
            {
                case SystemMediaTransportControlsButton.Play:
                    PlayRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    PauseRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Next:
                    NextRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    PreviousRequested?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Stop:
                    StopRequested?.Invoke();
                    break;
            }
        });
    }

    private void DetachCore()
    {
        var smtc = _smtc;
        _smtc = null;
        _hwnd = 0;
        _lastCoverUrl = "";
        if (smtc == null) return;
        try
        {
            smtc.ButtonPressed -= OnButtonPressed;
            smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
            smtc.DisplayUpdater.ClearAll();
            smtc.DisplayUpdater.Update();
            smtc.IsEnabled = false;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachCore();
    }

    private static string NormalizeCoverUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.StartsWith("//", StringComparison.Ordinal)) return "https:" + s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + s[7..];
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return s;
        return "";
    }

    private static unsafe SystemMediaTransportControls? GetForWindow(nint hwnd)
    {
        const string classId = "Windows.Media.SystemMediaTransportControls";
        if (WindowsCreateString(classId, (uint)classId.Length, out var hstr) < 0 || hstr == 0)
            return null;

        nint factoryPtr = 0;
        nint smtcPtr = 0;
        try
        {
            var iidInterop = IidSmtcInterop;
            if (RoGetActivationFactory(hstr, ref iidInterop, out factoryPtr) < 0 || factoryPtr == 0)
                return null;

            // ISystemMediaTransportControlsInterop inherits IInspectable (6 slots) -> slot 6 is GetForWindow(HWND, REFIID, void**)
            var vtbl = *(nint**)factoryPtr;
            var getForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtbl[6];
            var iidSmtc = IidSmtc;
            if (getForWindow(factoryPtr, hwnd, &iidSmtc, &smtcPtr) < 0 || smtcPtr == 0)
                return null;

            return WinRT.MarshalInterface<SystemMediaTransportControls>.FromAbi(smtcPtr);
        }
        finally
        {
            if (smtcPtr != 0) Marshal.Release(smtcPtr);
            if (factoryPtr != 0) Marshal.Release(factoryPtr);
            WindowsDeleteString(hstr);
        }
    }

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out nint hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);
}
