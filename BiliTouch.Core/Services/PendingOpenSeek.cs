using System.Globalization;

namespace BiliTouch.Services;

// Serialize access with the engine's mpv lock. START_FILE and FILE_LOADED are ordered
// within the event queue, but an older pair can arrive after a new loadfile command.
internal sealed class PendingOpenSeek
{
    private double _seconds;
    private long _entry;

    public static bool AfterLoad(double seconds, string? audio, bool live) =>
        !live && seconds > 0.5 && double.IsFinite(seconds) && !string.IsNullOrWhiteSpace(audio);

    public void Arm(string id, double seconds)
    {
        _entry = long.TryParse(id, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        _seconds = seconds;
    }

    public void Cancel() => _seconds = 0;

    public double Take(long startedEntry)
    {
        if (_entry > 0 && startedEntry != _entry) return 0;
        var value = _seconds;
        Cancel();
        return value;
    }
}
