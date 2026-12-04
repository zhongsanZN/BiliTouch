using System;
using System.Globalization;
using System.Threading;
using BiliTouch.Services;

namespace BiliTouch.WinUI.Playback;

/// <summary>
/// 轻量纯音频 libmpv 播放器（vo=null / vid=no / ao=wasapi,openal），
/// 供星创组「星引擎 OST」等音频曲库原生播放 .ogg / .mp3 / .flac，零额外解码器依赖。
/// </summary>
public sealed unsafe class LibMpvAudioPlayer : IDisposable
{
    private IntPtr _mpv;
    private readonly object _gate = new();
    private bool _disposed;
    private bool _isPlaying;

    public bool IsPlaying => _isPlaying;

    public LibMpvAudioPlayer()
    {
        LibMpvNative.EnsureResolverRegistered();
        _mpv = LibMpvNative.mpv_create();
        if (_mpv == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create() 返回空句柄");

        LibMpvNative.mpv_set_option_string(_mpv, "vo", "null");
        LibMpvNative.mpv_set_option_string(_mpv, "vid", "no");
        LibMpvNative.mpv_set_option_string(_mpv, "audio-display", "no");
        LibMpvNative.mpv_set_option_string(_mpv, "ao", "wasapi,openal");
        LibMpvNative.mpv_set_option_string(_mpv, "idle", "yes");
        LibMpvNative.mpv_set_option_string(_mpv, "keep-open", "no");
        LibMpvNative.mpv_set_option_string(_mpv, "osd-level", "0");
        LibMpvNative.mpv_set_option_string(_mpv, "cache", "yes");
        LibMpvNative.mpv_set_option_string(_mpv, "network-timeout", "15");
        LibMpvNative.mpv_set_option_string(_mpv, "tls-verify", "yes");

        var rc = LibMpvNative.mpv_initialize(_mpv);
        if (rc < 0)
        {
            LibMpvNative.mpv_terminate_destroy(_mpv);
            _mpv = IntPtr.Zero;
            throw new InvalidOperationException($"音频引擎初始化失败：{LibMpvNative.ErrorString(rc)}");
        }
    }

    public void PlayUrl(string url, string? referer = null)
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return;
            LibMpvNative.Command(_mpv, "change-list", "http-header-fields", "clr", "");
            if (!string.IsNullOrWhiteSpace(referer))
                LibMpvNative.Command(_mpv, "change-list", "http-header-fields", "append", $"Referer: {referer}");
            LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
            var rc = LibMpvNative.Command(_mpv, "loadfile", url, "replace");
            _isPlaying = rc >= 0;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return;
            LibMpvNative.mpv_set_property_string(_mpv, "pause", "yes");
            _isPlaying = false;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return;
            LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
            _isPlaying = true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return;
            LibMpvNative.Command(_mpv, "stop");
            _isPlaying = false;
        }
    }

    public void SeekRatio(double ratio)
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return;
            double dur = 0;
            if (LibMpvNative.mpv_get_property(_mpv, "duration", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&dur)) < 0 || dur <= 0)
                return;
            var target = Math.Clamp(ratio, 0, 1) * dur;
            LibMpvNative.Command(_mpv, "seek", target.ToString("F3", CultureInfo.InvariantCulture), "absolute");
        }
    }

    public (double positionSec, double durationSec, bool idleActive, bool paused) GetState()
    {
        lock (_gate)
        {
            if (_disposed || _mpv == IntPtr.Zero) return (0, 0, true, true);
            // 非阻塞排空 libmpv 内部事件队列，防止长时播放导致事件队列堆积
            for (var i = 0; i < 16; i++)
            {
                var evPtr = LibMpvNative.mpv_wait_event(_mpv, 0);
                if (evPtr == IntPtr.Zero) break;
                var ev = *(LibMpvNative.MpvEvent*)evPtr;
                if (ev.EventId == LibMpvNative.MPV_EVENT_NONE) break;
            }
            double pos = 0;
            double dur = 0;
            int idle = 0;
            int paused = 0;
            LibMpvNative.mpv_get_property(_mpv, "time-pos", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&pos));
            LibMpvNative.mpv_get_property(_mpv, "duration", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&dur));
            LibMpvNative.mpv_get_property(_mpv, "idle-active", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&idle));
            LibMpvNative.mpv_get_property(_mpv, "pause", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&paused));
            var isIdle = idle != 0;
            var isPaused = paused != 0;
            if (isIdle) _isPlaying = false;
            return (double.IsFinite(pos) ? Math.Max(0, pos) : 0, double.IsFinite(dur) ? Math.Max(0, dur) : 0, isIdle, isPaused);
        }
    }

    public void DisposeInBackground()
    {
        IntPtr handle;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _isPlaying = false;
            handle = _mpv;
            _mpv = IntPtr.Zero;
        }
        if (handle != IntPtr.Zero)
        {
            try { LibMpvNative.CommandAsync(handle, "set", "pause", "yes"); } catch { }
            try { LibMpvNative.CommandAsync(handle, "set", "mute", "yes"); } catch { }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { LibMpvNative.mpv_terminate_destroy(handle); }
                catch (Exception ex) { CoreHost.ReportError(ex); }
            });
        }
    }

    public void Dispose()
    {
        IntPtr handle;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _isPlaying = false;
            handle = _mpv;
            _mpv = IntPtr.Zero;
        }
        if (handle != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_terminate_destroy(handle); }
            catch (Exception ex) { CoreHost.ReportError(ex); }
        }
    }
}
