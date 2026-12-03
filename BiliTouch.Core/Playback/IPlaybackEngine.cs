using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BiliTouch.Playback;

public enum PlaybackEngineKind
{
    LibMpv = 0,
    LibVlc = 1
}

public enum PlaybackState
{
    Idle = 0,
    Opening = 1,
    Buffering = 2,
    Playing = 3,
    Paused = 4,
    Ended = 5,
    Error = 6
}

public enum VideoEnhancementPreset
{
    None = 0,
    HighQuality = 1,
    AnimeCrisp = 2,
    HdrToneMap = 3
}

public sealed record MediaSourceRequest
{
    public required string VideoUri { get; init; }
    public string? AudioUri { get; init; }
    public string? Title { get; init; }
    public string? Referer { get; init; }
    public string? UserAgent { get; init; }
    public double StartPositionSeconds { get; init; }
    public double InitialRate { get; init; } = 1.0;
    public int InitialVolume { get; init; } = 100;
    public bool InitialMuted { get; init; }
    public bool IsLive { get; init; }
    public IReadOnlyList<string>? ExternalSubtitles { get; init; }
}

public sealed record PlaybackStats(
    PlaybackEngineKind Engine,
    string EngineVersion,
    string VideoOutput,
    string HwdecActive,
    int VideoWidth,
    int VideoHeight,
    double EstimatedFps,
    string VideoCodec,
    string AudioCodec,
    long RenderedFrames);

/// <summary>
/// 播放引擎统一抽象：将上层播放器 UI/状态机与底层媒体实现（libmpv D3D11 / LibVLC）彻底解耦。
/// </summary>
public interface IPlaybackEngine : IDisposable
{
    PlaybackEngineKind Kind { get; }
    PlaybackState State { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    int Volume { get; }
    bool IsMuted { get; }
    double PlaybackRate { get; }
    bool IsInitialized { get; }

    event Action<PlaybackState>? StateChanged;
    event Action<TimeSpan>? PositionChanged;
    event Action<TimeSpan>? DurationChanged;
    event Action<int, int>? VideoSizeChanged;
    event Action<string>? ErrorOccurred;
    event Action? EndReached;

    Task OpenAsync(MediaSourceRequest request, CancellationToken ct = default);
    void Play();
    void Pause();
    void TogglePlayPause();
    void Stop();
    void Seek(TimeSpan position);
    void SeekRelative(double deltaSeconds);
    void SetVolume(int volumePercent);
    void SetMuted(bool muted);
    void SetRate(double rate);
    void SetEnhancementPreset(VideoEnhancementPreset preset);
    void AddSubtitleTrack(string pathOrUri);
    PlaybackStats GetStats();
}
