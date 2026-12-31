using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Playback;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinRT;

namespace BiliTouch.WinUI.Playback;

public sealed record BackBufferProbeResult(
    int Width,
    int Height,
    int NonBlackPixels,
    int AccentDanmakuPixels,
    string? SavedImagePath);

public sealed record DetailedPlaybackStats(
    string EngineVersion,
    string GpuAdapter,
    string VideoCodec,
    string Hwdec,
    int VideoWidth,
    int VideoHeight,
    double Fps,
    string PixelFormat,
    string ColorPrimaries,
    string ColorTrc,
    string SurfaceModeSummary,
    string ColorManagementSummary,
    string EnhancementSummary,
    string AudioCodec,
    string AudioChannels,
    string AudioSampleRate,
    string AudioOutputSummary,
    long RenderedFrames,
    long DroppedFrames,
    double CacheSeconds);

/// <summary>
/// 基于 libmpv 原生 Direct3D 11 Render API（MPV_RENDER_API_TYPE_D3D11）与 WinUI 3 SwapChainPanel
/// 的全链路零拷贝 GPU 播放与弹幕同帧合成引擎：
///   d3d11va 硬件解码 → libmpv D3D11/libplacebo 渲染至 VRAM 缓存纹理 → CopyResource 至 backbuffer
///   → Win2D（Direct2D + DirectWrite）同设备同帧直绘 120Hz 弹幕与字幕 → IDXGISwapChain1 Present
///   → WinUI 3 SwapChainPanel（DirectComposition 同树硬件合成，零 Airspace、零 CPU 回传、零双 SwapChain 透明冲突）。
/// </summary>
public sealed unsafe class MpvSwapChainEngine : IPlaybackEngine
{
    // WinUI 3 Microsoft.UI.Xaml.Media.DXInterop.ISwapChainPanelNative IID
    private static readonly Guid SwapChainPanelNativeIid = new("63aad0b8-7c24-40ff-85a8-640d944cc325");

    private const ulong PropTimePos = 1;
    private const ulong PropDuration = 2;
    private const ulong PropPause = 3;
    private const ulong PropCoreIdle = 4;
    private const ulong PropVideoW = 5;
    private const ulong PropVideoH = 6;
    private const ulong PropPausedForCache = 7;
    private const ulong PropVideoRotate = 8;
    private const ulong PropEofReached = 9;
    private const ulong PropSeeking = 10;

    public readonly record struct BufferingSnapshot(
        bool PausedForCache,
        bool IsSeeking,
        int BufferingPercent,
        long CacheSpeedBytesPerSec,
        double CacheDurationSec);

    private sealed class ProbeRequest(string? saveBmpPath)
    {
        public string? SaveBmpPath { get; } = saveBmpPath;
        public TaskCompletionSource<BackBufferProbeResult> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class VideoFrameProbeRequest
    {
        public TaskCompletionSource<(int Width, int Height, byte[]? Bgra)> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _d3dLock = new();
    private readonly object _mpvLock = new();
    private readonly object _resizeLock = new();
    private readonly object _signalLock = new();
    private readonly AutoResetEvent _renderSignal = new(false);
    private bool _signalDisposed;
    private readonly D3D11DanmakuCompositor _danmaku = new();

    private SwapChainPanel? _panel;
    private DispatcherQueue? _uiQueue;
    private IntPtr _hostHwnd;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    // 只在可呈现的交换链发布或撤下时同步，UI 不等待整帧 D3D 绘制或 Present。
    private readonly object _mirrorGate = new();
    private IntPtr _mirrorSource;
    private ID3D11Texture2D? _videoCacheTex;
    private ID3D11Texture2D? _compositeTex;
    private long _overlayRetryAfter;
    private IntPtr _mpv;
    private IntPtr _renderCtx;
    private LibMpvNative.MpvRenderUpdateFn? _updateCallbackDelegate;

    private Thread? _renderThread;
    private Thread? _eventThread;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;
    private volatile bool _deviceLost;
    private volatile int _targetDanmakuHz = 60;
    private volatile bool _resizePending;
    private volatile bool _forceMpvRedraw;
    private volatile bool _parked;
    // Separate players have independent D3D locks. Do not overlap native Present
    // during a handoff, even if one thread already passed the parked check.
    private static readonly object PresentationGate = new();

    private bool _networkVod;
    // Distinct from explicit listen mode. Never change the audio track or reload the file.
    internal bool IslandAudioOnly { get; private set; }
    private string? _probePause;
    internal string IslandDiagnostics()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return "uninitialized";
            string Read(string key) => LibMpvNative.GetPropertyString(_mpv,key) ?? "-";
            return $"{State} pos={Position.TotalSeconds:F2}/{Duration.TotalSeconds:F2} frames={PresentedFrames} parked={_parked} yield={_yieldToForeground} userPause={_userRequestedPause} gate={_awaitingFirstFramePauseGate} pause={Read("pause")} idle={Read("core-idle")} cache={Read("paused-for-cache")} seeking={Read("seeking")} pts={Read("audio-pts")} vo={Read("vid")} ao={Read("current-ao")} {_probePause}";
        }
    }

    internal void CoolIslandVideo()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized || !_parked || !_networkVod || !_fileLoaded || IslandAudioOnly ||
                !IsVideoOutputEnabled || _userRequestedPause || State!=PlaybackState.Playing ||
                string.IsNullOrEmpty(_pendingAudioUri)) return;
            // A DASH audio request may have failed or fallen back to muxed audio.
            if (LibMpvNative.GetPropertyString(_mpv,"current-tracks/audio/external")!="yes" ||
                string.IsNullOrEmpty(LibMpvNative.GetPropertyString(_mpv,"audio-codec-name"))) return;
            IslandAudioOnly = LibMpvNative.mpv_set_property_string(_mpv,"vid","no")>=0;
        }
    }

    internal void WarmIslandVideo()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized || !IslandAudioOnly || !IsVideoOutputEnabled || (_parked && _userRequestedPause)) return;
            if (LibMpvNative.mpv_set_property_string(_mpv,"vid","auto")<0) return;
            IslandAudioOnly = false;
            _forceMpvRedraw = true;
        }
        SignalRender();
    }

    private bool _yieldToForeground;
    private string _normalCacheSeconds = "20";

    // mpv fills the forward cache even while paused. Keep the decoder and position.
    private void UpdateReadAheadLocked()
    {
        if (!_networkVod || !IsInitialized) return;
        bool stopped = _userRequestedPause && (_parked || _yieldToForeground);
        var seconds = stopped ? "0" : _parked ? "2" : _normalCacheSeconds;
        LibMpvNative.mpv_set_property_string(_mpv, "cache-secs", seconds);
        LibMpvNative.mpv_set_property_string(_mpv, "demuxer-readahead-secs", seconds);
        LibMpvNative.mpv_set_property_string(_mpv, "demuxer-max-bytes", stopped ? "512KiB" : _parked ? "8MiB" : "80MiB");
    }

    internal void YieldToForeground()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized || _isCurrentStreamLive) return;
            _yieldToForeground = true;
            Pause();
        }
    }

    internal void SetParked(bool parked)
    {
        lock (_mpvLock)
        {
            _parked = parked;
            if (!parked)
            {
                _yieldToForeground = false;
                WarmIslandVideo();
            }
            UpdateReadAheadLocked();
        }
        if (!parked) _forceMpvRedraw = true;
        SignalRender();
    }
    private volatile bool _hasVideoFrame;
    private volatile bool _clearVideoCachePending;
    private volatile bool _recreateSurfacePending;
    private volatile bool _desiredHdrSurface;
    private volatile bool _awaitingFirstFramePauseGate;
    private volatile bool _awaitingFirstFrameMuteGate;
    private volatile bool _userRequestedPause;
    private long _firstFrameGateDeadlineTick;
    private bool _hasEverOpenedStream;
    private volatile bool _isCurrentStreamLive;
    private volatile bool _pendingDeferredEnhancementReapply;
    private int _deferredEnhancementGen;
    private string _savedScale = "bilinear";
    private string _savedCscale = "bilinear";
    private string _savedDscale = "bilinear";
    private bool _savedDeband;
    private double _savedSharpen;
    private Format _surfaceFormat = Format.B8G8R8A8_UNorm;
    private bool _isHdrSurface;
    private DisplayColorInfo _displayInfo = new("", 8, false, 0f, 203f, 203f, "");
    private string _colorSummary = "SDR";
    private string _audioOutputSummary = "自动兼容";
    private bool _isMirrored;
    private bool _isLooping;
    private string _aspectMode = "auto";
    private bool _useCasShaderActive;
    private int _firstFrameNotified;
    private volatile ProbeRequest? _probeRequest;
    private volatile VideoFrameProbeRequest? _videoFrameProbeRequest;
    private int _targetWidth = 1280;
    private int _targetHeight = 720;
    private float _scaleX = 1f;
    private float _scaleY = 1f;
    private int _activeWidth = 1280;
    private int _activeHeight = 720;
    private float _activeScaleX = 1f;
    private float _activeScaleY = 1f;

    private long _renderedFrames;
    private long _presentedFrames;
    private int _videoWidth;
    private int _videoHeight;
    private int _sourceVideoWidth;
    private int _sourceVideoHeight;
    private bool _isPaused;
    private bool _isBuffering;
    private bool _isSeeking;
    private readonly PendingOpenSeek _openSeek = new();
    private long _startedEntry;
    private bool _isIdle = true;
    private volatile bool _isOpening;
    private volatile bool _fileLoaded;
    private volatile bool _eofReached;
    private int _eofNotified;
    private string _engineVersion = "";
    private string _gpuAdapterName = "";
    private uint _gpuVendorId;
    private VideoEnhancementPreset _activeEnhancementPreset = VideoEnhancementPreset.None;
    private bool _isEnhancementActive;
    private string _enhancementSummary = "未启用";
    private string _baseEnhancementLabel = "未启用";
    private bool _casAppliedLast;
    private string _hwVsrMode = ""; // "", "auto", "nvidia", "intel"
    private double _hwVsrScale = 2.0;
    private bool _nvidiaTrueHdr;
    private string _activeVppFilter = "";
    private string _activeVppStatus = "";
    private string _vppDriverConfirm = "";
    private bool _nvidiaHdrDriverConfirmed;
    private volatile string? _pendingAudioUri;
    private int _audioFallbackTried;

    public D3D11DanmakuCompositor Danmaku => _danmaku;
    public PlaybackEngineKind Kind => PlaybackEngineKind.LibMpv;
    public PlaybackState State { get; private set; } = PlaybackState.Idle;
    // The readiness flags are reset by OpenAsync, before handing a new file to mpv.
    internal bool HasStartedCurrentMedia => _fileLoaded &&
        (!IsVideoOutputEnabled || (_hasVideoFrame && Volatile.Read(ref _firstFrameNotified) != 0));
    private long _positionTicks;
    private int _positionQueued;
    internal volatile bool HiddenTimeline;
    private long _lastQuietPositionTick;
    private DispatcherQueueHandler? _deliverPosition;
    public TimeSpan Position => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));
    public TimeSpan Duration { get; private set; }
    public int Volume { get; private set; } = 100;
    public bool IsMuted { get; private set; }
    public double PlaybackRate { get; private set; } = 1.0;
    public bool IsInitialized => _mpv != IntPtr.Zero && _renderCtx != IntPtr.Zero && !_disposed && !_deviceLost;
    public int VideoRotation { get; private set; }
    public bool IsVideoOutputEnabled { get; private set; } = true;
    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);
    public long PresentedFrames => Interlocked.Read(ref _presentedFrames);
    public bool IsPausedByUser => _userRequestedPause;
    public bool IsPausedForCache => _isBuffering;
    public string GpuAdapterName => _gpuAdapterName;
    public uint GpuVendorId => _gpuVendorId;
    public string ActiveVppFilter => _activeVppFilter;
    public string VppDriverConfirmation => _vppDriverConfirm;
    public VideoEnhancementPreset ActiveEnhancementPreset => _activeEnhancementPreset;
    public bool IsEnhancementActive => _isEnhancementActive;
    public string EnhancementSummary => _enhancementSummary;
    public bool IsHdrSurfaceActive => _isHdrSurface;
    public string ColorSummary => _colorSummary;
    public string AudioOutputSummary => _audioOutputSummary;
    public bool IsMirrored => _isMirrored;
    public bool IsLooping => _isLooping;
    public string AspectMode => _aspectMode;
    public DisplayColorInfo DisplayInfo => _displayInfo;

    public event Action<PlaybackState>? StateChanged;
    public event Action<TimeSpan>? PositionChanged;
    public event Action<TimeSpan>? DurationChanged;
    public event Action<int, int>? VideoSizeChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? EndReached;
    public event Action? FirstFramePresented;

    public void AttachPanel(SwapChainPanel panel, DispatcherQueue uiQueue, float monitorDpiScale = 0f, IntPtr hostHwnd = default)
    {
        if (IsInitialized || _disposed) return;
        _panel = panel;
        _uiQueue = uiQueue;
        if (hostHwnd != IntPtr.Zero) _hostHwnd = hostHwnd;

        LibMpvNative.EnsureResolverRegistered();

        try
        {
            AttachPanelCore(panel, monitorDpiScale);
        }
        catch
        {
            // 若初始化中途失败（如 mpv_initialize / mpv_render_context_create 失败），立刻回滚已创建的原生 D3D11/DXGI/libmpv 句柄，绝不泄漏
            Interlocked.Exchange(ref _disposedFlag, 1);
            DisposeNativeResources();
            throw;
        }
    }

    public void SetHostWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hostHwnd == hwnd) return;
        _hostHwnd = hwnd;
        ReadDisplayMetrics();
    }

    private DispatcherQueueTimer? _displayRefresh;

    public void RefreshDisplayMetrics()
    {
        if (!IsInitialized || _uiQueue == null) return;
        // 保持交换链尺寸实时更新，只合并窗口移动和缩放触发的 DXGI / ICC 枚举。
        if (_displayRefresh == null)
        {
            _displayRefresh = _uiQueue.CreateTimer();
            _displayRefresh.IsRepeating = false;
            _displayRefresh.Interval = TimeSpan.FromMilliseconds(160);
            _displayRefresh.Tick += (_, _) => ReadDisplayMetrics();
        }
        if (!_displayRefresh.IsRunning) _displayRefresh.Start();
    }

    private void ReadDisplayMetrics()
    {
        if (!IsInitialized) return;
        var nextHz = QueryTargetDanmakuHz(_hostHwnd);
        _targetDanmakuHz = nextHz;
        var nextInfo = WinUiDisplayColorHelper.QueryDisplayForWindow(_hostHwnd);
        var changed = !string.Equals(nextInfo.DeviceName, _displayInfo.DeviceName, StringComparison.OrdinalIgnoreCase)
            || nextInfo.IsHdrActive != _displayInfo.IsHdrActive
            || MathF.Abs(nextInfo.MaxLuminance - _displayInfo.MaxLuminance) > 5f
            || !string.Equals(nextInfo.DefaultIccPath, _displayInfo.DefaultIccPath, StringComparison.OrdinalIgnoreCase);
        if (changed)
            ApplyColorAndHdrSettings(CoreSvc.Settings, allowSwapChainSwitch: true);
    }

    private void AttachPanelCore(SwapChainPanel panel, float monitorDpiScale)
    {
        var dpiX = monitorDpiScale > 0.25f ? monitorDpiScale : (panel.CompositionScaleX > 0 ? panel.CompositionScaleX : 1f);
        var dpiY = monitorDpiScale > 0.25f ? monitorDpiScale : (panel.CompositionScaleY > 0 ? panel.CompositionScaleY : 1f);
        var initW = Math.Max(64, (int)Math.Ceiling(panel.ActualWidth * Math.Max(1f, dpiX)));
        var initH = Math.Max(64, (int)Math.Ceiling(panel.ActualHeight * Math.Max(1f, dpiY)));
        _targetWidth = _activeWidth = initW;
        _targetHeight = _activeHeight = initH;
        _scaleX = _activeScaleX = dpiX;
        _scaleY = _activeScaleY = dpiY;

        // 1. 创建支持视频解码与 Direct2D BGRA 的多线程 D3D11 设备（优先遵循设置页指定解码显卡；自动模式下若启用 NVIDIA/Intel 硬件 VSR 或 RTX Video HDR，自动优选对应厂商 GPU）
        IDXGIAdapter1? preferredAdapter = null;
        try
        {
            var settings = CoreSvc.Settings;
            var wantedAdapter = settings.DecoderAdapterId;
            if (string.IsNullOrWhiteSpace(wantedAdapter) || string.Equals(wantedAdapter, "auto", StringComparison.OrdinalIgnoreCase))
                wantedAdapter = settings.UiAdapterId;
            if (!string.IsNullOrWhiteSpace(wantedAdapter) && !string.Equals(wantedAdapter, "auto", StringComparison.OrdinalIgnoreCase))
            {
                using var enumFactory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint idx = 0; enumFactory.EnumAdapters1(idx, out var cand).Success; idx++)
                {
                    var d = cand.Description1;
                    var id = $"{d.VendorId:X4}:{d.DeviceId:X4}";
                    if (string.Equals(id, wantedAdapter, StringComparison.OrdinalIgnoreCase) && (d.Flags & AdapterFlags.Software) == 0)
                    {
                        preferredAdapter = cand;
                        break;
                    }
                    cand.Dispose();
                }
            }
            else if (settings.HardwareAccelerationEnabled)
            {
                var enhActive = settings.ExperimentalVideoEnhancement && settings.VideoEnhancementActive;
                var enhMode = SettingsStore.NormalizeVideoEnhancementMode(settings.VideoEnhancementMode);
                uint wantedVendor = 0;
                if ((enhActive && enhMode == "NVIDIA_VSR") || settings.NvidiaTrueHdrEnabled)
                    wantedVendor = 0x10DE;
                else if (enhActive && enhMode == "INTEL_VSR")
                    wantedVendor = 0x8086;

                if (wantedVendor != 0)
                {
                    using var enumFactory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                    for (uint idx = 0; enumFactory.EnumAdapters1(idx, out var cand).Success; idx++)
                    {
                        var d = cand.Description1;
                        if (d.VendorId == wantedVendor && (d.Flags & AdapterFlags.Software) == 0)
                        {
                            preferredAdapter = cand;
                            break;
                        }
                        cand.Dispose();
                    }
                }
            }
        }
        catch { }

        try
        {
            var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
            if (preferredAdapter != null)
            {
                var hr = D3D11.D3D11CreateDevice(preferredAdapter, DriverType.Unknown, flags, levels, out _device, out _context);
                if (hr.Failure)
                    D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out _device, out _context).CheckError();
            }
            else
            {
                D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out _device, out _context).CheckError();
            }
        }
        finally
        {
            preferredAdapter?.Dispose();
        }

        using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            mt?.SetMultithreadProtected(true);
        }

        // 2. 探测当前窗口所在显示器 HDR / 峰值亮度 / 默认 ICC，并创建对应的 DXGI SwapChain（HDR 16-bit Float scRGB 或 SDR 8-bit BGRA）
        _displayInfo = WinUiDisplayColorHelper.QueryDisplayForWindow(_hostHwnd);
        _targetDanmakuHz = QueryTargetDanmakuHz(_hostHwnd);
        var wantHdr = ShouldUseHdrSurface(CoreSvc.Settings.HdrOutputMode, _displayInfo);
        _desiredHdrSurface = wantHdr;
        CreateSwapChainForFormatLocked(initW, initH, wantHdr);
        RecreateVideoCacheTextureLocked(initW, initH);
        SetPanelSwapChain(panel, _swapChain!.NativePointer);

        // 3. 把 Win2D 弹幕/字幕合成器直接绑定到同一个 D3D11 设备
        _danmaku.AttachDevice(_device, SignalRender);
        _danmaku.ApplySettings(CoreSvc.Settings);

        // 4. 初始化 libmpv（vo=libmpv + d3d11va 零拷贝硬件解码，读取设置页硬解、音频与缓冲配置）
        _mpv = LibMpvNative.mpv_create();
        if (_mpv == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create() 返回空句柄");

        // 订阅 v 级日志用于监听 d3d11vpp 真实驱动激活回执（NVIDIA RTX VSR / Intel VSR / RTX Video HDR）
        LibMpvNative.mpv_request_log_messages(_mpv, "v");

        SetOpt("vo", "libmpv");
        SetOpt("gpu-api", "d3d11");
        SetOpt("hwdec", CoreSvc.Settings.HardwareAccelerationEnabled ? "d3d11va" : "no");
        SetOpt("hwdec-codecs", "all");
        SetOpt("ao", "wasapi,openal");
        ApplyInitialAudioOptions(CoreSvc.Settings);
        SetOpt("aid", "auto");
        SetOpt("vid", "auto");
        SetOpt("initial-audio-sync", "yes");
        SetOpt("video-sync", "audio");
        // mpv and Win2D share this render thread. Submit video when due so
        // mpv_render_context_render does not sleep through the overlay deadlines.
        SetOpt("video-timing-offset", "0");
        SetOpt("volume-max", "150");
        SetOpt("keep-open", "yes");
        SetOpt("idle", "yes");
        SetOpt("osd-level", "0");
        SetOpt("audio-display", "no");
        SetOpt("audio-pitch-correction", "yes");
        SetOpt("cache", "yes");
        var cacheSecs = CoreSvc.Settings.AutoBufferPolicy
            ? 20
            : Math.Clamp((int)Math.Ceiling(CoreSvc.Settings.NetworkCachingMs / 100.0), 4, 40);
        SetOpt("cache-secs", cacheSecs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        SetOpt("demuxer-max-bytes", "80MiB");
        SetOpt("demuxer-max-back-bytes", "32MiB");
        SetOpt("network-timeout", "20");
        // 开启 FFmpeg HTTP 短暂断网/丢包透明重连（尤其是 HTTP-FLV 直播长连接，避免偶发丢包直接 EOF 停播）
        SetOpt("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_on_http_error=5xx,reconnect_delay_max=4");
        // Windows libmpv 通过系统 Schannel 信任库校验证书，开启 TLS 验证杜绝 MITM 劫持风险
        SetOpt("tls-verify", "yes");

        var initRc = LibMpvNative.mpv_initialize(_mpv);
        if (initRc < 0)
            throw new InvalidOperationException($"mpv_initialize 失败: {LibMpvNative.ErrorString(initRc)}");

        var ver = LibMpvNative.mpv_client_api_version();
        _engineVersion = $"libmpv {ver >> 16}.{ver & 0xFFFF} ({LibMpvNative.GetPropertyString(_mpv, "mpv-version")})";

        // 5. 挂载原生 Direct3D 11 Render Context
        var apiTypeBytes = Encoding.UTF8.GetBytes("d3d11\0");
        var d3d11Params = new LibMpvNative.MpvD3D11InitParams { Device = _device.NativePointer };
        fixed (byte* pApiType = apiTypeBytes)
        {
            var renderParams = stackalloc LibMpvNative.MpvRenderParam[3];
            renderParams[0] = new LibMpvNative.MpvRenderParam
            {
                Type = LibMpvNative.MPV_RENDER_PARAM_API_TYPE,
                Data = (IntPtr)pApiType
            };
            renderParams[1] = new LibMpvNative.MpvRenderParam
            {
                Type = LibMpvNative.MPV_RENDER_PARAM_D3D11_INIT_PARAMS,
                Data = (IntPtr)(&d3d11Params)
            };
            renderParams[2] = new LibMpvNative.MpvRenderParam
            {
                Type = LibMpvNative.MPV_RENDER_PARAM_INVALID,
                Data = IntPtr.Zero
            };

            var rc = LibMpvNative.mpv_render_context_create(out _renderCtx, _mpv, renderParams);
            if (rc < 0)
                throw new InvalidOperationException($"mpv_render_context_create(d3d11) 失败: {LibMpvNative.ErrorString(rc)}");
        }

        // 初始化后立刻下发独立 HDR/色彩/ICC 配置（与超分解耦）
        ApplyColorAndHdrSettings(CoreSvc.Settings, allowSwapChainSwitch: false);

        _updateCallbackDelegate = OnMpvRenderUpdate;
        LibMpvNative.mpv_render_context_set_update_callback(_renderCtx, _updateCallbackDelegate, IntPtr.Zero);

        // 6. 监听核心媒体属性（使用 dw/dh + rotate 计算真实显示宽高，防止手机旋转竖屏视频被误报为横屏引发横竖屏来回重排）
        LibMpvNative.mpv_observe_property(_mpv, PropTimePos, "time-pos", LibMpvNative.MPV_FORMAT_DOUBLE);
        LibMpvNative.mpv_observe_property(_mpv, PropDuration, "duration", LibMpvNative.MPV_FORMAT_DOUBLE);
        LibMpvNative.mpv_observe_property(_mpv, PropPause, "pause", LibMpvNative.MPV_FORMAT_FLAG);
        LibMpvNative.mpv_observe_property(_mpv, PropCoreIdle, "core-idle", LibMpvNative.MPV_FORMAT_FLAG);
        LibMpvNative.mpv_observe_property(_mpv, PropVideoW, "video-params/dw", LibMpvNative.MPV_FORMAT_INT64);
        LibMpvNative.mpv_observe_property(_mpv, PropVideoH, "video-params/dh", LibMpvNative.MPV_FORMAT_INT64);
        LibMpvNative.mpv_observe_property(_mpv, PropVideoRotate, "video-params/rotate", LibMpvNative.MPV_FORMAT_INT64);
        LibMpvNative.mpv_observe_property(_mpv, PropPausedForCache, "paused-for-cache", LibMpvNative.MPV_FORMAT_FLAG);
        // 关键：keep-open=yes 时流抵达 EOF 不会触发 END_FILE，而是置 eof-reached=yes + pause=yes；必须监听 eof-reached 才能准确通知 EndReached
        LibMpvNative.mpv_observe_property(_mpv, PropEofReached, "eof-reached", LibMpvNative.MPV_FORMAT_FLAG);
        // 监听 seeking，防止慢网拖拽/空降期间 paused-for-cache 尚未置位时误报 Idle 导致无缓冲提示且左下角变三角
        LibMpvNative.mpv_observe_property(_mpv, PropSeeking, "seeking", LibMpvNative.MPV_FORMAT_FLAG);

        // 7. 启动独立渲染线程与事件泵线程
        _renderThread = new Thread(RenderLoop)
        {
            Name = "BiliTouch.MpvD3D11Render",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread.Start();

        _eventThread = new Thread(EventLoop)
        {
            Name = "BiliTouch.MpvEvents",
            IsBackground = true
        };
        _eventThread.Start();

        SignalRender();
    }

    /// <summary>
    /// 支持平板竖屏模式单树双宿主切换：把已有的 DXGI SwapChain 无缝重绑到新的 SwapChainPanel，零重载不中断播放。
    /// </summary>
    public void RebindPanel(SwapChainPanel newPanel, float monitorDpiScale = 0f)
    {
        if (!IsInitialized || _swapChain == null) return;
        if (ReferenceEquals(_panel, newPanel)) return;
        if (_panel != null)
        {
            try { SetPanelSwapChain(_panel, IntPtr.Zero); } catch { }
        }
        _panel = newPanel;
        SetPanelSwapChain(newPanel, _swapChain.NativePointer);
        var dpiX = monitorDpiScale > 0.25f ? monitorDpiScale : newPanel.CompositionScaleX;
        var dpiY = monitorDpiScale > 0.25f ? monitorDpiScale : newPanel.CompositionScaleY;
        ResizeViewport(newPanel.ActualWidth, newPanel.ActualHeight, dpiX, dpiY);
    }

    // A second, read-only panel shares the last presented DXGI buffer during handoff.
    // It never resizes the chain or takes ownership from the playback window.
    internal bool TryMirrorFrame(SwapChainPanel target)
    {
        // 不访问 D3D 即时上下文。借用已成功呈现的交换链，重建或关闭时先撤下该指针。
        // 不在锁内调用 XAML，面板绑定期间用独立 COM 引用保证旧链仍然存活。
        IntPtr source;
        lock (_mirrorGate)
        {
            source = _mirrorSource;
            if (_disposed || !_hasVideoFrame || source == IntPtr.Zero) return false;
            Marshal.AddRef(source);
        }
        try
        {
            SetPanelSwapChain(target, source);
            return true;
        }
        catch (Exception ex) { Debug.WriteLine(ex); return false; }
        finally { Marshal.Release(source); }
    }

    internal static void ReleaseMirror(SwapChainPanel target)
    {
        try { SetPanelSwapChain(target, IntPtr.Zero); }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    public void ResizeViewport(double dipWidth, double dipHeight, float scaleX, float scaleY)
    {
        if (_disposed) return;
        var sx = scaleX > 0 ? scaleX : 1f;
        var sy = scaleY > 0 ? scaleY : 1f;
        var w = Math.Max(64, (int)Math.Ceiling(dipWidth * sx));
        var h = Math.Max(64, (int)Math.Ceiling(dipHeight * sy));

        lock (_resizeLock)
        {
            if (w == _targetWidth && h == _targetHeight && MathF.Abs(sx - _scaleX) < 0.001f && MathF.Abs(sy - _scaleY) < 0.001f)
                return;
            _targetWidth = w;
            _targetHeight = h;
            _scaleX = sx;
            _scaleY = sy;
            _resizePending = true;
        }
        SignalRender();
    }

    public Task OpenAsync(MediaSourceRequest request, CancellationToken ct = default)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized)
                throw new InvalidOperationException("MpvSwapChainEngine 尚未绑定 SwapChainPanel");

            LibMpvNative.Command(_mpv, "change-list", "http-header-fields", "clr", "");
            if (request.VideoUri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(request.Referer))
                    LibMpvNative.Command(_mpv, "change-list", "http-header-fields", "append", $"Referer: {request.Referer}");
                if (!string.IsNullOrWhiteSpace(request.UserAgent))
                    LibMpvNative.mpv_set_property_string(_mpv, "user-agent", request.UserAgent);
            }

            // B 站 DASH 音视频分离：libmpv 中不存在可写属性 "audio-file"（此前返回 -8 导致全程无声），
            // 必须通过 change-list audio-files clr/append 按完整单条参数写入（避免 URL 中分号/逗号被路径列表截断）！
            _pendingAudioUri = string.IsNullOrWhiteSpace(request.AudioUri) ? null : request.AudioUri;
            Interlocked.Exchange(ref _audioFallbackTried, 0);
            LibMpvNative.Command(_mpv, "change-list", "audio-files", "clr", "");
            if (!string.IsNullOrWhiteSpace(request.AudioUri))
            {
                var audioRc = LibMpvNative.Command(_mpv, "change-list", "audio-files", "append", request.AudioUri);
                if (audioRc < 0)
                {
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-files", request.AudioUri);
                }
            }
            LibMpvNative.mpv_set_property_string(_mpv, "aid", "auto");

            SetVolumeLocked(request.InitialVolume);
            SetMutedLocked(request.InitialMuted);
            SetRateLocked(request.InitialRate);

            // DASH 外挂音轨会继承 start。文件就绪后只定位一次，回拖时不重开流。
            _openSeek.Cancel();
            bool seekAfterLoad = PendingOpenSeek.AfterLoad(request.StartPositionSeconds, request.AudioUri, request.IsLive);
            LibMpvNative.mpv_set_property_string(_mpv, "start",
                !seekAfterLoad && request.StartPositionSeconds > 0.5
                    ? request.StartPositionSeconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                    : "none");

            if (IslandAudioOnly)
            {
                LibMpvNative.mpv_set_property_string(_mpv,"vid",IsVideoOutputEnabled ? "auto" : "no");
                IslandAudioOnly = false;
            }
            if (!_parked) _yieldToForeground = false;
            _networkVod = !request.IsLive && request.VideoUri.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            LibMpvNative.mpv_set_property_string(_mpv, "demuxer-max-bytes", "80MiB");
            if (request.IsLive)
            {
                LibMpvNative.mpv_set_property_string(_mpv, "network-timeout", "12");
                LibMpvNative.mpv_set_property_string(_mpv, "cache-secs", "8");
                LibMpvNative.mpv_set_property_string(_mpv, "demuxer-readahead-secs", "6");
                LibMpvNative.mpv_set_property_string(_mpv, "stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_on_http_error=5xx,reconnect_delay_max=3");
            }
            else
            {
                var vodCacheSecs = CoreSvc.Settings.AutoBufferPolicy
                    ? 20
                    : Math.Clamp((int)Math.Ceiling(CoreSvc.Settings.NetworkCachingMs / 100.0), 4, 40);
                var cacheStr = _normalCacheSeconds = vodCacheSecs.ToString(System.Globalization.CultureInfo.InvariantCulture);
                LibMpvNative.mpv_set_property_string(_mpv, "network-timeout", "20");
                LibMpvNative.mpv_set_property_string(_mpv, "cache-secs", cacheStr);
                LibMpvNative.mpv_set_property_string(_mpv, "demuxer-readahead-secs", cacheStr);
                LibMpvNative.mpv_set_property_string(_mpv, "stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_on_http_error=5xx,reconnect_delay_max=4");
            }

            _isCurrentStreamLive = request.IsLive;

            // 直播切线/自动容灾/切清晰度/切集时，若画质增强（硬件 VSR / RTX HDR / CAS / EWA / deband）处于开启态：
            // 必须先彻底卸载增强管线，让新流在纯净 d3d11va 下完成解码建链并稳定渲染首帧（180ms）后再重建，
            // 等效于手动“先关再开画质增强”，彻底根治 libmpv d3d11vpp / vo_gpu 沿用旧流纹理步幅与 FBO 导致的画面撕裂。
            if (_hasEverOpenedStream && HasActiveEnhancementPipelineLocked())
            {
                SuspendEnhancementPipelineLocked();
                Interlocked.Increment(ref _deferredEnhancementGen);
                _pendingDeferredEnhancementReapply = true;
            }
            else
            {
                Interlocked.Increment(ref _deferredEnhancementGen);
                _pendingDeferredEnhancementReapply = false;
            }

            _hasEverOpenedStream = true;
            _hasVideoFrame = false;
            _clearVideoCachePending = true;
            _isOpening = true;
            _isBuffering = false;
            _isSeeking = false;
            _fileLoaded = false;
            _eofReached = false;
            _userRequestedPause = _yieldToForeground;
            if (_parked) UpdateReadAheadLocked();
            Interlocked.Exchange(ref _eofNotified, 0);
            _videoWidth = 0;
            _videoHeight = 0;
            _sourceVideoWidth = 0;
            _sourceVideoHeight = 0;
            Interlocked.Exchange(ref _firstFrameNotified, 0);

            // 首帧音画同步门控：
            // - 点播/DASH：先以 pause=yes 等待首个真实视频帧渲染完成再同步放行，避免声音抢跑且不吞开头台词；
            // - 直播流：保持 pause=no 紧贴实时边缘，仅在首帧出画前短暂内部静音（上限 1.2s），避免黑屏先出声；
            // - 听视频（vid=no）：直接放行不拦截。
            if (IsVideoOutputEnabled)
            {
                if (request.IsLive)
                {
                    _awaitingFirstFramePauseGate = false;
                    _awaitingFirstFrameMuteGate = true;
                    Interlocked.Exchange(ref _firstFrameGateDeadlineTick, Environment.TickCount64 + 1400);
                    int gateMute = 1;
                    LibMpvNative.mpv_set_property(_mpv, "mute", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&gateMute));
                    LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
                }
                else
                {
                    _awaitingFirstFrameMuteGate = false;
                    _awaitingFirstFramePauseGate = true;
                    Interlocked.Exchange(ref _firstFrameGateDeadlineTick, Environment.TickCount64 + 2600);
                    LibMpvNative.mpv_set_property_string(_mpv, "pause", "yes");
                }
            }
            else
            {
                _awaitingFirstFramePauseGate = false;
                _awaitingFirstFrameMuteGate = false;
                Interlocked.Exchange(ref _firstFrameGateDeadlineTick, 0);
                LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
            }
            UpdateState(PlaybackState.Opening);

            var rc = LibMpvNative.Command(_mpv, "loadfile", request.VideoUri, "replace");
            if (rc >= 0 && seekAfterLoad)
                _openSeek.Arm(LibMpvNative.GetPropertyString(_mpv, "playlist/0/id"), request.StartPositionSeconds);
            if (rc < 0)
            {
                _isOpening = false;
                _awaitingFirstFramePauseGate = false;
                _awaitingFirstFrameMuteGate = false;
                var err = $"loadfile 失败: {LibMpvNative.ErrorString(rc)}";
                UpdateState(PlaybackState.Error);
                PostEvent(() => ErrorOccurred?.Invoke(err));
            }

            if (request.ExternalSubtitles != null)
            {
                foreach (var sub in request.ExternalSubtitles)
                {
                    if (!string.IsNullOrWhiteSpace(sub)) AddSubtitleTrackLocked(sub);
                }
            }
        }

        SignalRender();
        return Task.CompletedTask;
    }

    public void Play()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            _userRequestedPause = false;
            _yieldToForeground = false;
            UpdateReadAheadLocked();
            _awaitingFirstFramePauseGate = false;
            _isPaused = false;
            LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
            RecomputeState();
        }
    }

    public void Pause()
    {
        if (App.IsAutomatedMode) _probePause = Environment.StackTrace;
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            _userRequestedPause = true;
            UpdateReadAheadLocked();
            _awaitingFirstFramePauseGate = false;
            _isPaused = true;
            LibMpvNative.mpv_set_property_string(_mpv, "pause", "yes");
            RecomputeState();
        }
    }

    public void TogglePlayPause()
    {
        if (App.IsAutomatedMode) _probePause = Environment.StackTrace;
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            if (_awaitingFirstFramePauseGate)
            {
                _userRequestedPause = !_userRequestedPause;
                _yieldToForeground = false;
                UpdateReadAheadLocked();
                _awaitingFirstFramePauseGate = false;
                _isPaused = _userRequestedPause;
                LibMpvNative.mpv_set_property_string(_mpv, "pause", _userRequestedPause ? "yes" : "no");
                RecomputeState();
                return;
            }
            int pausedFlag = _isPaused ? 1 : 0;
            LibMpvNative.mpv_get_property(_mpv, "pause", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&pausedFlag));
            var nextPaused = pausedFlag == 0;
            _userRequestedPause = nextPaused;
            _yieldToForeground = false;
            UpdateReadAheadLocked();
            _isPaused = nextPaused;
            LibMpvNative.mpv_set_property_string(_mpv, "pause", nextPaused ? "yes" : "no");
            RecomputeState();
        }
    }

    public void Stop()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            _isOpening = false;
            _isBuffering = false;
            _isSeeking = false;
            _openSeek.Cancel();
            _isPaused = false;
            _isIdle = true;
            _awaitingFirstFramePauseGate = false;
            _awaitingFirstFrameMuteGate = false;
            _userRequestedPause = false;
            _clearVideoCachePending = true;
            _hasVideoFrame = false;
            _fileLoaded = false;
            _eofReached = false;
            Interlocked.Exchange(ref _eofNotified, 0);
            _videoWidth = 0;
            _videoHeight = 0;
            _sourceVideoWidth = 0;
            _sourceVideoHeight = 0;
            LibMpvNative.Command(_mpv, "stop");
            UpdateState(PlaybackState.Idle);
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            _openSeek.Cancel();
            _eofReached = false;
            Interlocked.Exchange(ref _eofNotified, 0);
            var sec = Math.Max(0, position.TotalSeconds);
            LibMpvNative.Command(_mpv, "seek", sec.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "absolute");
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            _openSeek.Cancel();
            _eofReached = false;
            Interlocked.Exchange(ref _eofNotified, 0);
            LibMpvNative.Command(_mpv, "seek", deltaSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "relative");
        }
    }

    public void SetVolume(int volumePercent)
    {
        lock (_mpvLock) SetVolumeLocked(volumePercent);
    }

    private void SetVolumeLocked(int volumePercent)
    {
        Volume = Math.Clamp(volumePercent, 0, 150);
        if (!IsInitialized) return;
        double v = Volume;
        LibMpvNative.mpv_set_property(_mpv, "volume", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&v));
    }

    public void SetMuted(bool muted)
    {
        lock (_mpvLock) SetMutedLocked(muted);
    }

    private void SetMutedLocked(bool muted)
    {
        IsMuted = muted;
        if (!IsInitialized) return;
        int flag = (muted || _awaitingFirstFrameMuteGate) ? 1 : 0;
        LibMpvNative.mpv_set_property(_mpv, "mute", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&flag));
    }

    private void ReleaseFirstFrameGateLocked()
    {
        if (!IsInitialized) return;
        if (_awaitingFirstFramePauseGate)
        {
            _awaitingFirstFramePauseGate = false;
            Interlocked.Exchange(ref _firstFrameGateDeadlineTick, 0);
            if (!_userRequestedPause)
            {
                _isPaused = false;
                LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
            }
            RecomputeState();
        }
        if (_awaitingFirstFrameMuteGate)
        {
            _awaitingFirstFrameMuteGate = false;
            Interlocked.Exchange(ref _firstFrameGateDeadlineTick, 0);
            int flag = IsMuted ? 1 : 0;
            LibMpvNative.mpv_set_property(_mpv, "mute", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&flag));
        }
    }

    private void ReleaseFirstFrameGateIfExpired()
    {
        if (!_awaitingFirstFramePauseGate && !_awaitingFirstFrameMuteGate) return;
        var deadline = Interlocked.Read(ref _firstFrameGateDeadlineTick);
        if (deadline <= 0 || Environment.TickCount64 < deadline) return;
        lock (_mpvLock)
        {
            ReleaseFirstFrameGateLocked();
        }
    }

    public void SetRate(double rate)
    {
        lock (_mpvLock) SetRateLocked(rate);
    }

    private void SetRateLocked(double rate)
    {
        PlaybackRate = Math.Clamp(rate, 0.25, 4.0);
        if (!IsInitialized) return;
        double r = PlaybackRate;
        LibMpvNative.mpv_set_property(_mpv, "speed", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&r));
    }

    private const string FidelityFxCasGlsl = """
        //!HOOK MAIN
        //!BIND HOOKED
        //!DESC BiliTouch FidelityFX CAS Adaptive Sharpen (HDR-Safe)

        vec4 hook() {
            float sharpness = 0.62;
            vec4 e = HOOKED_texOff(vec2(0.0, 0.0));
            vec3 b = HOOKED_texOff(vec2(0.0, -1.0)).rgb;
            vec3 d = HOOKED_texOff(vec2(-1.0, 0.0)).rgb;
            vec3 f = HOOKED_texOff(vec2(1.0, 0.0)).rgb;
            vec3 h = HOOKED_texOff(vec2(0.0, 1.0)).rgb;

            vec3 mnRGB = min(min(min(d, e.rgb), min(f, b)), h);
            vec3 mxRGB = max(max(max(d, e.rgb), max(f, b)), h);
            // HDR 安全归一化：不硬截断 >1.0 高光也不破坏 scRGB 宽色域负值
            vec3 safeMn = max(mnRGB, vec3(0.0));
            vec3 safeMx = max(mxRGB, vec3(1e-5));
            vec3 peakRef = max(safeMx, vec3(1.0));
            vec3 ampRGB = clamp(min(safeMn, peakRef * 2.0 - safeMx) / safeMx, 0.0, 1.0);
            ampRGB = inversesqrt(max(ampRGB, vec3(1e-5)));

            float peak = -3.0 * sharpness + 8.0;
            vec3 wRGB = -vec3(1.0) / (ampRGB * peak);
            vec3 rcpWeightRGB = vec3(1.0) / (1.0 + 4.0 * wRGB);

            vec3 window = (b + d) + (f + h);
            vec3 outColor = clamp((window * wRGB + e.rgb) * rcpWeightRGB, mnRGB, mxRGB);
            return vec4(outColor, e.a);
        }
        """;

    private const string ScRgbWindowsScaleGlsl = """
        //!HOOK OUTPUT
        //!BIND HOOKED
        //!DESC BiliTouch Windows scRGB Output Scale (10000 nits -> 80 nits = 1.0)

        vec4 hook() {
            vec4 c = HOOKED_texOff(vec2(0.0, 0.0));
            return vec4(c.rgb * 125.0, c.a);
        }
        """;

    private static string? EnsureShaderFile(string fileName, string content)
    {
        try
        {
            var root = string.IsNullOrEmpty(BiliTouch.Services.AppPaths.CacheRoot)
                ? Path.GetTempPath()
                : BiliTouch.Services.AppPaths.CacheRoot;
            var dir = Path.Combine(root, "shaders");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, fileName);
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
                File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return path;
        }
        catch
        {
            return null;
        }
    }

    private bool SyncGlslShaders(bool useCas, bool useScRgbScale)
    {
        if (!IsInitialized) return false;
        var list = new List<string>(2);
        var casAdded = false;
        if (useCas)
        {
            var casPath = EnsureShaderFile("bilitouch-cas.glsl", FidelityFxCasGlsl);
            if (!string.IsNullOrEmpty(casPath))
            {
                list.Add(casPath);
                casAdded = true;
            }
        }
        if (useScRgbScale)
        {
            var scPath = EnsureShaderFile("bilitouch-scrgb-scale.glsl", ScRgbWindowsScaleGlsl);
            if (!string.IsNullOrEmpty(scPath))
                list.Add(scPath);
        }
        var joined = list.Count == 0 ? "" : string.Join(";", list);
        var rc = LibMpvNative.mpv_set_property_string(_mpv, "glsl-shaders", joined);
        return casAdded && rc >= 0;
    }

    private static bool ShouldUseHdrSurface(string? hdrOutputMode, DisplayColorInfo display)
    {
        var norm = SettingsStore.NormalizeHdrOutputMode(hdrOutputMode);
        if (norm == "Passthrough") return true;
        if (norm == "ToneMap") return false;
        return display.IsHdrActive;
    }

    private void CreateSwapChainForFormatLocked(int width, int height, bool wantHdr)
    {
        if (_device == null) return;
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice3>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory2 = adapter.GetParent<IDXGIFactory2>();

        var adDesc = adapter.Description;
        _gpuAdapterName = adDesc.Description?.Trim() ?? "";
        _gpuVendorId = adDesc.VendorId;

        IDXGISwapChain1? created = null;
        var activeHdr = false;
        var fmt = Format.B8G8R8A8_UNorm;

        if (wantHdr)
        {
            try
            {
                // Windows Advanced Color 原生 16-bit Float scRGB（1.0 = 80 nits, 2.5375 = 203 nits SDR 白, 9.01 = 721 nits）：
                // 同时兼容 libmpv D3D11 无损宽色域 HDR 输出与 Win2D (Direct2D) 同表面硬件弹幕合成！
                var hdrDesc = new SwapChainDescription1
                {
                    Width = (uint)Math.Max(64, width),
                    Height = (uint)Math.Max(64, height),
                    Format = Format.R16G16B16A16_Float,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 3,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipSequential,
                    AlphaMode = AlphaMode.Ignore,
                    Flags = SwapChainFlags.None
                };
                created = factory2.CreateSwapChainForComposition(_device, hdrDesc);
                using var sc3 = created.QueryInterfaceOrNull<IDXGISwapChain3>();
                if (sc3 != null)
                {
                    sc3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
                    activeHdr = true;
                    fmt = Format.R16G16B16A16_Float;
                }
                else
                {
                    created.Dispose();
                    created = null;
                }
            }
            catch
            {
                created?.Dispose();
                created = null;
            }
        }

        if (created == null)
        {
            var sdrDesc = new SwapChainDescription1
            {
                Width = (uint)Math.Max(64, width),
                Height = (uint)Math.Max(64, height),
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 3,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None
            };
            created = factory2.CreateSwapChainForComposition(_device, sdrDesc);
            using var sc3 = created.QueryInterfaceOrNull<IDXGISwapChain3>();
            try { sc3?.SetColorSpace1(ColorSpaceType.RgbFullG22NoneP709); } catch { }
            activeHdr = false;
            fmt = Format.B8G8R8A8_UNorm;
        }

        try { _swapChain2?.Dispose(); } catch { }
        try { _swapChain?.Dispose(); } catch { }
        _swapChain = created;
        _swapChain2 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain2>();
        _surfaceFormat = fmt;
        _isHdrSurface = activeHdr;
        ApplyScaleTransformLocked(_scaleX, _scaleY);
    }

    private void ApplyInitialAudioOptions(SettingsStore settings)
    {
        var dev = string.IsNullOrWhiteSpace(settings.AudioOutputDevice) ? "auto" : settings.AudioOutputDevice;
        SetOpt("audio-device", dev);
        var mode = SettingsStore.NormalizeAudioOutputMode(settings.AudioOutputMode);
        switch (mode)
        {
            case "SpdifBitstream":
                SetOpt("audio-spdif", "eac3,ac3");
                SetOpt("audio-exclusive", "yes");
                SetOpt("audio-channels", "auto");
                SetOpt("ad-lavc-downmix", "no");
                _audioOutputSummary = "源码直通 (WASAPI 独占 E-AC-3/AC-3)";
                break;
            case "Multichannel51":
                SetOpt("audio-spdif", "");
                SetOpt("audio-exclusive", "no");
                SetOpt("audio-channels", "5.1");
                SetOpt("ad-lavc-downmix", "no");
                _audioOutputSummary = "多声道 5.1 PCM 直出 (适配杜比空间音效)";
                break;
            default:
                SetOpt("audio-spdif", "");
                SetOpt("audio-exclusive", "no");
                SetOpt("audio-channels", "auto-safe");
                SetOpt("ad-lavc-downmix", "yes");
                _audioOutputSummary = "自动兼容";
                break;
        }
    }

    /// <summary>热切换音频输出模式与设备（自动兼容 / 多声道 5.1 直出 / HDMI 源码直通），通过 ao-reload 立即生效。</summary>
    public void ApplyAudioOutputSettings(SettingsStore settings)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            var dev = string.IsNullOrWhiteSpace(settings.AudioOutputDevice) ? "auto" : settings.AudioOutputDevice;
            LibMpvNative.mpv_set_property_string(_mpv, "audio-device", dev);
            var mode = SettingsStore.NormalizeAudioOutputMode(settings.AudioOutputMode);
            switch (mode)
            {
                case "SpdifBitstream":
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-spdif", "eac3,ac3");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "yes");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-channels", "auto");
                    LibMpvNative.mpv_set_property_string(_mpv, "ad-lavc-downmix", "no");
                    _audioOutputSummary = "源码直通 (WASAPI 独占 E-AC-3/AC-3)";
                    break;
                case "Multichannel51":
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-spdif", "");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-channels", "5.1");
                    LibMpvNative.mpv_set_property_string(_mpv, "ad-lavc-downmix", "no");
                    _audioOutputSummary = "多声道 5.1 PCM 直出 (适配杜比空间音效)";
                    break;
                default:
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-spdif", "");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                    LibMpvNative.mpv_set_property_string(_mpv, "audio-channels", "auto-safe");
                    LibMpvNative.mpv_set_property_string(_mpv, "ad-lavc-downmix", "yes");
                    _audioOutputSummary = "自动兼容";
                    break;
            }
            LibMpvNative.CommandAsync(_mpv, "ao-reload");
        }
    }

    /// <summary>
    /// 独立管理 HDR / 杜比视界输出模式、色调映射算法、目标峰值亮度与显示器 ICC 色彩配置文件（与超分辨率彻底解耦）。
    /// </summary>
    public void ApplyColorAndHdrSettings(SettingsStore settings, bool allowSwapChainSwitch = true)
    {
        if (!IsInitialized) return;
        _displayInfo = WinUiDisplayColorHelper.QueryDisplayForWindow(_hostHwnd);
        var wantHdr = ShouldUseHdrSurface(settings.HdrOutputMode, _displayInfo);

        if (allowSwapChainSwitch && wantHdr != _isHdrSurface)
        {
            // 先请求在渲染线程重建 16-bit/8-bit SwapChain，等真实表面切换成功（或回落 SDR）后再统一下发 target-trc 与 scRGB 缩放着色器，彻底杜绝 8-bit SDR 表面误跑 *125.0 过曝
            _desiredHdrSurface = wantHdr;
            _recreateSurfacePending = true;
            SignalRender();
            return;
        }

        lock (_mpvLock)
        {
            ApplyColorPipelineForActiveSurfaceLocked(settings);
        }

        _forceMpvRedraw = true;
        SignalRender();
    }

    private void ApplyColorPipelineForActiveSurfaceLocked(SettingsStore settings)
    {
        if (!IsInitialized) return;
        var useHdrTarget = _isHdrSurface;
        var algo = SettingsStore.NormalizeToneMappingAlgorithm(settings.HdrToneMappingAlgorithm);
        var computePeak = settings.HdrComputePeak;
        var iccMode = SettingsStore.NormalizeIccProfileMode(settings.IccProfileMode);
        var iccPath = settings.IccProfilePath ?? "";

        if (useHdrTarget)
        {
            // 原生 16-bit Float scRGB HDR 直通管线：libmpv target-trc=scrgb (1.0=10000 nits) 经 OUTPUT 缩放 *125.0 精准对齐 Windows scRGB (1.0=80 nits, 2.5375=203 nits)
            var peakNits = settings.HdrTargetPeakNits > 0
                ? settings.HdrTargetPeakNits
                : (int)Math.Clamp(Math.Round(_displayInfo.MaxLuminance), 203, 2000);
            LibMpvNative.mpv_set_property_string(_mpv, "target-trc", "scrgb");
            LibMpvNative.mpv_set_property_string(_mpv, "target-prim", "bt.709");
            LibMpvNative.mpv_set_property_string(_mpv, "target-peak", peakNits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            LibMpvNative.mpv_set_property_string(_mpv, "tone-mapping", algo);
            // 原生 HDR 直通（含杜比视界）直接按显示器真实峰值亮度线性直出，关闭 vo_gpu 每帧全分辨率计算峰值同步管线（杜绝 4K 杜比视界弹幕掉帧与亮度泵动）
            LibMpvNative.mpv_set_property_string(_mpv, "hdr-compute-peak", "no");
            LibMpvNative.mpv_set_property_string(_mpv, "gamut-mapping-mode", "perceptual");
            SyncGlslShaders(!_pendingDeferredEnhancementReapply && _useCasShaderActive, useScRgbScale: true);

            if (iccMode == "Custom" && !string.IsNullOrWhiteSpace(iccPath) && File.Exists(iccPath))
            {
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile-auto", "no");
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile", iccPath);
                _colorSummary = $"HDR 直通 (16-bit scRGB {peakNits} nits) + 自定义 ICC ({Path.GetFileName(iccPath)})";
            }
            else
            {
                // HDR 直通下自动跳过 SDR ICC，防止 Windows ACM 与 ICC 双重伽马校色发灰
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile-auto", "no");
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile", "");
                _colorSummary = $"HDR 直通 (16-bit scRGB · 峰值 {peakNits} nits · 溢出 {algo})";
            }
        }
        else
        {
            // SDR / HDR→SDR 独立色调映射管线
            LibMpvNative.mpv_set_property_string(_mpv, "target-trc", "auto");
            LibMpvNative.mpv_set_property_string(_mpv, "target-prim", "auto");
            var peakStr = settings.HdrTargetPeakNits > 0
                ? settings.HdrTargetPeakNits.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "203";
            LibMpvNative.mpv_set_property_string(_mpv, "target-peak", peakStr);
            LibMpvNative.mpv_set_property_string(_mpv, "tone-mapping", algo);
            LibMpvNative.mpv_set_property_string(_mpv, "hdr-compute-peak", computePeak ? "yes" : "no");
            LibMpvNative.mpv_set_property_string(_mpv, "gamut-mapping-mode", "perceptual");
            SyncGlslShaders(!_pendingDeferredEnhancementReapply && _useCasShaderActive, useScRgbScale: false);

            string iccTag;
            if (iccMode == "Custom" && !string.IsNullOrWhiteSpace(iccPath) && File.Exists(iccPath))
            {
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile-auto", "no");
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile", iccPath);
                iccTag = $"ICC: {Path.GetFileName(iccPath)}";
            }
            else if (iccMode == "Auto")
            {
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile", "");
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile-auto", "yes");
                iccTag = string.IsNullOrWhiteSpace(_displayInfo.DefaultIccPath)
                    ? "自动显示器 ICC"
                    : $"自动 ICC ({Path.GetFileName(_displayInfo.DefaultIccPath)})";
            }
            else
            {
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile-auto", "no");
                LibMpvNative.mpv_set_property_string(_mpv, "icc-profile", "");
                iccTag = "ICC 关";
            }
            _colorSummary = $"SDR 色调映射 ({algo}{(computePeak ? "+动态峰值" : "")}) · {iccTag}";
        }

        _nvidiaTrueHdr = settings.NvidiaTrueHdrEnabled;
        if (_nvidiaTrueHdr)
        {
            if (!settings.HardwareAccelerationEnabled)
                _colorSummary += " · RTX Video HDR (需开启 GPU 硬解)";
            else if (_gpuVendorId == 0x10DE)
                _colorSummary += " · RTX Video HDR (SDR→HDR)";
            else
                _colorSummary += " · RTX Video HDR (重开播放器自动切至 N 卡)";
        }
        if (!_pendingDeferredEnhancementReapply)
            RebuildHardwareVppFilter();
    }

    /// <summary>
    /// 响应设置页的「视频画质增强 / 超分辨率」（与 HDR 色调映射彻底解耦）：
    /// 保留原有两套综合预设，并支持「仅 EWA 纯超分」「仅 Spline36 纯缩放」「自由组合自定义」
    /// 以及原生显卡硬件 AI 超分（NVIDIA RTX VSR / Intel VSR，经 libmpv d3d11vpp 零拷贝硬解直出）。
    /// </summary>
    public void ApplyEnhancementSettings(bool experimentalEnabled, bool active, string? mode, bool hdrToneMap)
    {
        var s = CoreSvc.Settings;
        ApplyEnhancementSettings(experimentalEnabled, active, mode, s.VideoScalerAlgorithm, s.VideoCasSharpen, s.VideoDeband, s.HardwareVsrScale);
    }

    public void ApplyEnhancementSettings(bool experimentalEnabled, bool active, string? mode, string? customScaler, bool customCas, bool customDeband, double? hardwareVsrScale = null)
    {
        if (!IsInitialized) return;
        if (!experimentalEnabled || !active)
        {
            SetEnhancementPreset(VideoEnhancementPreset.None);
            return;
        }

        var normMode = SettingsStore.NormalizeVideoEnhancementMode(mode);
        switch (normMode)
        {
            case "显卡硬件VSR":
                _hwVsrMode = "auto";
                _hwVsrScale = SettingsStore.NormalizeHardwareVsrScale(hardwareVsrScale ?? CoreSvc.Settings.HardwareVsrScale);
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "spline36",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "显卡硬件 AI 超分（自动）",
                    keepHwVsrMode: true);
                break;

            case "NVIDIA_VSR":
                _hwVsrMode = "nvidia";
                _hwVsrScale = SettingsStore.NormalizeHardwareVsrScale(hardwareVsrScale ?? CoreSvc.Settings.HardwareVsrScale);
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "spline36",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "NVIDIA RTX VSR",
                    keepHwVsrMode: true);
                break;

            case "INTEL_VSR":
                _hwVsrMode = "intel";
                _hwVsrScale = SettingsStore.NormalizeHardwareVsrScale(hardwareVsrScale ?? CoreSvc.Settings.HardwareVsrScale);
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "spline36",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "Intel VSR",
                    keepHwVsrMode: true);
                break;

            case "视频处理器缩放":
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "spline36",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: true,
                    sharpen: 0.28,
                    useCasShader: true,
                    label: "Spline36 缩放 + CAS 锐化 + 去色带");
                break;

            case "仅EWA超分":
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "ewa_lanczossharp",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "仅 EWA 超分（无锐化/无去色带）");
                break;

            case "仅Spline36超分":
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "spline36",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "仅 Spline36 超分（无锐化/无去色带）");
                break;

            case "自定义超分":
                var scaler = SettingsStore.NormalizeScalerAlgorithm(customScaler);
                var parts = new List<string>();
                if (scaler != "bilinear") parts.Add($"超分 {scaler}");
                if (customCas) parts.Add("CAS 锐化");
                if (customDeband) parts.Add("去色带");
                var customActive = scaler != "bilinear" || customCas || customDeband;
                ApplyEnhancementCore(
                    preset: customActive ? VideoEnhancementPreset.HighQuality : VideoEnhancementPreset.None,
                    scale: scaler,
                    cscale: scaler == "bilinear" ? "bilinear" : "spline36",
                    dscale: scaler == "bilinear" ? "bilinear" : "mitchell",
                    deband: customDeband,
                    sharpen: customCas ? 0.25 : 0,
                    useCasShader: customCas,
                    label: customActive ? string.Join(" + ", parts) : "未启用");
                break;

            default:
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "ewa_lanczossharp",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: true,
                    sharpen: 0.36,
                    useCasShader: true,
                    label: "EWA 超分 + CAS 锐化 + 去色带");
                break;
        }
    }

    public void SetEnhancementPreset(VideoEnhancementPreset preset)
    {
        if (!IsInitialized) return;
        switch (preset)
        {
            case VideoEnhancementPreset.None:
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.None,
                    scale: "bilinear",
                    cscale: "bilinear",
                    dscale: "bilinear",
                    deband: false,
                    sharpen: 0,
                    useCasShader: false,
                    label: "未启用");
                break;
            case VideoEnhancementPreset.HighQuality:
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HighQuality,
                    scale: "ewa_lanczossharp",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: true,
                    sharpen: 0.36,
                    useCasShader: true,
                    label: "EWA 超分 + CAS 锐化 + 去色带");
                break;
            case VideoEnhancementPreset.AnimeCrisp:
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.AnimeCrisp,
                    scale: "ewa_lanczossharp",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: true,
                    sharpen: 0.55,
                    useCasShader: true,
                    label: "二次元清晰 (EWA + CAS 强锐化)");
                break;
            case VideoEnhancementPreset.HdrToneMap:
                ApplyEnhancementCore(
                    preset: VideoEnhancementPreset.HdrToneMap,
                    scale: "ewa_lanczossharp",
                    cscale: "spline36",
                    dscale: "mitchell",
                    deband: true,
                    sharpen: 0.25,
                    useCasShader: true,
                    label: "EWA 超分 + CAS 锐化");
                break;
        }
    }

    private bool HasActiveEnhancementPipelineLocked()
        => _isEnhancementActive
           || !string.IsNullOrEmpty(_activeVppFilter)
           || !string.IsNullOrEmpty(_hwVsrMode)
           || _nvidiaTrueHdr
           || _useCasShaderActive
           || _savedDeband
           || _savedSharpen > 0.001
           || !string.Equals(_savedScale, "bilinear", StringComparison.OrdinalIgnoreCase);

    private void SuspendEnhancementPipelineLocked()
    {
        if (!IsInitialized) return;
        _activeVppFilter = "";
        _vppDriverConfirm = "";
        _nvidiaHdrDriverConfirmed = false;
        LibMpvNative.mpv_set_property_string(_mpv, "vf", _isMirrored ? "hflip" : "");
        LibMpvNative.mpv_set_property_string(_mpv, "scale", "bilinear");
        LibMpvNative.mpv_set_property_string(_mpv, "cscale", "bilinear");
        LibMpvNative.mpv_set_property_string(_mpv, "dscale", "bilinear");
        LibMpvNative.mpv_set_property_string(_mpv, "deband", "no");
        LibMpvNative.mpv_set_property_string(_mpv, "sigmoid-upscaling", "no");
        LibMpvNative.mpv_set_property_string(_mpv, "correct-downscaling", "no");
        LibMpvNative.mpv_set_property_string(_mpv, "scale-antiring", "0");
        LibMpvNative.mpv_set_property_string(_mpv, "sharpen", "0");
        SyncGlslShaders(useCas: false, _isHdrSurface);
    }

    private void ApplySavedEnhancementPipelineLocked()
    {
        if (!IsInitialized) return;
        LibMpvNative.mpv_set_property_string(_mpv, "scale", _savedScale);
        LibMpvNative.mpv_set_property_string(_mpv, "cscale", _savedCscale);
        LibMpvNative.mpv_set_property_string(_mpv, "dscale", _savedDscale);
        LibMpvNative.mpv_set_property_string(_mpv, "deband", _savedDeband ? "yes" : "no");
        var upscaleActive = !string.Equals(_savedScale, "bilinear", StringComparison.OrdinalIgnoreCase);
        LibMpvNative.mpv_set_property_string(_mpv, "sigmoid-upscaling", upscaleActive ? "yes" : "no");
        LibMpvNative.mpv_set_property_string(_mpv, "correct-downscaling", upscaleActive ? "yes" : "no");
        LibMpvNative.mpv_set_property_string(_mpv, "scale-antiring", upscaleActive ? "0.7" : "0");
        LibMpvNative.mpv_set_property_string(_mpv, "sharpen", _savedSharpen.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        _casAppliedLast = SyncGlslShaders(_useCasShaderActive, _isHdrSurface);
        RebuildHardwareVppFilter();
    }

    private void ScheduleDeferredEnhancementReapply(int expectedGen, int delayMs = 180)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            try
            {
                var applied = false;
                lock (_mpvLock)
                {
                    if (_disposed || !IsInitialized || !_fileLoaded || !_hasVideoFrame) return;
                    if (!_pendingDeferredEnhancementReapply || Volatile.Read(ref _deferredEnhancementGen) != expectedGen) return;
                    _pendingDeferredEnhancementReapply = false;
                    ApplySavedEnhancementPipelineLocked();
                    applied = true;
                }
                if (applied)
                {
                    _forceMpvRedraw = true;
                    SignalRender();
                }
            }
            catch { }
        }, TaskScheduler.Default);
    }

    private void ApplyEnhancementCore(
        VideoEnhancementPreset preset,
        string scale,
        string cscale,
        string dscale,
        bool deband,
        double sharpen,
        bool useCasShader,
        string label,
        bool keepHwVsrMode = false)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            Interlocked.Increment(ref _deferredEnhancementGen);
            _pendingDeferredEnhancementReapply = false;

            if (!keepHwVsrMode)
                _hwVsrMode = "";

            _activeEnhancementPreset = preset;
            _isEnhancementActive = preset != VideoEnhancementPreset.None;
            _baseEnhancementLabel = label;

            _savedScale = scale;
            _savedCscale = cscale;
            _savedDscale = dscale;
            _savedDeband = deband;
            _savedSharpen = sharpen;
            _useCasShaderActive = useCasShader;

            ApplySavedEnhancementPipelineLocked();
        }

        // 暂停态切换画质增强也立即重绘一帧，方便用户定格画面实时对比
        _forceMpvRedraw = true;
        SignalRender();
    }

    /// <summary>
    /// 统一合成 libmpv D3D11 视频处理器硬件滤镜（NVIDIA RTX VSR / Intel VSR / NVIDIA RTX Video HDR），
    /// 并与水平镜像（hflip）无冲突拼接。4K 及以上源视频自动跳过 VSR 倍增以免爆显存。
    /// </summary>
    private void RebuildHardwareVppFilter()
    {
        if (!IsInitialized) return;
        var hwdecEnabled = CoreSvc.Settings.HardwareAccelerationEnabled;
        var isNvidia = _gpuVendorId == 0x10DE;
        var isIntel = _gpuVendorId == 0x8086;

        string? activeVsrVendor = null;
        string vppStatus = "";

        if (!string.IsNullOrEmpty(_hwVsrMode))
        {
            if (!hwdecEnabled)
            {
                vppStatus = "硬件 VSR 需开启 GPU 硬解（回退 Spline36）";
            }
            else if (_hwVsrMode == "nvidia")
            {
                if (isNvidia) activeVsrVendor = "nvidia";
                else vppStatus = "NVIDIA RTX VSR 需 N 卡解码（重开播放器自动切至 RTX 显卡，当前临时 Spline36）";
            }
            else if (_hwVsrMode == "intel")
            {
                if (isIntel) activeVsrVendor = "intel";
                else vppStatus = "Intel VSR 需 Intel 显卡解码（重开播放器自动切至 Intel 显卡，当前临时 Spline36）";
            }
            else // "auto"
            {
                if (isNvidia) activeVsrVendor = "nvidia";
                else if (isIntel) activeVsrVendor = "intel";
                else vppStatus = "当前显卡不支持硬件 VSR（已回退 Spline36）";
            }
        }

        var sourceIsUltraHd = _sourceVideoHeight > 1440 || _sourceVideoWidth > 2560;
        var scaleVal = SettingsStore.NormalizeHardwareVsrScale(_hwVsrScale);
        var doVsrScale = activeVsrVendor != null && !sourceIsUltraHd && scaleVal > 1.01;
        var doNvidiaHdr = _nvidiaTrueHdr && hwdecEnabled && isNvidia;

        string vpp = "";
        if (doVsrScale && doNvidiaHdr && activeVsrVendor == "nvidia")
        {
            var s = scaleVal.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            vpp = $"d3d11vpp:scale={s}:scaling-mode=nvidia:nvidia-true-hdr=yes:deint=no";
            vppStatus = $"NVIDIA RTX VSR {s}x + RTX Video HDR (d3d11vpp)";
        }
        else if (doVsrScale)
        {
            var s = scaleVal.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            vpp = $"d3d11vpp:scale={s}:scaling-mode={activeVsrVendor}:deint=no";
            vppStatus = activeVsrVendor == "nvidia"
                ? $"NVIDIA RTX VSR {s}x (d3d11vpp)"
                : $"Intel VSR {s}x (d3d11vpp)";
        }
        else if (doNvidiaHdr)
        {
            vpp = "d3d11vpp:scale=1:nvidia-true-hdr=yes:deint=no";
            if (activeVsrVendor != null && sourceIsUltraHd)
                vppStatus = "源视频已达 4K，跳过硬件倍增 · RTX Video HDR 已启用";
        }
        else if (activeVsrVendor != null && sourceIsUltraHd)
        {
            vppStatus = "源视频已达 4K，自动跳过硬件超分倍增";
        }

        var filterChanged = !string.Equals(_activeVppFilter, vpp, StringComparison.Ordinal);
        _activeVppFilter = vpp;
        _activeVppStatus = vppStatus;
        if (filterChanged)
        {
            _vppDriverConfirm = "";
            _nvidiaHdrDriverConfirmed = false;
        }
        SyncVideoFilters();
        RefreshEnhancementSummary();
    }

    private void SyncVideoFilters()
    {
        if (!IsInitialized) return;
        var filters = new List<string>(2);
        if (!string.IsNullOrEmpty(_activeVppFilter))
            filters.Add(_activeVppFilter);
        if (_isMirrored)
            filters.Add("hflip");
        var joined = filters.Count == 0 ? "" : string.Join(",", filters);
        var rc = LibMpvNative.mpv_set_property_string(_mpv, "vf", joined);
        if (rc < 0 && !string.IsNullOrEmpty(_activeVppFilter))
        {
            _activeVppFilter = "";
            _activeVppStatus = $"硬件滤镜不可用 ({LibMpvNative.ErrorString(rc)})，已回退 Spline36";
            LibMpvNative.mpv_set_property_string(_mpv, "vf", _isMirrored ? "hflip" : "");
        }
    }

    private void RefreshEnhancementSummary()
    {
        var gpuTag = string.IsNullOrEmpty(_gpuAdapterName) ? "D3D11 GPU" : _gpuAdapterName;
        if (!string.IsNullOrEmpty(_hwVsrMode))
        {
            var detail = string.IsNullOrEmpty(_activeVppStatus) ? _baseEnhancementLabel : _activeVppStatus;
            var drvTag = string.IsNullOrEmpty(_vppDriverConfirm) ? "" : $" · {_vppDriverConfirm}";
            _enhancementSummary = $"已启用 · {detail}{drvTag} [{gpuTag}]";
        }
        else
        {
            var hdrTag = _nvidiaHdrDriverConfirmed ? " · RTX Video HDR 已激活" : "";
            _enhancementSummary = _isEnhancementActive
                ? $"已启用 · {_baseEnhancementLabel}{(_useCasShaderActive && !_casAppliedLast ? " (内置锐化)" : "")}{hdrTag} [{gpuTag}]"
                : $"未启用{hdrTag} [{gpuTag}]";
        }
    }

    public void SetHorizontalMirror(bool mirrored)
    {
        lock (_mpvLock)
        {
            _isMirrored = mirrored;
            if (!IsInitialized) return;
            SyncVideoFilters();
        }
        _forceMpvRedraw = true;
        SignalRender();
    }

    public void SetVideoRotation(int degrees)
    {
        var norm = ((degrees % 360) + 360) % 360;
        if (norm is not (0 or 90 or 180 or 270)) norm = 0;
        lock (_mpvLock)
        {
            VideoRotation = norm;
            if (!IsInitialized) return;
            LibMpvNative.mpv_set_property_string(_mpv, "video-rotate", norm.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        _forceMpvRedraw = true;
        SignalRender();
    }

    public void SetVideoOutputEnabled(bool enabled)
    {
        lock (_mpvLock)
        {
            IslandAudioOnly = false;
            IsVideoOutputEnabled = enabled;
            if (!IsInitialized) return;
            LibMpvNative.mpv_set_property_string(_mpv, "vid", enabled ? "auto" : "no");
            if (!enabled)
                ReleaseFirstFrameGateLocked();
        }
        if (enabled)
        {
            _forceMpvRedraw = true;
            SignalRender();
        }
    }

    public bool CaptureScreenshotToFile(string outputPath, bool includeSubtitles = false)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return false;
        lock (_mpvLock)
        {
            if (!IsInitialized) return false;
            var mode = includeSubtitles ? "subtitles" : "video";
            return LibMpvNative.Command(_mpv, "screenshot-to-file", outputPath, mode) >= 0;
        }
    }

    public void SetLoopFile(bool loop)
    {
        lock (_mpvLock)
        {
            _isLooping = loop;
            if (!IsInitialized) return;
            LibMpvNative.mpv_set_property_string(_mpv, "loop-file", loop ? "inf" : "no");
        }
    }

    internal double? DisplayAspectRatio => _videoWidth > 0 && _videoHeight > 0
        ? (double)_videoWidth / _videoHeight : null;

    internal void SetVideoViewport(double scale, double panX, double panY)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            // mpv 的 video-zoom 为以 2 为底的对数；不缩放弹幕和 XAML 控件。
            double zoom = Math.Log2(scale);
            LibMpvNative.mpv_set_property(_mpv, "video-zoom", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&zoom));
            LibMpvNative.mpv_set_property(_mpv, "video-pan-x", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&panX));
            LibMpvNative.mpv_set_property(_mpv, "video-pan-y", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&panY));
        }
        _forceMpvRedraw = true;
        SignalRender();
    }

    public void SetVideoAspectMode(string mode)
    {
        lock (_mpvLock)
        {
            _aspectMode = mode;
            if (!IsInitialized) return;
            switch (mode)
            {
                case "fill":
                    LibMpvNative.mpv_set_property_string(_mpv, "video-aspect-override", "-1");
                    LibMpvNative.mpv_set_property_string(_mpv, "panscan", "1.0");
                    break;
                case "16:9":
                    LibMpvNative.mpv_set_property_string(_mpv, "panscan", "0");
                    LibMpvNative.mpv_set_property_string(_mpv, "video-aspect-override", "16:9");
                    break;
                case "4:3":
                    LibMpvNative.mpv_set_property_string(_mpv, "panscan", "0");
                    LibMpvNative.mpv_set_property_string(_mpv, "video-aspect-override", "4:3");
                    break;
                default:
                    _aspectMode = "auto";
                    LibMpvNative.mpv_set_property_string(_mpv, "panscan", "0");
                    LibMpvNative.mpv_set_property_string(_mpv, "video-aspect-override", "-1");
                    break;
            }
        }
        _forceMpvRedraw = true;
        SignalRender();
    }

    public void FrameStep(bool forward)
    {
        lock (_mpvLock)
        {
            if (!IsInitialized) return;
            LibMpvNative.CommandAsync(_mpv, forward ? "frame-step" : "frame-back-step");
        }
    }

    public BufferingSnapshot GetBufferingSnapshot()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized)
                return new BufferingSnapshot(false, false, 0, 0, 0);
            long pct = 0;
            long speed = 0;
            double cacheSec = 0;
            LibMpvNative.mpv_get_property(_mpv, "cache-buffering-state", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&pct));
            LibMpvNative.mpv_get_property(_mpv, "cache-speed", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&speed));
            LibMpvNative.mpv_get_property(_mpv, "demuxer-cache-duration", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&cacheSec));
            if (!double.IsFinite(cacheSec) || cacheSec < 0) cacheSec = 0;
            return new BufferingSnapshot(
                _isBuffering,
                _isSeeking,
                (int)Math.Clamp(pct, 0, 100),
                Math.Max(0, speed),
                cacheSec);
        }
    }

    public DetailedPlaybackStats GetDetailedStats()
    {
        lock (_mpvLock)
        {
            if (!IsInitialized)
            {
                return new DetailedPlaybackStats(_engineVersion, _gpuAdapterName, "", "uninitialized", 0, 0, 0, "", "", "", "未初始化", _colorSummary, _enhancementSummary, "", "", "", _audioOutputSummary, 0, 0, 0);
            }
            double fps = 0, cacheSec = 0;
            long dropped = 0;
            LibMpvNative.mpv_get_property(_mpv, "estimated-vf-fps", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&fps));
            LibMpvNative.mpv_get_property(_mpv, "demuxer-cache-duration", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&cacheSec));
            LibMpvNative.mpv_get_property(_mpv, "frame-drop-count", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&dropped));
            var hwdec = LibMpvNative.GetPropertyString(_mpv, "hwdec-current");
            var vcodec = LibMpvNative.GetPropertyString(_mpv, "video-codec");
            var pixfmt = LibMpvNative.GetPropertyString(_mpv, "video-out-params/hw-pixelformat");
            if (string.IsNullOrEmpty(pixfmt)) pixfmt = LibMpvNative.GetPropertyString(_mpv, "video-out-params/pixelformat");
            if (string.IsNullOrEmpty(pixfmt)) pixfmt = LibMpvNative.GetPropertyString(_mpv, "video-params/pixelformat");
            var prim = LibMpvNative.GetPropertyString(_mpv, "video-out-params/primaries");
            if (string.IsNullOrEmpty(prim)) prim = LibMpvNative.GetPropertyString(_mpv, "video-params/primaries");
            var trc = LibMpvNative.GetPropertyString(_mpv, "video-out-params/gamma");
            if (string.IsNullOrEmpty(trc)) trc = LibMpvNative.GetPropertyString(_mpv, "video-params/gamma");
            long outW = 0, outH = 0;
            LibMpvNative.mpv_get_property(_mpv, "video-out-params/w", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&outW));
            LibMpvNative.mpv_get_property(_mpv, "video-out-params/h", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&outH));
            var dispW = outW > 0 ? (int)outW : _videoWidth;
            var dispH = outH > 0 ? (int)outH : _videoHeight;
            var acodec = LibMpvNative.GetPropertyString(_mpv, "audio-codec-name");
            var ach = LibMpvNative.GetPropertyString(_mpv, "audio-params/channels");
            var arate = LibMpvNative.GetPropertyString(_mpv, "audio-params/samplerate");
            var surfaceDesc = _isHdrSurface ? "16-bit Float scRGB (HDR 原生)" : "8-bit BGRA (SDR)";
            var activeVf = LibMpvNative.GetPropertyString(_mpv, "vf");
            var enhSummary = _enhancementSummary;
            if (!string.IsNullOrEmpty(_vppDriverConfirm) && !enhSummary.Contains(_vppDriverConfirm, StringComparison.Ordinal))
                enhSummary = $"{enhSummary} · {_vppDriverConfirm}";
            if (_nvidiaHdrDriverConfirmed && !enhSummary.Contains("RTX Video HDR 已激活", StringComparison.Ordinal))
                enhSummary = $"{enhSummary} · RTX Video HDR 已激活";
            if (!string.IsNullOrWhiteSpace(activeVf) && !enhSummary.Contains(activeVf, StringComparison.Ordinal))
                enhSummary = $"{enhSummary} · vf={activeVf}";
            if (_sourceVideoWidth > 0 && _sourceVideoHeight > 0 && (_sourceVideoWidth != dispW || _sourceVideoHeight != dispH))
                enhSummary = $"{enhSummary} ({_sourceVideoWidth}×{_sourceVideoHeight}→{dispW}×{dispH})";
            return new DetailedPlaybackStats(
                _engineVersion,
                string.IsNullOrEmpty(_gpuAdapterName) ? "D3D11 GPU" : _gpuAdapterName,
                vcodec,
                string.IsNullOrEmpty(hwdec) ? "software" : hwdec,
                dispW,
                dispH,
                double.IsFinite(fps) ? fps : 0,
                pixfmt,
                prim,
                trc,
                surfaceDesc,
                _colorSummary,
                enhSummary,
                acodec,
                ach,
                arate,
                _audioOutputSummary,
                Interlocked.Read(ref _renderedFrames),
                dropped,
                double.IsFinite(cacheSec) ? cacheSec : 0);
        }
    }

    public void AddSubtitleTrack(string pathOrUri)
    {
        lock (_mpvLock) AddSubtitleTrackLocked(pathOrUri);
    }

    private void AddSubtitleTrackLocked(string pathOrUri)
    {
        if (!IsInitialized || string.IsNullOrWhiteSpace(pathOrUri)) return;
        LibMpvNative.Command(_mpv, "sub-add", pathOrUri, "select");
    }

    /// <summary>
    /// 供自动化验收与诊断回读当前已呈现的 DXGI backbuffer，实证视频帧与 Win2D 弹幕像素均真实合成可见。
    /// </summary>
    public Task<BackBufferProbeResult> ProbeRenderedBackBufferAsync(string? saveBmpPath = null, int timeoutMs = 2500)
    {
        var req = new ProbeRequest(saveBmpPath);
        _probeRequest = req;
        SignalRender();

        var cts = new CancellationTokenSource(timeoutMs);
        var reg = cts.Token.Register(() => req.Tcs.TrySetResult(new BackBufferProbeResult(0, 0, 0, 0, null)));
        req.Tcs.Task.ContinueWith(_ =>
        {
            reg.Dispose();
            cts.Dispose();
        }, TaskScheduler.Default);
        return req.Tcs.Task;
    }

    /// <summary>
    /// 强制 mpv 立刻重绘当前视频帧到纯视频离屏纹理 _videoCacheTex 并回读 BGRA 像素（不含 Win2D 弹幕层），
    /// 供 --poc-smoke 对同一静止帧做「画质增强 关 vs 开」精确像素差对比验证！
    /// </summary>
    public Task<(int Width, int Height, byte[]? Bgra)> ProbePureVideoFrameAsync(int timeoutMs = 2500)
    {
        var req = new VideoFrameProbeRequest();
        _videoFrameProbeRequest = req;
        _forceMpvRedraw = true;
        SignalRender();

        var cts = new CancellationTokenSource(timeoutMs);
        var reg = cts.Token.Register(() => req.Tcs.TrySetResult((0, 0, null)));
        req.Tcs.Task.ContinueWith(_ =>
        {
            reg.Dispose();
            cts.Dispose();
        }, TaskScheduler.Default);
        return req.Tcs.Task;
    }

    public PlaybackStats GetStats()
    {
        if (!IsInitialized)
        {
            return new PlaybackStats(PlaybackEngineKind.LibMpv, _engineVersion, "d3d11", "uninitialized", 0, 0, 0, "", "", 0);
        }

        double fps = 0;
        LibMpvNative.mpv_get_property(_mpv, "estimated-vf-fps", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&fps));
        var hwdec = LibMpvNative.GetPropertyString(_mpv, "hwdec-current");
        var vcodec = LibMpvNative.GetPropertyString(_mpv, "video-codec");
        var acodec = LibMpvNative.GetPropertyString(_mpv, "audio-codec-name");
        return new PlaybackStats(
            PlaybackEngineKind.LibMpv,
            _engineVersion,
            "libmpv D3D11 + Win2D Single-SwapChain",
            string.IsNullOrEmpty(hwdec) ? "software" : hwdec,
            _videoWidth,
            _videoHeight,
            fps,
            vcodec,
            acodec,
            Interlocked.Read(ref _renderedFrames));
    }

    private void SignalRender()
    {
        if (_disposed) return;
        lock (_signalLock)
        {
            if (_signalDisposed) return;
            try { _renderSignal.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void OnMpvRenderUpdate(IntPtr _)
    {
        try { SignalRender(); } catch { }
    }

    private void ReleaseOffscreenTexturesLocked(bool resizeOnly = false)
    {
        lock (_mirrorGate) _mirrorSource = IntPtr.Zero;
        _danmaku.ReleaseCachedSurface(resizeOnly);
        try { _compositeTex?.Dispose(); } catch { }
        _compositeTex = null;
        _overlayRetryAfter = 0;
        try { _videoCacheTex?.Dispose(); } catch { }
        _videoCacheTex = null;
        _hasVideoFrame = false;
    }

    private void RecreateVideoCacheTextureLocked(int width, int height)
    {
        if (_videoCacheTex != null || _compositeTex != null) ReleaseOffscreenTexturesLocked();
        if (_device == null) return;

        var texDesc = new Texture2DDescription
        {
            Width = (uint)Math.Max(64, width),
            Height = (uint)Math.Max(64, height),
            MipLevels = 1,
            ArraySize = 1,
            Format = _surfaceFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        _videoCacheTex = _device.CreateTexture2D(texDesc);
        // 独立合成层仅在首条可见弹幕或字幕到达时分配。
        _hasVideoFrame = false;
    }

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint nCount, IntPtr* lpHandles, bool bWaitAll, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevModeW
    {
        [FieldOffset(68)] public ushort dmSize;
        [FieldOffset(184)] public uint dmDisplayFrequency;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoExW
    {
        public uint cbSize;
        public int rcMonitorLeft, rcMonitorTop, rcMonitorRight, rcMonitorBottom;
        public int rcWorkLeft, rcWorkTop, rcWorkRight, rcWorkBottom;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoExW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DevModeW lpDevMode);

    private static int QueryTargetDanmakuHz(IntPtr hwnd = default)
    {
        try
        {
            string? deviceName = null;
            if (hwnd != IntPtr.Zero)
            {
                var hmon = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
                if (hmon != IntPtr.Zero)
                {
                    var mi = new MonitorInfoExW { cbSize = (uint)Marshal.SizeOf<MonitorInfoExW>() };
                    if (GetMonitorInfoW(hmon, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                        deviceName = mi.szDevice;
                }
            }
            var dm = new DevModeW { dmSize = 220 };
            if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 50)
                return Math.Clamp((int)dm.dmDisplayFrequency, 60, 144);
            if (deviceName != null && EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 50)
                return Math.Clamp((int)dm.dmDisplayFrequency, 60, 144);
        }
        catch { }
        return 60;
    }

    private void WaitForNextRenderCycle(IntPtr highResTimer, long nextDeadlineTicks, bool continuousDanmaku)
    {
        if (!continuousDanmaku)
        {
            var idleMs = State is PlaybackState.Paused or PlaybackState.Ended ? 500 :
                State == PlaybackState.Playing ? 40 : 120;
            _renderSignal.WaitOne(idleMs);
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var remTicks = nextDeadlineTicks - now;
        if (remTicks <= 0)
        {
            // 已到截止帧时刻：非阻塞消费可能已置位的 _renderSignal 后立即开画
            _renderSignal.WaitOne(0);
            return;
        }

        if (highResTimer != IntPtr.Zero)
        {
            var rem100Ns = Math.Max(5_000L, (long)(remTicks * (10_000_000.0 / Stopwatch.Frequency)));
            var dueTime = -rem100Ns;
            if (SetWaitableTimer(highResTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                var safeHandle = _renderSignal.SafeWaitHandle;
                var addedRef = false;
                try
                {
                    safeHandle.DangerousAddRef(ref addedRef);
                    var handles = stackalloc IntPtr[2];
                    handles[0] = safeHandle.DangerousGetHandle();
                    handles[1] = highResTimer;
                    WaitForMultipleObjects(2, handles, false, 32);
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                finally
                {
                    if (addedRef) safeHandle.DangerousRelease();
                }
            }
        }

        var fallbackMs = Math.Clamp((int)Math.Ceiling(remTicks * 1000.0 / Stopwatch.Frequency), 1, 16);
        _renderSignal.WaitOne(fallbackMs);
    }

    // Only populated by the isolated frame-pacing audit. Called on the render thread.
    internal readonly record struct FrameTiming(long Start, long End, long Video, double Media, double Draw,
        int Active, bool NewVideo, int Hz, long LockWait, long BeforeGate, long GateWait, long Present);
    internal Action<FrameTiming>? FrameSample;

    private void RenderLoop()
    {
        var renderParams = stackalloc LibMpvNative.MpvRenderParam[2];
        renderParams[1] = new LibMpvNative.MpvRenderParam
        {
            Type = LibMpvNative.MPV_RENDER_PARAM_INVALID,
            Data = IntPtr.Zero
        };

        var targetHz = Math.Clamp(_targetDanmakuHz, 60, 144);
        var frameIntervalTicks = Math.Max(1L, Stopwatch.Frequency / targetHz);
        var highResTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (highResTimer == IntPtr.Zero)
            highResTimer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);

        long nextDeadlineTicks = 0;
        try
        {
            while (!_disposed)
            {
                var latestHz = Math.Clamp(_targetDanmakuHz, 60, 144);
                if (latestHz != targetHz)
                {
                    targetHz = latestHz;
                    frameIntervalTicks = Math.Max(1L, Stopwatch.Frequency / targetHz);
                }
                var continuousDanmaku = !_parked && _danmaku.NeedsContinuousTick();
                if (!continuousDanmaku)
                {
                    nextDeadlineTicks = 0;
                }
                else if (nextDeadlineTicks == 0)
                {
                    nextDeadlineTicks = Stopwatch.GetTimestamp();
                }

                try { WaitForNextRenderCycle(highResTimer, nextDeadlineTicks, continuousDanmaku); }
                catch (ObjectDisposedException) { break; }
                if (_disposed || _renderCtx == IntPtr.Zero || _swapChain == null || _context == null) break;

                var sample = FrameSample;
                var frameStartTs = Stopwatch.GetTimestamp();
                if (continuousDanmaku)
                {
                    var candidate = nextDeadlineTicks + frameIntervalTicks;
                    var maxAhead = frameIntervalTicks + (frameIntervalTicks >> 2);
                    nextDeadlineTicks = (candidate < frameStartTs || candidate - frameStartTs > maxAhead)
                        ? frameStartTs + frameIntervalTicks
                        : candidate;
                }

                lock (_d3dLock)
            {
                if (_disposed || _renderCtx == IntPtr.Zero || _swapChain == null || _context == null) break;

                var lockWait = sample != null ? Stopwatch.GetTimestamp() - frameStartTs : 0;
                var forceDraw = _forceMpvRedraw;
                if (forceDraw) _forceMpvRedraw = false;
                if (_recreateSurfacePending)
                {
                    _recreateSurfacePending = false;
                    var wantHdr = _desiredHdrSurface;
                    if (wantHdr != _isHdrSurface)
                    {
                        try
                        {
                            ReleaseOffscreenTexturesLocked();
                            _context.ClearState();
                            _context.Flush();
                            var oldSc = _swapChain;
                            var oldSc2 = _swapChain2;
                            _swapChain = null;
                            _swapChain2 = null;
                            CreateSwapChainForFormatLocked(_activeWidth, _activeHeight, wantHdr);
                            RecreateVideoCacheTextureLocked(_activeWidth, _activeHeight);
                            // 表面切换完成后，按真实生效的 _isHdrSurface 同步 libmpv target-trc 与 scRGB 着色器（若 16-bit 失败回落 8-bit SDR，自动回落 SDR 管线绝不过曝）
                            lock (_mpvLock)
                            {
                                ApplyColorPipelineForActiveSurfaceLocked(CoreSvc.Settings);
                            }
                            var newPtr = _swapChain?.NativePointer ?? IntPtr.Zero;
                            var panel = _panel;
                            var q = _uiQueue;
                            if (panel != null && newPtr != IntPtr.Zero)
                            {
                                // AddRef 保护 COM 指针生命周期，防止 UI 回调执行前并发销毁引发悬空指针 UAF
                                Marshal.AddRef(newPtr);
                                void ReleaseHandoff()
                                {
                                    try { Marshal.Release(newPtr); } catch { }
                                    try { oldSc2?.Dispose(); } catch { }
                                    try { oldSc?.Dispose(); } catch { }
                                }
                                void RebindAndReleaseOld()
                                {
                                    try
                                    {
                                        lock (_d3dLock)
                                        {
                                            if (!_disposed && _swapChain != null && _swapChain.NativePointer == newPtr)
                                                SetPanelSwapChain(panel, newPtr);
                                        }
                                    }
                                    catch { }
                                    finally { ReleaseHandoff(); }
                                }
                                if (q != null && !q.HasThreadAccess)
                                {
                                    // 窗口关闭时队列可能拒绝回调，仍要平衡上面的 AddRef。
                                    if (!q.TryEnqueue(RebindAndReleaseOld)) ReleaseHandoff();
                                }
                                else RebindAndReleaseOld();
                            }
                            else
                            {
                                try { oldSc2?.Dispose(); } catch { }
                                try { oldSc?.Dispose(); } catch { }
                            }
                            forceDraw = true;
                        }
                        catch (Exception ex)
                        {
                            CoreHost.ReportError(ex);
                        }
                    }
                }
                if (_swapChain == null) break;
                if (_resizePending)
                {
                    int reqW, reqH;
                    float reqSx, reqSy;
                    lock (_resizeLock)
                    {
                        _resizePending = false;
                        reqW = _targetWidth;
                        reqH = _targetHeight;
                        reqSx = _scaleX;
                        reqSy = _scaleY;
                    }

                    try
                    {
                        ReleaseOffscreenTexturesLocked(resizeOnly: true);
                        _context.ClearState();
                        _context.Flush();

                        var hr = _swapChain.ResizeBuffers(0, (uint)reqW, (uint)reqH, Format.Unknown, SwapChainFlags.None);
                        if (hr.Failure)
                        {
                            _context.ClearState();
                            _context.Flush();
                            hr = _swapChain.ResizeBuffers(0, (uint)reqW, (uint)reqH, Format.Unknown, SwapChainFlags.None);
                        }
                        hr.CheckError();

                        _activeWidth = reqW;
                        _activeHeight = reqH;
                        _activeScaleX = reqSx;
                        _activeScaleY = reqSy;
                        ApplyScaleTransformLocked(_activeScaleX, _activeScaleY);
                        RecreateVideoCacheTextureLocked(_activeWidth, _activeHeight);
                        forceDraw = true;
                    }
                    catch (Exception ex)
                    {
                        CoreHost.ReportError(ex);
                        // 即使 ResizeBuffers 失败也要依据现有 backbuffer 尺寸重建离屏纹理，绝不允许尺寸失配
                        try
                        {
                            using var fallbackBb = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                            var desc = fallbackBb.Description;
                            _activeWidth = (int)desc.Width;
                            _activeHeight = (int)desc.Height;
                            RecreateVideoCacheTextureLocked(_activeWidth, _activeHeight);
                        }
                        catch { }
                    }
                }

                if (_disposed) break;

                if (_clearVideoCachePending)
                {
                    _clearVideoCachePending = false;
                    lock (_mirrorGate) _mirrorSource = IntPtr.Zero;
                    _hasVideoFrame = false;
                    if (_videoCacheTex != null && _videoCacheTex.NativePointer != IntPtr.Zero)
                    {
                        try
                        {
                            using var clearRtv = _device!.CreateRenderTargetView(_videoCacheTex);
                            _context.ClearRenderTargetView(clearRtv, new Color4(0f, 0f, 0f, 1f));
                            _context.ClearState();
                            _context.Flush();
                        }
                        catch { }
                    }
                }

                var flags = LibMpvNative.mpv_render_context_update(_renderCtx);
                var mpvHasNewFrame = (flags & LibMpvNative.MPV_RENDER_UPDATE_FRAME) != 0;
                var danmakuNeedsTick = _danmaku.NeedsContinuousTick();
                var overlayChanged = _danmaku.ConsumeInvalidation();
                var overlayPotentiallyActive = _danmaku.HasAnyOverlayContent();
                var probePending = _probeRequest != null;
                var frameProbePending = _videoFrameProbeRequest != null;

                if (!mpvHasNewFrame && !forceDraw && !danmakuNeedsTick && !overlayChanged && !probePending && !frameProbePending)
                    continue;

                ID3D11Texture2D? backBuffer = null;
                try
                {
                    long videoTicks = 0;
                    var mpvRendered = false;
                    var mpvSwapCalled = false;
                    if ((mpvHasNewFrame || forceDraw || frameProbePending) && _videoCacheTex != null && _videoCacheTex.NativePointer != IntPtr.Zero)
                    {
                        // 按 mpv/render_d3d11.h 要求：每次切回 mpv 渲染前复位 Direct3D 管线状态
                        _context.ClearState();
                        var fbo = new LibMpvNative.MpvD3D11Fbo { Texture = _videoCacheTex.NativePointer };
                        renderParams[0] = new LibMpvNative.MpvRenderParam
                        {
                            Type = LibMpvNative.MPV_RENDER_PARAM_D3D11_FBO,
                            Data = (IntPtr)(&fbo)
                        };

                        var renderBegin = Stopwatch.GetTimestamp();
                        var rc = LibMpvNative.mpv_render_context_render(_renderCtx, renderParams);
                        videoTicks = Stopwatch.GetTimestamp() - renderBegin;
                        if (rc >= 0)
                        {
                            mpvSwapCalled = true;
                            // 仅当新流已完成加载且真实解码出视频帧（或已有有效画面尺寸）时才置 _hasVideoFrame，
                            // 避免切线/重开瞬间的旧流残帧或黑帧提前触发首帧回调并放行音频门控。
                            var hasDecodedVideo = _fileLoaded && (mpvHasNewFrame || (_videoWidth > 0 && _videoHeight > 0));
                            if (hasDecodedVideo)
                            {
                                _hasVideoFrame = true;
                                mpvRendered = true;
                            }
                        }
                    }

                    var frameProbe = Interlocked.Exchange(ref _videoFrameProbeRequest, null);
                    if (frameProbe != null)
                    {
                        var raw = _videoCacheTex != null && _hasVideoFrame
                            ? ReadBackRawBgraLocked(_videoCacheTex)
                            : (0, 0, (byte[]?)null);
                        frameProbe.Tcs.TrySetResult(raw);
                    }

                    if (_disposed) break;

                    // Consume mpv updates and keep the last frame, without presenting a hidden swap chain.
                    if (_parked && !probePending)
                    {
                        if (mpvRendered && (_awaitingFirstFramePauseGate || _awaitingFirstFrameMuteGate))
                        {
                            lock (_mpvLock) ReleaseFirstFrameGateLocked();
                        }
                        if (mpvSwapCalled) LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                        continue;
                    }

                    var effScale = MathF.Max(0.25f, _activeScaleX);
                    var dipW = _activeWidth / effScale;
                    var dipH = _activeHeight / MathF.Max(0.25f, _activeScaleY);
                    var showOutline = true;
                    var fontSize = 20f;
                    var subtitle = "";
                    var hasDrawnOverlay = overlayPotentiallyActive
                        && _danmaku.StepFrameSnapshot(dipW, dipH, out showOutline, out fontSize, out subtitle);

                    // 空屏且无新视频帧/强制重绘/探测时直接跳过本次 Present，避免空转耗电
                    if (!mpvRendered && !forceDraw && !hasDrawnOverlay && !overlayChanged && !danmakuNeedsTick && !probePending)
                    {
                        if (mpvSwapCalled)
                            LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                        continue;
                    }

                    backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    var bbDesc = backBuffer.Description;

                    bool sameSize = _activeWidth == bbDesc.Width && _activeHeight == bbDesc.Height;
                    if (sameSize && hasDrawnOverlay && _compositeTex == null && _videoCacheTex != null &&
                        Environment.TickCount64 >= _overlayRetryAfter)
                    {
                        try { _compositeTex = _device!.CreateTexture2D(_videoCacheTex.Description); }
                        catch (Exception ex) when (ex is OutOfMemoryException || ex.HResult == unchecked((int)0x8007000E))
                        {
                            // 显存不足时仍呈现原视频，避免每帧重试大纹理分配。
                            _overlayRetryAfter = Environment.TickCount64 + 1000;
                        }
                    }
                    if (hasDrawnOverlay && sameSize && _compositeTex != null && _compositeTex.NativePointer != IntPtr.Zero)
                    {
                        // 所有 Win2D 弹幕绘制到离屏 _compositeTex（缓存 CanvasRenderTarget，零每帧 COM 抖动，绝不碰 SwapChain backbuffer）
                        if (_hasVideoFrame && _videoCacheTex != null)
                        {
                            _context.CopyResource(_compositeTex, _videoCacheTex);
                        }
                        else
                        {
                            using var rtv = _device!.CreateRenderTargetView(_compositeTex);
                            _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                        }

                        _context.ClearState();
                        var drawDipW = bbDesc.Width / effScale;
                        var drawDipH = bbDesc.Height / MathF.Max(0.25f, _activeScaleY);
                        _danmaku.DrawSnapshotOntoBackBuffer(_compositeTex, drawDipW, drawDipH, 96f * effScale, showOutline, fontSize, subtitle);
                        _context.ClearState();
                        _context.CopyResource(backBuffer, _compositeTex);
                    }
                    else if (sameSize && _hasVideoFrame && _videoCacheTex != null)
                    {
                        _context.CopyResource(backBuffer, _videoCacheTex);
                    }
                    else
                    {
                        using var rtv = _device!.CreateRenderTargetView(backBuffer);
                        _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                    }

                    var probe = Interlocked.Exchange(ref _probeRequest, null);
                    if (probe != null)
                    {
                        var probeRes = ReadBackAndAnalyzeLocked(backBuffer, probe.SaveBmpPath);
                        probe.Tcs.TrySetResult(probeRes);
                    }

                    // Present 前立即释放 backBuffer 引用，防止在任何驱动路径下持有过期翻转缓冲句柄
                    backBuffer.Dispose();
                    backBuffer = null;

                    // SyncInterval=1 与 DWM VBlank 垂直同步呈现，消除开启超分/VSR 切线爆发期异步翻转导致的画面撕裂
                    if (_disposed) break;
                    long gateStart = sample != null ? Stopwatch.GetTimestamp() : 0;
                    if (!Monitor.TryEnter(PresentationGate, 4))
                    {
                        if (mpvSwapCalled) LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                        _forceMpvRedraw = true;
                        SignalRender();
                        continue;
                    }
                    long presentStart = sample != null ? Stopwatch.GetTimestamp() : 0;
                    int presentCode;
                    try
                    {
                        if (_disposed) break;
                        if (_parked && !probePending)
                        {
                            if (mpvSwapCalled) LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                            continue;
                        }
                        presentCode = _swapChain.Present(1, PresentFlags.None).Code;
                    }
                    finally { Monitor.Exit(PresentationGate); }
                    if (presentCode == unchecked((int)0x887A0005) || presentCode == unchecked((int)0x887A0007))
                    {
                        // DXGI_ERROR_DEVICE_REMOVED / DXGI_ERROR_DEVICE_RESET: 标记设备已丢失，使 IsInitialized=false 以便点击“重试”自动重建 D3D11 与 libmpv
                        _deviceLost = true;
                        UpdateState(PlaybackState.Error);
                        PostEvent(() => ErrorOccurred?.Invoke("显卡渲染设备已重置，点击「重试」将自动重建播放器"));
                        break;
                    }
                    if (presentCode == 0 && _hasVideoFrame && _mirrorSource == IntPtr.Zero)
                    {
                        lock (_mirrorGate) _mirrorSource = _swapChain.NativePointer;
                    }
                    Interlocked.Increment(ref _presentedFrames);
                    if (sample != null)
                    {
                        long end = Stopwatch.GetTimestamp();
                        sample(new(frameStartTs, end, videoTicks, _danmaku.LastStepTime, _danmaku.LastDrawMs,
                            _danmaku.ActiveCount, mpvRendered, targetHz, lockWait, gateStart - frameStartTs - lockWait,
                            presentStart - gateStart, end - presentStart));
                    }
                    if (mpvSwapCalled)
                        LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                    if (mpvRendered)
                    {
                        Interlocked.Increment(ref _renderedFrames);
                        if (_awaitingFirstFramePauseGate || _awaitingFirstFrameMuteGate)
                        {
                            lock (_mpvLock)
                            {
                                ReleaseFirstFrameGateLocked();
                            }
                        }
                        if (Interlocked.Exchange(ref _firstFrameNotified, 1) == 0)
                        {
                            if (_pendingDeferredEnhancementReapply)
                                ScheduleDeferredEnhancementReapply(Volatile.Read(ref _deferredEnhancementGen), delayMs: 180);
                            PostEvent(() => FirstFramePresented?.Invoke());
                        }
                    }
                }
                catch (Exception ex)
                {
                    CoreHost.ReportError(ex);
                }
                finally
                {
                    if (backBuffer != null)
                    {
                        try { backBuffer.Dispose(); } catch { }
                    }
                }
            }
        }
        }
        finally
        {
            if (highResTimer != IntPtr.Zero)
                CloseHandle(highResTimer);
        }
    }

    private BackBufferProbeResult ReadBackAndAnalyzeLocked(ID3D11Texture2D backBuffer, string? saveBmpPath)
    {
        if (_device == null || _context == null)
            return new BackBufferProbeResult(0, 0, 0, 0, null);

        var desc = backBuffer.Description;
        var w = (int)desc.Width;
        var h = (int)desc.Height;

        var stagingDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        using var staging = _device.CreateTexture2D(stagingDesc);
        _context.CopyResource(staging, backBuffer);

        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        var nonBlack = 0;
        var accentPink = 0;
        string? savedPath = null;
        try
        {
            var basePtr = (byte*)mapped.DataPointer;
            var stride = (int)mapped.RowPitch;
            var isPq10 = desc.Format == Format.R10G10B10A2_UNorm;
            var isHalfFloat = desc.Format == Format.R16G16B16A16_Float;
            byte[]? convertedBgra = (isPq10 || isHalfFloat) ? new byte[w * h * 4] : null;

            for (var y = 0; y < h; y++)
            {
                var row = basePtr + y * stride;
                for (var x = 0; x < w; x++)
                {
                    byte b, g, r;
                    if (isPq10)
                    {
                        var packed = *(uint*)(row + x * 4);
                        PqBt2020ToSrgbBytes(packed, out r, out g, out b);
                        var dst = (y * w + x) * 4;
                        convertedBgra![dst + 0] = b;
                        convertedBgra[dst + 1] = g;
                        convertedBgra[dst + 2] = r;
                        convertedBgra[dst + 3] = 255;
                    }
                    else if (isHalfFloat)
                    {
                        var px = (ushort*)(row + x * 8);
                        r = LinearScRgbHalfToSrgbByte(px[0]);
                        g = LinearScRgbHalfToSrgbByte(px[1]);
                        b = LinearScRgbHalfToSrgbByte(px[2]);
                        var dst = (y * w + x) * 4;
                        convertedBgra![dst + 0] = b;
                        convertedBgra[dst + 1] = g;
                        convertedBgra[dst + 2] = r;
                        convertedBgra[dst + 3] = 255;
                    }
                    else
                    {
                        b = row[x * 4 + 0];
                        g = row[x * 4 + 1];
                        r = row[x * 4 + 2];
                    }
                    if (r > 12 || g > 12 || b > 12) nonBlack++;
                    // B 站粉 #FB7299 (251, 114, 153) 与其抗锯齿边缘像素特征
                    if (r >= 195 && g <= 155 && b >= 110 && (r - g) >= 75) accentPink++;
                }
            }

            if (!string.IsNullOrWhiteSpace(saveBmpPath))
            {
                if (convertedBgra != null)
                {
                    fixed (byte* convPtr = convertedBgra)
                        SaveBgraToBmp(convPtr, w, h, w * 4, saveBmpPath);
                }
                else
                {
                    SaveBgraToBmp(basePtr, w, h, stride, saveBmpPath);
                }
                savedPath = saveBmpPath;
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }

        return new BackBufferProbeResult(w, h, nonBlack, accentPink, savedPath);
    }

    private (int Width, int Height, byte[]? Bgra) ReadBackRawBgraLocked(ID3D11Texture2D tex)
    {
        if (_device == null || _context == null) return (0, 0, null);
        var desc = tex.Description;
        var w = (int)desc.Width;
        var h = (int)desc.Height;
        if (w <= 0 || h <= 0) return (0, 0, null);

        var stagingDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        using var staging = _device.CreateTexture2D(stagingDesc);
        _context.CopyResource(staging, tex);
        var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var output = new byte[w * h * 4];
            var basePtr = (byte*)mapped.DataPointer;
            var stride = (int)mapped.RowPitch;
            if (desc.Format == Format.R10G10B10A2_UNorm)
            {
                for (var y = 0; y < h; y++)
                {
                    var row = basePtr + y * stride;
                    var dstRow = y * w * 4;
                    for (var x = 0; x < w; x++)
                    {
                        PqBt2020ToSrgbBytes(*(uint*)(row + x * 4), out var r, out var g, out var b);
                        output[dstRow + x * 4 + 0] = b;
                        output[dstRow + x * 4 + 1] = g;
                        output[dstRow + x * 4 + 2] = r;
                        output[dstRow + x * 4 + 3] = 255;
                    }
                }
            }
            else if (desc.Format == Format.R16G16B16A16_Float)
            {
                for (var y = 0; y < h; y++)
                {
                    var row = basePtr + y * stride;
                    var dstRow = y * w * 4;
                    for (var x = 0; x < w; x++)
                    {
                        var px = (ushort*)(row + x * 8);
                        output[dstRow + x * 4 + 0] = LinearScRgbHalfToSrgbByte(px[2]);
                        output[dstRow + x * 4 + 1] = LinearScRgbHalfToSrgbByte(px[1]);
                        output[dstRow + x * 4 + 2] = LinearScRgbHalfToSrgbByte(px[0]);
                        output[dstRow + x * 4 + 3] = 255;
                    }
                }
            }
            else
            {
                var rowBytes = w * 4;
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy((IntPtr)(basePtr + y * stride), output, y * rowBytes, rowBytes);
                }
            }
            return (w, h, output);
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    private static readonly float[] Pq10ToLinearRefLut = BuildPq10ToLinearRefLut();

    private static float[] BuildPq10ToLinearRefLut()
    {
        // ST.2084 PQ EOTF -> 归一化到 203 nits SDR 参考白（1.0 = 203 nits）
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;
        var lut = new float[1024];
        for (var i = 0; i < 1024; i++)
        {
            var e = i / 1023.0;
            var ep = Math.Pow(e, 1.0 / m2);
            var num = Math.Max(ep - c1, 0.0);
            var den = Math.Max(c2 - c3 * ep, 1e-9);
            var nits = 10000.0 * Math.Pow(num / den, 1.0 / m1);
            lut[i] = (float)(nits / 203.0);
        }
        return lut;
    }

    private static void PqBt2020ToSrgbBytes(uint packed, out byte rOut, out byte gOut, out byte bOut)
    {
        var r2020 = Pq10ToLinearRefLut[packed & 0x3FFu];
        var g2020 = Pq10ToLinearRefLut[(packed >> 10) & 0x3FFu];
        var b2020 = Pq10ToLinearRefLut[(packed >> 20) & 0x3FFu];
        // BT.2020 linear -> Rec.709 linear
        var r709 = 1.6604910f * r2020 - 0.5876411f * g2020 - 0.0728499f * b2020;
        var g709 = -0.1245505f * r2020 + 1.1328999f * g2020 - 0.0083494f * b2020;
        var b709 = -0.0181508f * r2020 - 0.1005789f * g2020 + 1.1187297f * b2020;
        rOut = LinearFloatToSrgbByte(r709);
        gOut = LinearFloatToSrgbByte(g709);
        bOut = LinearFloatToSrgbByte(b709);
    }

    private static byte LinearFloatToSrgbByte(float v)
    {
        if (!float.IsFinite(v) || v <= 0f) return 0;
        if (v >= 1f) return 255;
        var srgb = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }

    private static byte LinearScRgbHalfToSrgbByte(ushort halfBits) =>
        // Windows scRGB 中 1.0 = 80 nits，2.5375 = 203 nits SDR 参考白
        LinearFloatToSrgbByte((float)BitConverter.UInt16BitsToHalf(halfBits) / 2.5375f);

    private static void SaveBgraToBmp(byte* bgraPtr, int width, int height, int srcStride, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var dstRowBytes = ((width * 3 + 3) / 4) * 4;
        var imgSize = dstRowBytes * height;
        var fileSize = 54 + imgSize;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var bw = new BinaryWriter(fs);

        // BITMAPFILEHEADER (14 bytes)
        bw.Write((byte)'B');
        bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write((short)0);
        bw.Write((short)0);
        bw.Write(54);

        // BITMAPINFOHEADER (40 bytes)
        bw.Write(40);
        bw.Write(width);
        bw.Write(-height); // top-down
        bw.Write((short)1);
        bw.Write((short)24);
        bw.Write(0);
        bw.Write(imgSize);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);

        var rowBuf = new byte[dstRowBytes];
        for (var y = 0; y < height; y++)
        {
            var src = bgraPtr + y * srcStride;
            for (var x = 0; x < width; x++)
            {
                rowBuf[x * 3 + 0] = src[x * 4 + 0];
                rowBuf[x * 3 + 1] = src[x * 4 + 1];
                rowBuf[x * 3 + 2] = src[x * 4 + 2];
            }
            bw.Write(rowBuf);
        }
    }

    private void EventLoop()
    {
        try
        {
            while (!_disposed && _mpv != IntPtr.Zero)
            {
                var evPtr = LibMpvNative.mpv_wait_event(_mpv, (_awaitingFirstFramePauseGate || _awaitingFirstFrameMuteGate) ? 0.12 : 0.25);
                ReleaseFirstFrameGateIfExpired();
                if (evPtr == IntPtr.Zero) continue;
                var ev = *(LibMpvNative.MpvEvent*)evPtr;
                if (ev.EventId == LibMpvNative.MPV_EVENT_NONE) continue;
                if (ev.EventId == LibMpvNative.MPV_EVENT_SHUTDOWN) break;

                switch (ev.EventId)
                {
                    case LibMpvNative.MPV_EVENT_START_FILE:
                        _startedEntry = ev.Data == IntPtr.Zero ? 0 : *(long*)ev.Data;
                        break;
                    case LibMpvNative.MPV_EVENT_FILE_LOADED:
                        lock (_mpvLock)
                        {
                            if (_disposed || _mpv == IntPtr.Zero) return;
                            var startSec = _openSeek.Take(_startedEntry);
                            if (startSec > 0.5)
                                LibMpvNative.Command(_mpv, "seek", startSec.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "absolute");
                            _isOpening = false;
                            _fileLoaded = true;
                        }
                        _eofReached = false;
                        Interlocked.Exchange(ref _eofNotified, 0);
                        EnsureExternalAudioAttached();
                        QueryAndEmitDisplayVideoSize();
                        if (_awaitingFirstFramePauseGate || _awaitingFirstFrameMuteGate)
                        {
                            lock (_mpvLock)
                            {
                                var vidProp = LibMpvNative.GetPropertyString(_mpv, "vid");
                                if (!IsVideoOutputEnabled || string.Equals(vidProp, "no", StringComparison.OrdinalIgnoreCase))
                                {
                                    ReleaseFirstFrameGateLocked();
                                }
                                else
                                {
                                    // 流加载完毕后重设兜底超时（点播 1.8s / 直播 1.2s），避免慢网络起播吃掉解码窗口
                                    var graceMs = _awaitingFirstFramePauseGate ? 1800 : 1200;
                                    Interlocked.Exchange(ref _firstFrameGateDeadlineTick, Environment.TickCount64 + graceMs);
                                }
                            }
                        }
                        RecomputeState();
                        _forceMpvRedraw = true;
                        SignalRender();
                        break;

                    case LibMpvNative.MPV_EVENT_PLAYBACK_RESTART:
                        _eofReached = false;
                        Interlocked.Exchange(ref _eofNotified, 0);
                        RecomputeState();
                        SignalRender();
                        break;

                    case LibMpvNative.MPV_EVENT_END_FILE:
                        if (ev.Data != IntPtr.Zero)
                        {
                            var end = *(LibMpvNative.MpvEventEndFile*)ev.Data;
                            if (end.Reason == LibMpvNative.MPV_END_FILE_REASON_EOF)
                            {
                                // 切片瞬间若上一视频残留的 EOF 晚于 OpenAsync(_fileLoaded=false) 到达，忽略以免误触发自动连播
                                if (_fileLoaded)
                                {
                                    _isOpening = false;
                                    _isBuffering = false;
                                    _isSeeking = false;
                                    _eofReached = true;
                                    UpdateState(PlaybackState.Ended);
                                    if (Interlocked.Exchange(ref _eofNotified, 1) == 0)
                                        PostEvent(() => EndReached?.Invoke());
                                }
                            }
                            else if (end.Reason == LibMpvNative.MPV_END_FILE_REASON_ERROR)
                            {
                                _isOpening = false;
                                _isBuffering = false;
                                _isSeeking = false;
                                _fileLoaded = false;
                                _eofReached = false;
                                Interlocked.Exchange(ref _eofNotified, 0);
                                var msg = LibMpvNative.ErrorString(end.Error);
                                UpdateState(PlaybackState.Error);
                                PostEvent(() => ErrorOccurred?.Invoke($"播放错误: {msg}"));
                            }
                        }
                        break;

                    case LibMpvNative.MPV_EVENT_PROPERTY_CHANGE:
                        if (ev.Data != IntPtr.Zero)
                            HandlePropertyChange(ev.ReplyUserdata, *(LibMpvNative.MpvEventProperty*)ev.Data);
                        break;

                    case LibMpvNative.MPV_EVENT_LOG_MESSAGE:
                        if (ev.Data != IntPtr.Zero)
                            HandleLogMessage(*(LibMpvNative.MpvEventLogMessage*)ev.Data);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) CoreHost.ReportError(ex);
        }
    }

    private void HandleLogMessage(LibMpvNative.MpvEventLogMessage msg)
    {
        if (_disposed || msg.Prefix == IntPtr.Zero || msg.Text == IntPtr.Zero) return;
        var prefix = LibMpvNative.ReadUtf8(msg.Prefix);
        if (!string.Equals(prefix, "d3d11vpp", StringComparison.OrdinalIgnoreCase)) return;

        var text = LibMpvNative.ReadUtf8(msg.Text).Trim();
        if (string.IsNullOrEmpty(text)) return;

        var updated = false;
        if (text.Contains("NVIDIA RTX Super Resolution enabled", StringComparison.OrdinalIgnoreCase))
        {
            _vppDriverConfirm = "驱动已激活 NVIDIA RTX VSR";
            updated = true;
        }
        else if (text.Contains("Intel Video Super Resolution enabled", StringComparison.OrdinalIgnoreCase))
        {
            _vppDriverConfirm = "驱动已激活 Intel VSR";
            updated = true;
        }
        else if (text.Contains("NVIDIA RTX Video HDR enabled", StringComparison.OrdinalIgnoreCase))
        {
            _nvidiaHdrDriverConfirmed = true;
            updated = true;
        }
        else if (text.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Cannot", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(_vppDriverConfirm))
            {
                _vppDriverConfirm = $"驱动提示：{text}";
                updated = true;
            }
        }

        if (updated) RefreshEnhancementSummary();
    }

    private void HandlePropertyChange(ulong id, LibMpvNative.MpvEventProperty prop)
    {
        if (_disposed || prop.Data == IntPtr.Zero || prop.Format == LibMpvNative.MPV_FORMAT_NONE) return;

        switch (id)
        {
            case PropTimePos when prop.Format == LibMpvNative.MPV_FORMAT_DOUBLE:
                var posSec = *(double*)prop.Data;
                if (double.IsFinite(posSec) && posSec >= 0 && posSec < 86400 * 30)
                {
                    var ts = TimeSpan.FromSeconds(posSec);
                    Interlocked.Exchange(ref _positionTicks, ts.Ticks);
                    _danmaku.SyncClock(posSec, PlaybackRate, State == PlaybackState.Playing);
                    // 隐藏进度条没有逐帧订阅者。岛进度与音乐检测仍有更新，暂停、定位和时钟不降频。
                    if ((_parked || HiddenTimeline) && State == PlaybackState.Playing && !_isSeeking)
                    {
                        var now = Environment.TickCount64;
                        if (now - _lastQuietPositionTick < 100) break;
                        _lastQuietPositionTick = now;
                    }
                    // 媒体时钟逐次校准，UI 忙碌时只交付最新位置。
                    if (PositionChanged != null && _uiQueue is { } queue &&
                        Interlocked.Exchange(ref _positionQueued, 1) == 0 &&
                        !queue.TryEnqueue(_deliverPosition ??= DeliverPosition))
                        Interlocked.Exchange(ref _positionQueued, 0);
                }
                break;

            case PropDuration when prop.Format == LibMpvNative.MPV_FORMAT_DOUBLE:
                var durSec = *(double*)prop.Data;
                if (double.IsFinite(durSec) && durSec > 0 && durSec < 86400 * 30)
                {
                    var ts = TimeSpan.FromSeconds(durSec);
                    Duration = ts;
                    PostEvent(() => DurationChanged?.Invoke(ts));
                }
                break;

            case PropPause when prop.Format == LibMpvNative.MPV_FORMAT_FLAG:
                _isPaused = (*(int*)prop.Data) != 0;
                RecomputeState();
                break;

            case PropCoreIdle when prop.Format == LibMpvNative.MPV_FORMAT_FLAG:
                _isIdle = (*(int*)prop.Data) != 0;
                RecomputeState();
                break;

            case PropPausedForCache when prop.Format == LibMpvNative.MPV_FORMAT_FLAG:
                _isBuffering = (*(int*)prop.Data) != 0;
                RecomputeState();
                break;

            case PropSeeking when prop.Format == LibMpvNative.MPV_FORMAT_FLAG:
                _isSeeking = (*(int*)prop.Data) != 0;
                RecomputeState();
                break;

            case PropEofReached when prop.Format == LibMpvNative.MPV_FORMAT_FLAG:
                var eof = (*(int*)prop.Data) != 0;
                _eofReached = eof;
                if (eof)
                {
                    if (_fileLoaded && !_isLooping && Interlocked.Exchange(ref _eofNotified, 1) == 0)
                    {
                        UpdateState(PlaybackState.Ended);
                        PostEvent(() => EndReached?.Invoke());
                    }
                }
                else
                {
                    Interlocked.Exchange(ref _eofNotified, 0);
                    RecomputeState();
                }
                break;

            case PropVideoW:
            case PropVideoH:
            case PropVideoRotate:
                QueryAndEmitDisplayVideoSize();
                break;
        }
    }

    /// <summary>
    /// 原子读取展示宽/高（video-params/dw,dh，回退 w,h）并按 video-params/rotate 90°/270° 校正方向，
    /// 杜绝 w 与 h 分步抵达时抛出 (新宽, 旧高) 半更新尺寸，及旋转竖屏视频被误判为横屏。
    /// </summary>
    private void QueryAndEmitDisplayVideoSize()
    {
        int w, h;
        int midStreamResetGen = 0;
        lock (_mpvLock)
        {
            if (_mpv == IntPtr.Zero || _disposed) return;

            // 读取滤镜前的原始解码尺寸（video-dec-params），供硬件 VSR 4K 跳过判定，杜绝 d3d11vpp 缩放后循环震荡
            long decW = 0, decH = 0;
            LibMpvNative.mpv_get_property(_mpv, "video-dec-params/w", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&decW));
            LibMpvNative.mpv_get_property(_mpv, "video-dec-params/h", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&decH));
            if (decW > 0 && decH > 0)
            {
                var prevW = _sourceVideoWidth;
                var prevH = _sourceVideoHeight;
                var prevUltra = prevH > 1440 || prevW > 2560;
                _sourceVideoWidth = (int)decW;
                _sourceVideoHeight = (int)decH;
                var nowUltra = _sourceVideoHeight > 1440 || _sourceVideoWidth > 2560;

                if (_isCurrentStreamLive && _fileLoaded && _hasVideoFrame && !_pendingDeferredEnhancementReapply
                    && prevW > 0 && prevH > 0 && (prevW != _sourceVideoWidth || prevH != _sourceVideoHeight)
                    && HasActiveEnhancementPipelineLocked())
                {
                    // 直播流中途源分辨率变化或内部重连变轨：同样走挂起→180ms 重建，避免 d3d11vpp 沿用旧尺寸撕裂
                    SuspendEnhancementPipelineLocked();
                    midStreamResetGen = Interlocked.Increment(ref _deferredEnhancementGen);
                    _pendingDeferredEnhancementReapply = true;
                }
                else if (prevUltra != nowUltra && !string.IsNullOrEmpty(_hwVsrMode) && !_pendingDeferredEnhancementReapply)
                {
                    RebuildHardwareVppFilter();
                }
            }

            long dw = 0, dh = 0, rot = 0;
            LibMpvNative.mpv_get_property(_mpv, "video-params/dw", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&dw));
            LibMpvNative.mpv_get_property(_mpv, "video-params/dh", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&dh));
            if (dw <= 0 || dh <= 0)
            {
                LibMpvNative.mpv_get_property(_mpv, "video-params/w", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&dw));
                LibMpvNative.mpv_get_property(_mpv, "video-params/h", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&dh));
            }
            if (dw <= 0 || dh <= 0) return;

            LibMpvNative.mpv_get_property(_mpv, "video-params/rotate", LibMpvNative.MPV_FORMAT_INT64, (IntPtr)(&rot));
            var normRot = ((rot % 360) + 360) % 360;
            if (normRot == 90 || normRot == 270)
                (dw, dh) = (dh, dw);

            w = (int)dw;
            h = (int)dh;
            if (w == _videoWidth && h == _videoHeight)
            {
                if (midStreamResetGen != 0)
                    ScheduleDeferredEnhancementReapply(midStreamResetGen, delayMs: 180);
                return;
            }
            _videoWidth = w;
            _videoHeight = h;
        }
        if (midStreamResetGen != 0)
            ScheduleDeferredEnhancementReapply(midStreamResetGen, delayMs: 180);
        PostEvent(() => VideoSizeChanged?.Invoke(w, h));
    }

    private void EnsureExternalAudioAttached()
    {
        var pendingAudio = _pendingAudioUri;
        if (string.IsNullOrWhiteSpace(pendingAudio) || _mpv == IntPtr.Zero || _disposed) return;
        if (Interlocked.Exchange(ref _audioFallbackTried, 1) != 0) return;

        var aid = LibMpvNative.GetPropertyString(_mpv, "aid");
        var acodec = LibMpvNative.GetPropertyString(_mpv, "audio-codec-name");
        if (string.IsNullOrEmpty(acodec) || string.Equals(aid, "no", StringComparison.OrdinalIgnoreCase))
        {
            // 异步下发 audio-add，避免网络慢时阻塞 EventLoop 导致关闭期 Join 超时与原生句柄释放竞态
            LibMpvNative.CommandAsync(_mpv, "audio-add", pendingAudio, "select");
            LibMpvNative.CommandAsync(_mpv, "set", "aid", "auto");
        }
    }

    private void RecomputeState()
    {
        var next = PlaybackStateResolver.Compute(
            eofReached: _eofReached,
            fileLoaded: _fileLoaded,
            isLooping: _isLooping,
            awaitingFirstFramePauseGate: _awaitingFirstFramePauseGate,
            userRequestedPause: _userRequestedPause,
            isOpening: _isOpening,
            isPaused: _isPaused,
            isBuffering: _isBuffering,
            isSeeking: _isSeeking,
            isIdle: _isIdle);
        UpdateState(next);
    }

    private void UpdateState(PlaybackState next)
    {
        if (State == next) return;
        State = next;
        _danmaku.SyncClock(Position.TotalSeconds, PlaybackRate, next == PlaybackState.Playing);
        PostEvent(() => StateChanged?.Invoke(next));
    }

    private void DeliverPosition()
    {
        Interlocked.Exchange(ref _positionQueued, 0);
        if (!_disposed) PositionChanged?.Invoke(Position);
    }

    private void PostEvent(Action action)
    {
        if (_disposed) return;
        var q = _uiQueue;
        if (q == null || q.HasThreadAccess)
        {
            if (!_disposed) action();
        }
        else
        {
            q.TryEnqueue(() =>
            {
                if (!_disposed) action();
            });
        }
    }

    private void SetOpt(string name, string value)
    {
        var rc = LibMpvNative.mpv_set_option_string(_mpv, name, value);
        if (rc < 0)
            Debug.WriteLine($"[libmpv] option {name}={value} => {LibMpvNative.ErrorString(rc)}");
    }

    private void ApplyScaleTransformLocked(float scaleX, float scaleY)
    {
        if (_swapChain2 == null) return;
        var matrix = new Matrix3x2(1f / Math.Max(0.25f, scaleX), 0, 0, 1f / Math.Max(0.25f, scaleY), 0, 0);
        _swapChain2.MatrixTransform = matrix;
    }

    /// <summary>
    /// 通过 WinUI 3 ISwapChainPanelNative COM vtable 直接绑定 IDXGISwapChain1（AOT 安全、零反射）。
    /// </summary>
    private static void SetPanelSwapChain(SwapChainPanel panel, IntPtr swapChainPtr)
    {
        var objRef = ((IWinRTObject)panel).NativeObject;
        var iid = SwapChainPanelNativeIid;
        var hrQi = Marshal.QueryInterface(objRef.ThisPtr, in iid, out var nativePanelPtr);
        Marshal.ThrowExceptionForHR(hrQi);
        try
        {
            var vtable = *(IntPtr**)nativePanelPtr;
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            var hr = setSwapChain(nativePanelPtr, swapChainPtr);
            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Marshal.Release(nativePanelPtr);
        }
    }

    /// <summary>
    /// 立即在 UI 线程静默并解绑 SwapChainPanel（<1ms），再于后台线程安全回收 libmpv / D3D11，
    /// 彻底杜绝关闭播放器窗口时阻塞主线程导致「一镜到底」退场动画跳帧。
    /// </summary>
    public void DisposeInBackground()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        if (_mpv != IntPtr.Zero)
        {
            // 非阻塞异步静音/暂停 + wakeup，确保 UI 线程零 IPC 卡顿
            try { LibMpvNative.CommandAsync(_mpv, "set", "pause", "yes"); } catch { }
            try { LibMpvNative.CommandAsync(_mpv, "set", "mute", "yes"); } catch { }
            try { LibMpvNative.mpv_wakeup(_mpv); } catch { }
        }
        if (_panel != null && (_uiQueue == null || _uiQueue.HasThreadAccess))
        {
            var panel = _panel;
            _panel = null;
            try { SetPanelSwapChain(panel, IntPtr.Zero); } catch { }
        }
        lock (_signalLock)
        {
            if (!_signalDisposed)
                try { _renderSignal.Set(); } catch (ObjectDisposedException) { }
        }
        ThreadPool.QueueUserWorkItem(_ => DisposeNativeResources());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        lock (_signalLock)
        {
            if (!_signalDisposed)
                try { _renderSignal.Set(); } catch (ObjectDisposedException) { }
        }
        if (_mpv != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_wakeup(_mpv); } catch { }
        }
        DisposeNativeResources();
    }

    private void DisposeNativeResources()
    {
        // 先解绑原生渲染回调，防止 libmpv 在销毁期间再次触发 OnMpvRenderUpdate
        if (_renderCtx != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero); } catch { }
        }
        if (_mpv != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_wakeup(_mpv); } catch { }
        }
        lock (_signalLock)
        {
            if (!_signalDisposed)
                try { _renderSignal.Set(); } catch (ObjectDisposedException) { }
        }

        var renderExited = _renderThread == null || _renderThread.Join(3000);
        if (!renderExited)
        {
            lock (_signalLock)
            {
                if (!_signalDisposed)
                    try { _renderSignal.Set(); } catch (ObjectDisposedException) { }
            }
            renderExited = _renderThread == null || _renderThread.Join(2000);
        }
        var eventExited = _eventThread == null || _eventThread.Join(3000);
        if (!eventExited && _mpv != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_wakeup(_mpv); } catch { }
            eventExited = _eventThread == null || _eventThread.Join(2000);
        }

        lock (_d3dLock)
        {
            if (renderExited)
            {
                ReleaseOffscreenTexturesLocked();
                _danmaku.Dispose();
                try { _context?.ClearState(); _context?.Flush(); } catch { }
            }
            lock (_mpvLock)
            {
                // 严格守卫：渲染线程未退出前绝不 free _renderCtx，事件线程未退出前绝不 terminate_destroy _mpv，杜绝原生 UAF/AV 崩溃
                if (_renderCtx != IntPtr.Zero)
                {
                    if (renderExited)
                        LibMpvNative.mpv_render_context_free(_renderCtx);
                    _renderCtx = IntPtr.Zero;
                }
                if (_mpv != IntPtr.Zero)
                {
                    if (renderExited && eventExited)
                        LibMpvNative.mpv_terminate_destroy(_mpv);
                    _mpv = IntPtr.Zero;
                }
            }
            if (_panel != null)
            {
                var panel = _panel;
                _panel = null;
                var q = _uiQueue;
                if (q != null && !q.HasThreadAccess)
                {
                    q.TryEnqueue(() =>
                    {
                        try { SetPanelSwapChain(panel, IntPtr.Zero); } catch { }
                    });
                }
                else
                {
                    try { SetPanelSwapChain(panel, IntPtr.Zero); } catch { }
                }
            }
            if (renderExited)
            {
                try { _swapChain2?.Dispose(); } catch { }
                _swapChain2 = null;
                try { _swapChain?.Dispose(); } catch { }
                _swapChain = null;
                try { _context?.Dispose(); } catch { }
                _context = null;
                try { _device?.Dispose(); } catch { }
                _device = null;
            }
        }
        if (renderExited)
        {
            lock (_signalLock)
            {
                if (!_signalDisposed)
                {
                    _signalDisposed = true;
                    _renderSignal.Dispose();
                }
            }
        }
    }
}
