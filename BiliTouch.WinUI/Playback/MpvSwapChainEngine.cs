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
    private readonly object _resizeLock = new();
    private readonly AutoResetEvent _renderSignal = new(false);
    private readonly D3D11DanmakuCompositor _danmaku = new();

    private SwapChainPanel? _panel;
    private DispatcherQueue? _uiQueue;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    private ID3D11Texture2D? _videoCacheTex;
    private ID3D11Texture2D? _compositeTex;
    private IntPtr _mpv;
    private IntPtr _renderCtx;
    private LibMpvNative.MpvRenderUpdateFn? _updateCallbackDelegate;

    private Thread? _renderThread;
    private Thread? _eventThread;
    private volatile bool _disposed;
    private volatile bool _resizePending;
    private volatile bool _forceMpvRedraw;
    private volatile bool _hasVideoFrame;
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
    private bool _isPaused;
    private bool _isBuffering;
    private bool _isIdle = true;
    private string _engineVersion = "";
    private string _gpuAdapterName = "";
    private uint _gpuVendorId;
    private VideoEnhancementPreset _activeEnhancementPreset = VideoEnhancementPreset.None;
    private bool _isEnhancementActive;
    private string _enhancementSummary = "未启用";
    private volatile string? _pendingAudioUri;
    private int _audioFallbackTried;

    public D3D11DanmakuCompositor Danmaku => _danmaku;
    public PlaybackEngineKind Kind => PlaybackEngineKind.LibMpv;
    public PlaybackState State { get; private set; } = PlaybackState.Idle;
    public TimeSpan Position { get; private set; }
    public TimeSpan Duration { get; private set; }
    public int Volume { get; private set; } = 100;
    public bool IsMuted { get; private set; }
    public double PlaybackRate { get; private set; } = 1.0;
    public bool IsInitialized => _mpv != IntPtr.Zero && _renderCtx != IntPtr.Zero && !_disposed;
    public long PresentedFrames => Interlocked.Read(ref _presentedFrames);
    public string GpuAdapterName => _gpuAdapterName;
    public VideoEnhancementPreset ActiveEnhancementPreset => _activeEnhancementPreset;
    public bool IsEnhancementActive => _isEnhancementActive;
    public string EnhancementSummary => _enhancementSummary;

    public event Action<PlaybackState>? StateChanged;
    public event Action<TimeSpan>? PositionChanged;
    public event Action<TimeSpan>? DurationChanged;
    public event Action<int, int>? VideoSizeChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? EndReached;
    public event Action? FirstFramePresented;

    public void AttachPanel(SwapChainPanel panel, DispatcherQueue uiQueue, float monitorDpiScale = 0f)
    {
        if (IsInitialized) return;
        _panel = panel;
        _uiQueue = uiQueue;

        LibMpvNative.EnsureResolverRegistered();

        var dpiX = monitorDpiScale > 0.25f ? monitorDpiScale : (panel.CompositionScaleX > 0 ? panel.CompositionScaleX : 1f);
        var dpiY = monitorDpiScale > 0.25f ? monitorDpiScale : (panel.CompositionScaleY > 0 ? panel.CompositionScaleY : 1f);
        var initW = Math.Max(64, (int)Math.Ceiling(panel.ActualWidth * Math.Max(1f, dpiX)));
        var initH = Math.Max(64, (int)Math.Ceiling(panel.ActualHeight * Math.Max(1f, dpiY)));
        _targetWidth = _activeWidth = initW;
        _targetHeight = _activeHeight = initH;
        _scaleX = _activeScaleX = dpiX;
        _scaleY = _activeScaleY = dpiY;

        // 1. 创建支持视频解码与 Direct2D BGRA 的多线程 D3D11 设备（支持设置页指定解码显卡）
        IDXGIAdapter1? preferredAdapter = null;
        try
        {
            var wantedAdapter = CoreSvc.Settings.DecoderAdapterId;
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

        // 2. 创建 DirectComposition 专用 DXGI SwapChain 并绑定到 WinUI 3 SwapChainPanel
        using (var dxgiDevice = _device.QueryInterface<IDXGIDevice3>())
        using (var adapter = dxgiDevice.GetAdapter())
        using (var factory2 = adapter.GetParent<IDXGIFactory2>())
        {
            var adDesc = adapter.Description;
            _gpuAdapterName = adDesc.Description?.Trim() ?? "";
            _gpuVendorId = adDesc.VendorId;

            var desc = new SwapChainDescription1
            {
                Width = (uint)initW,
                Height = (uint)initH,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None
            };
            _swapChain = factory2.CreateSwapChainForComposition(_device, desc);
            _swapChain2 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain2>();
            ApplyScaleTransformLocked(_scaleX, _scaleY);
        }

        RecreateVideoCacheTextureLocked(initW, initH);
        SetPanelSwapChain(panel, _swapChain.NativePointer);

        // 3. 把 Win2D 弹幕/字幕合成器直接绑定到同一个 D3D11 设备
        _danmaku.AttachDevice(_device, () =>
        {
            if (!_disposed) _renderSignal.Set();
        });
        _danmaku.ApplySettings(CoreSvc.Settings);

        // 4. 初始化 libmpv（vo=libmpv + d3d11va 零拷贝硬件解码，读取设置页硬解与缓冲配置）
        _mpv = LibMpvNative.mpv_create();
        if (_mpv == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create() 返回空句柄");

        SetOpt("vo", "libmpv");
        SetOpt("gpu-api", "d3d11");
        SetOpt("hwdec", CoreSvc.Settings.HardwareAccelerationEnabled ? "d3d11va" : "no");
        SetOpt("hwdec-codecs", "all");
        SetOpt("ao", "wasapi,openal");
        SetOpt("audio-channels", "auto-safe");
        SetOpt("aid", "auto");
        SetOpt("vid", "auto");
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
        SetOpt("tls-verify", "no");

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

        _renderSignal.Set();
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
        _renderSignal.Set();
    }

    public Task OpenAsync(MediaSourceRequest request, CancellationToken ct = default)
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

        SetVolume(request.InitialVolume);
        SetMuted(request.InitialMuted);
        SetRate(request.InitialRate);

        if (request.StartPositionSeconds > 0.5)
        {
            LibMpvNative.mpv_set_property_string(_mpv, "start", request.StartPositionSeconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            LibMpvNative.mpv_set_property_string(_mpv, "start", "none");
        }

        _hasVideoFrame = false;
        _videoWidth = 0;
        _videoHeight = 0;
        Interlocked.Exchange(ref _firstFrameNotified, 0);
        LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
        UpdateState(PlaybackState.Opening);

        var rc = LibMpvNative.Command(_mpv, "loadfile", request.VideoUri, "replace");
        if (rc < 0)
        {
            var err = $"loadfile 失败: {LibMpvNative.ErrorString(rc)}";
            UpdateState(PlaybackState.Error);
            PostEvent(() => ErrorOccurred?.Invoke(err));
        }

        if (request.ExternalSubtitles != null)
        {
            foreach (var sub in request.ExternalSubtitles)
            {
                if (!string.IsNullOrWhiteSpace(sub)) AddSubtitleTrack(sub);
            }
        }

        _renderSignal.Set();
        return Task.CompletedTask;
    }

    public void Play()
    {
        if (!IsInitialized) return;
        LibMpvNative.mpv_set_property_string(_mpv, "pause", "no");
    }

    public void Pause()
    {
        if (!IsInitialized) return;
        LibMpvNative.mpv_set_property_string(_mpv, "pause", "yes");
    }

    public void TogglePlayPause()
    {
        if (!IsInitialized) return;
        LibMpvNative.Command(_mpv, "cycle", "pause");
    }

    public void Stop()
    {
        if (!IsInitialized) return;
        _hasVideoFrame = false;
        _videoWidth = 0;
        _videoHeight = 0;
        LibMpvNative.Command(_mpv, "stop");
        UpdateState(PlaybackState.Idle);
    }

    public void Seek(TimeSpan position)
    {
        if (!IsInitialized) return;
        var sec = Math.Max(0, position.TotalSeconds);
        LibMpvNative.Command(_mpv, "seek", sec.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "absolute");
    }

    public void SeekRelative(double deltaSeconds)
    {
        if (!IsInitialized) return;
        LibMpvNative.Command(_mpv, "seek", deltaSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "relative");
    }

    public void SetVolume(int volumePercent)
    {
        Volume = Math.Clamp(volumePercent, 0, 150);
        if (!IsInitialized) return;
        double v = Volume;
        LibMpvNative.mpv_set_property(_mpv, "volume", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&v));
    }

    public void SetMuted(bool muted)
    {
        IsMuted = muted;
        if (!IsInitialized) return;
        int flag = muted ? 1 : 0;
        LibMpvNative.mpv_set_property(_mpv, "mute", LibMpvNative.MPV_FORMAT_FLAG, (IntPtr)(&flag));
    }

    public void SetRate(double rate)
    {
        PlaybackRate = Math.Clamp(rate, 0.25, 4.0);
        if (!IsInitialized) return;
        double r = PlaybackRate;
        LibMpvNative.mpv_set_property(_mpv, "speed", LibMpvNative.MPV_FORMAT_DOUBLE, (IntPtr)(&r));
    }

    private const string FidelityFxCasGlsl = """
        //!HOOK MAIN
        //!BIND HOOKED
        //!DESC BiliTouch FidelityFX CAS Adaptive Sharpen

        vec4 hook() {
            float sharpness = 0.62;
            vec4 e = HOOKED_texOff(vec2(0.0, 0.0));
            vec3 b = HOOKED_texOff(vec2(0.0, -1.0)).rgb;
            vec3 d = HOOKED_texOff(vec2(-1.0, 0.0)).rgb;
            vec3 f = HOOKED_texOff(vec2(1.0, 0.0)).rgb;
            vec3 h = HOOKED_texOff(vec2(0.0, 1.0)).rgb;

            vec3 mnRGB = min(min(min(d, e.rgb), min(f, b)), h);
            vec3 mxRGB = max(max(max(d, e.rgb), max(f, b)), h);
            vec3 rcpMRGB = vec3(1.0) / max(mxRGB, vec3(1e-5));
            vec3 ampRGB = clamp(min(mnRGB, 2.0 - mxRGB) * rcpMRGB, 0.0, 1.0);
            ampRGB = inversesqrt(max(ampRGB, vec3(1e-5)));

            float peak = -3.0 * sharpness + 8.0;
            vec3 wRGB = -vec3(1.0) / (ampRGB * peak);
            vec3 rcpWeightRGB = vec3(1.0) / (1.0 + 4.0 * wRGB);

            vec3 window = (b + d) + (f + h);
            vec3 outColor = clamp((window * wRGB + e.rgb) * rcpWeightRGB, 0.0, 1.0);
            return vec4(outColor, e.a);
        }
        """;

    private static string? EnsureCasShaderPath()
    {
        try
        {
            var root = string.IsNullOrEmpty(BiliTouch.Services.AppPaths.CacheRoot)
                ? Path.GetTempPath()
                : BiliTouch.Services.AppPaths.CacheRoot;
            var dir = Path.Combine(root, "shaders");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "bilitouch-cas.glsl");
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), FidelityFxCasGlsl, StringComparison.Ordinal))
                File.WriteAllText(path, FidelityFxCasGlsl, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 直接响应设置页的「视频画质增强」开关、模式与 HDR 色调映射配置（支持播放中热切换实时对比）。
    /// </summary>
    public void ApplyEnhancementSettings(bool experimentalEnabled, bool active, string? mode, bool hdrToneMap)
    {
        if (!IsInitialized) return;
        if (!experimentalEnabled || !active)
        {
            SetEnhancementPreset(VideoEnhancementPreset.None);
            return;
        }

        var isScalerMode = string.Equals(mode?.Trim(), "视频处理器缩放", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode?.Trim(), "scaler", StringComparison.OrdinalIgnoreCase);

        if (isScalerMode)
        {
            ApplyEnhancementCore(
                preset: hdrToneMap ? VideoEnhancementPreset.HdrToneMap : VideoEnhancementPreset.HighQuality,
                scale: "spline36",
                cscale: "spline36",
                dscale: "mitchell",
                deband: true,
                sharpen: 0.28,
                useCasShader: true,
                hdrToneMap: hdrToneMap,
                label: hdrToneMap ? "Spline36+CAS 锐化 + HDR 色调映射" : "Spline36 缩放 + CAS 锐化 + 去色带");
        }
        else
        {
            ApplyEnhancementCore(
                preset: hdrToneMap ? VideoEnhancementPreset.HdrToneMap : VideoEnhancementPreset.HighQuality,
                scale: "ewa_lanczossharp",
                cscale: "spline36",
                dscale: "mitchell",
                deband: true,
                sharpen: 0.36,
                useCasShader: true,
                hdrToneMap: hdrToneMap,
                label: hdrToneMap ? "EWA 超分+CAS 锐化 + HDR 色调映射" : "EWA 超分 + CAS 锐化 + 去色带");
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
                    hdrToneMap: false,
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
                    hdrToneMap: false,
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
                    hdrToneMap: false,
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
                    hdrToneMap: true,
                    label: "HDR 色调映射 + EWA/CAS");
                break;
        }
    }

    private void ApplyEnhancementCore(
        VideoEnhancementPreset preset,
        string scale,
        string cscale,
        string dscale,
        bool deband,
        double sharpen,
        bool useCasShader,
        bool hdrToneMap,
        string label)
    {
        if (!IsInitialized) return;
        _activeEnhancementPreset = preset;
        _isEnhancementActive = preset != VideoEnhancementPreset.None;

        LibMpvNative.mpv_set_property_string(_mpv, "scale", scale);
        LibMpvNative.mpv_set_property_string(_mpv, "cscale", cscale);
        LibMpvNative.mpv_set_property_string(_mpv, "dscale", dscale);
        LibMpvNative.mpv_set_property_string(_mpv, "deband", deband ? "yes" : "no");
        LibMpvNative.mpv_set_property_string(_mpv, "sigmoid-upscaling", _isEnhancementActive ? "yes" : "no");
        LibMpvNative.mpv_set_property_string(_mpv, "correct-downscaling", _isEnhancementActive ? "yes" : "no");
        LibMpvNative.mpv_set_property_string(_mpv, "scale-antiring", _isEnhancementActive ? "0.7" : "0");
        LibMpvNative.mpv_set_property_string(_mpv, "sharpen", sharpen.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));

        var casApplied = false;
        if (useCasShader)
        {
            var shaderPath = EnsureCasShaderPath();
            if (!string.IsNullOrEmpty(shaderPath))
            {
                var rc = LibMpvNative.mpv_set_property_string(_mpv, "glsl-shaders", shaderPath);
                casApplied = rc >= 0;
            }
        }
        else
        {
            LibMpvNative.mpv_set_property_string(_mpv, "glsl-shaders", "");
        }

        if (hdrToneMap)
        {
            LibMpvNative.mpv_set_property_string(_mpv, "tone-mapping", "bt.2446a");
            LibMpvNative.mpv_set_property_string(_mpv, "hdr-compute-peak", "yes");
            LibMpvNative.mpv_set_property_string(_mpv, "contrast", "4");
            LibMpvNative.mpv_set_property_string(_mpv, "saturation", "6");
        }
        else
        {
            LibMpvNative.mpv_set_property_string(_mpv, "tone-mapping", "auto");
            LibMpvNative.mpv_set_property_string(_mpv, "hdr-compute-peak", "no");
            LibMpvNative.mpv_set_property_string(_mpv, "contrast", "0");
            LibMpvNative.mpv_set_property_string(_mpv, "saturation", "0");
        }

        var gpuTag = string.IsNullOrEmpty(_gpuAdapterName) ? "D3D11 GPU" : _gpuAdapterName;
        _enhancementSummary = _isEnhancementActive
            ? $"已启用 · {label}{(casApplied ? "" : " (内置锐化)")} [{gpuTag}]"
            : $"未启用 [{gpuTag}]";

        // 暂停态切换画质增强也立即重绘一帧，方便用户定格画面实时对比
        _forceMpvRedraw = true;
        _renderSignal.Set();
    }

    public void AddSubtitleTrack(string pathOrUri)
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
        _renderSignal.Set();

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
        _renderSignal.Set();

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

    private void OnMpvRenderUpdate(IntPtr _)
    {
        if (!_disposed) _renderSignal.Set();
    }

    private void ReleaseOffscreenTexturesLocked()
    {
        _danmaku.ReleaseCachedSurface();
        try { _compositeTex?.Dispose(); } catch { }
        _compositeTex = null;
        try { _videoCacheTex?.Dispose(); } catch { }
        _videoCacheTex = null;
        _hasVideoFrame = false;
    }

    private void RecreateVideoCacheTextureLocked(int width, int height)
    {
        ReleaseOffscreenTexturesLocked();
        if (_device == null) return;

        var texDesc = new Texture2DDescription
        {
            Width = (uint)Math.Max(64, width),
            Height = (uint)Math.Max(64, height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        _videoCacheTex = _device.CreateTexture2D(texDesc);
        _compositeTex = _device.CreateTexture2D(texDesc);
        _hasVideoFrame = false;
    }

    private void RenderLoop()
    {
        var renderParams = stackalloc LibMpvNative.MpvRenderParam[2];
        renderParams[1] = new LibMpvNative.MpvRenderParam
        {
            Type = LibMpvNative.MPV_RENDER_PARAM_INVALID,
            Data = IntPtr.Zero
        };

        while (!_disposed)
        {
            var waitMs = _danmaku.NeedsContinuousTick() ? 8 : 50;
            _renderSignal.WaitOne(waitMs);
            if (_disposed || _renderCtx == IntPtr.Zero || _swapChain == null || _context == null) break;

            lock (_d3dLock)
            {
                if (_disposed || _renderCtx == IntPtr.Zero || _swapChain == null || _context == null) break;

                var forceDraw = _forceMpvRedraw;
                if (forceDraw) _forceMpvRedraw = false;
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
                        ReleaseOffscreenTexturesLocked();
                        _context.ClearState();
                        _context.Flush();

                        var hr = _swapChain.ResizeBuffers(0, (uint)reqW, (uint)reqH, Format.Unknown, SwapChainFlags.None);
                        if (hr.Failure)
                        {
                            // 若仍有尚未回收的临时 COM/RCW 句柄，主动 GC+Flush 后重试一次
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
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

                var flags = LibMpvNative.mpv_render_context_update(_renderCtx);
                var mpvHasNewFrame = (flags & LibMpvNative.MPV_RENDER_UPDATE_FRAME) != 0;
                var danmakuNeedsTick = _danmaku.NeedsContinuousTick();
                var probePending = _probeRequest != null;
                var frameProbePending = _videoFrameProbeRequest != null;

                if (!mpvHasNewFrame && !forceDraw && !danmakuNeedsTick && !probePending && !frameProbePending)
                    continue;

                ID3D11Texture2D? backBuffer = null;
                try
                {
                    var mpvRendered = false;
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

                        var rc = LibMpvNative.mpv_render_context_render(_renderCtx, renderParams);
                        if (rc >= 0)
                        {
                            _hasVideoFrame = true;
                            mpvRendered = true;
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

                    backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    var bbDesc = backBuffer.Description;
                    var hasOverlay = _danmaku.HasAnyOverlayContent() || probePending;

                    if (hasOverlay && _compositeTex != null && _compositeTex.NativePointer != IntPtr.Zero &&
                        _compositeTex.Description.Width == bbDesc.Width && _compositeTex.Description.Height == bbDesc.Height)
                    {
                        // 所有 Win2D 弹幕绘制到离屏 _compositeTex（缓存 CanvasRenderTarget，零每帧 COM 抖动，绝不碰 SwapChain backbuffer）
                        if (_hasVideoFrame && _videoCacheTex != null &&
                            _videoCacheTex.Description.Width == bbDesc.Width && _videoCacheTex.Description.Height == bbDesc.Height)
                        {
                            _context.CopyResource(_compositeTex, _videoCacheTex);
                        }
                        else
                        {
                            using var rtv = _device!.CreateRenderTargetView(_compositeTex);
                            _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
                        }

                        _context.ClearState();
                        var effScale = MathF.Max(0.25f, _activeScaleX);
                        var dipW = bbDesc.Width / effScale;
                        var dipH = bbDesc.Height / MathF.Max(0.25f, _activeScaleY);
                        _danmaku.DrawOntoBackBuffer(_compositeTex, dipW, dipH, 96f * effScale);
                        _context.ClearState();
                        _context.CopyResource(backBuffer, _compositeTex);
                    }
                    else if (_hasVideoFrame && _videoCacheTex != null &&
                             _videoCacheTex.Description.Width == bbDesc.Width && _videoCacheTex.Description.Height == bbDesc.Height)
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

                    _swapChain.Present(0, PresentFlags.None);
                    Interlocked.Increment(ref _presentedFrames);
                    if (mpvRendered)
                    {
                        LibMpvNative.mpv_render_context_report_swap(_renderCtx);
                        Interlocked.Increment(ref _renderedFrames);
                        if (Interlocked.Exchange(ref _firstFrameNotified, 1) == 0)
                            PostEvent(() => FirstFramePresented?.Invoke());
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

            for (var y = 0; y < h; y++)
            {
                var row = basePtr + y * stride;
                for (var x = 0; x < w; x++)
                {
                    var b = row[x * 4 + 0];
                    var g = row[x * 4 + 1];
                    var r = row[x * 4 + 2];
                    if (r > 12 || g > 12 || b > 12) nonBlack++;
                    // B 站粉 #FB7299 (251, 114, 153) 与其抗锯齿边缘像素特征
                    if (r >= 195 && g <= 155 && b >= 110 && (r - g) >= 75) accentPink++;
                }
            }

            if (!string.IsNullOrWhiteSpace(saveBmpPath))
            {
                SaveBgraToBmp(basePtr, w, h, stride, saveBmpPath);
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
            var rowBytes = w * 4;
            for (var y = 0; y < h; y++)
            {
                Marshal.Copy((IntPtr)(basePtr + y * stride), output, y * rowBytes, rowBytes);
            }
            return (w, h, output);
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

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
        while (!_disposed && _mpv != IntPtr.Zero)
        {
            var evPtr = LibMpvNative.mpv_wait_event(_mpv, 0.25);
            if (evPtr == IntPtr.Zero) continue;
            var ev = *(LibMpvNative.MpvEvent*)evPtr;
            if (ev.EventId == LibMpvNative.MPV_EVENT_NONE) continue;
            if (ev.EventId == LibMpvNative.MPV_EVENT_SHUTDOWN) break;

            switch (ev.EventId)
            {
                case LibMpvNative.MPV_EVENT_FILE_LOADED:
                    EnsureExternalAudioAttached();
                    QueryAndEmitDisplayVideoSize();
                    RecomputeState();
                    _renderSignal.Set();
                    break;

                case LibMpvNative.MPV_EVENT_PLAYBACK_RESTART:
                    RecomputeState();
                    _renderSignal.Set();
                    break;

                case LibMpvNative.MPV_EVENT_END_FILE:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var end = *(LibMpvNative.MpvEventEndFile*)ev.Data;
                        if (end.Reason == LibMpvNative.MPV_END_FILE_REASON_EOF)
                        {
                            UpdateState(PlaybackState.Ended);
                            PostEvent(() => EndReached?.Invoke());
                        }
                        else if (end.Reason == LibMpvNative.MPV_END_FILE_REASON_ERROR)
                        {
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
            }
        }
    }

    private void HandlePropertyChange(ulong id, LibMpvNative.MpvEventProperty prop)
    {
        if (prop.Data == IntPtr.Zero || prop.Format == LibMpvNative.MPV_FORMAT_NONE) return;

        switch (id)
        {
            case PropTimePos when prop.Format == LibMpvNative.MPV_FORMAT_DOUBLE:
                var posSec = *(double*)prop.Data;
                if (posSec >= 0)
                {
                    var ts = TimeSpan.FromSeconds(posSec);
                    Position = ts;
                    _danmaku.SyncClock(posSec, PlaybackRate, State == PlaybackState.Playing);
                    PostEvent(() => PositionChanged?.Invoke(ts));
                }
                break;

            case PropDuration when prop.Format == LibMpvNative.MPV_FORMAT_DOUBLE:
                var durSec = *(double*)prop.Data;
                if (durSec > 0)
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
        if (_mpv == IntPtr.Zero || _disposed) return;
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

        var w = (int)dw;
        var h = (int)dh;
        if (w == _videoWidth && h == _videoHeight) return;
        _videoWidth = w;
        _videoHeight = h;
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
            LibMpvNative.Command(_mpv, "audio-add", pendingAudio, "select");
            LibMpvNative.mpv_set_property_string(_mpv, "aid", "auto");
        }
    }

    private void RecomputeState()
    {
        var next = _isBuffering
            ? PlaybackState.Buffering
            : _isPaused
                ? PlaybackState.Paused
                : _isIdle
                    ? PlaybackState.Idle
                    : PlaybackState.Playing;
        UpdateState(next);
    }

    private void UpdateState(PlaybackState next)
    {
        if (State == next) return;
        State = next;
        _danmaku.SyncClock(Position.TotalSeconds, PlaybackRate, next == PlaybackState.Playing);
        PostEvent(() => StateChanged?.Invoke(next));
    }

    private void PostEvent(Action action)
    {
        var q = _uiQueue;
        if (q == null || q.HasThreadAccess) action();
        else q.TryEnqueue(() => action());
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
        if (_disposed) return;
        _disposed = true;
        if (_mpv != IntPtr.Zero)
        {
            try { LibMpvNative.mpv_set_property_string(_mpv, "pause", "yes"); } catch { }
            try { LibMpvNative.mpv_set_property_string(_mpv, "mute", "yes"); } catch { }
            try { LibMpvNative.mpv_wakeup(_mpv); } catch { }
        }
        if (_panel != null && (_uiQueue == null || _uiQueue.HasThreadAccess))
        {
            var panel = _panel;
            _panel = null;
            try { SetPanelSwapChain(panel, IntPtr.Zero); } catch { }
        }
        _renderSignal.Set();
        ThreadPool.QueueUserWorkItem(_ => DisposeNativeResources());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _renderSignal.Set();
        if (_mpv != IntPtr.Zero) LibMpvNative.mpv_wakeup(_mpv);
        DisposeNativeResources();
    }

    private void DisposeNativeResources()
    {
        _renderThread?.Join(2500);
        _eventThread?.Join(1000);

        lock (_d3dLock)
        {
            ReleaseOffscreenTexturesLocked();
            _danmaku.Dispose();
            try { _context?.ClearState(); _context?.Flush(); } catch { }
            if (_renderCtx != IntPtr.Zero)
            {
                LibMpvNative.mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero);
                LibMpvNative.mpv_render_context_free(_renderCtx);
                _renderCtx = IntPtr.Zero;
            }
            if (_mpv != IntPtr.Zero)
            {
                LibMpvNative.mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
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
            try { _swapChain2?.Dispose(); } catch { }
            _swapChain2 = null;
            try { _swapChain?.Dispose(); } catch { }
            _swapChain = null;
            try { _context?.Dispose(); } catch { }
            _context = null;
            try { _device?.Dispose(); } catch { }
            _device = null;
        }
        _renderSignal.Dispose();
    }
}
