namespace BiliTouch.Services;

public static class PlaybackProgress
{
    public static bool CanReport(bool firstFrame, long aid, long cid, string? playbackAccount, string? currentAccount) =>
        firstFrame && aid > 0 && cid > 0 && !string.IsNullOrEmpty(playbackAccount) && playbackAccount == currentAccount;

    public static bool CanResume(long milliseconds, double duration, double position)
    {
        double seconds = milliseconds / 1000.0;
        return double.IsFinite(duration) && position is >= 0 and < 8
            && seconds >= 10 && seconds > position + 3 && seconds < duration - 10;
    }
}
