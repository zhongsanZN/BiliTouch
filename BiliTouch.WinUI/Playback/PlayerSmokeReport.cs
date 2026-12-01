namespace BiliTouch.WinUI.Pages;

public sealed record PlayerSmokeReport(
    bool Passed,
    string EngineVersion,
    string VideoOutput,
    string HwdecActive,
    int VideoWidth,
    int VideoHeight,
    long VideoRenderedFrames,
    long Win2DDrawFrames,
    double Win2DFps,
    double Win2DLastDrawMs,
    int ActiveDanmakuPeak,
    int ProbeNonBlackPixels,
    int ProbeDanmakuAccentPixels,
    string? ProbeImagePath,
    string? Error,
    bool EnhancementVerified = false,
    double EnhancementMeanPixelDelta = 0,
    double EnhancementChangedPixelRatio = 0,
    string EnhancementGpuAdapter = "",
    string EnhancementSummary = "");
