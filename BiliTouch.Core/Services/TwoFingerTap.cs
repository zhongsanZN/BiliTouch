namespace BiliTouch.Services;

// Direct contact fallback for devices that don't generate a system right tap.
// A gesture is eligible only while both contacts remain close to their own origins.
internal sealed class TwoFingerTap
{
    private record struct Contact(uint Id, double X, double Y);
    private Contact _first, _second;
    private long _began;
    private int _count;

    public void Reset() => _count = 0;

    public void Press(uint id, double x, double y, long now, bool touch, int active)
    {
        if (active == 1)
        {
            _began = now;
            _first = new(id, x, y);
            _count = touch ? 1 : 0;
        }
        else if (active == 2 && touch && _count == 1 && id != _first.Id && now - _began <= 150)
        {
            _second = new(id, x, y);
            _count = 2;
        }
        else Reset();
    }

    public void Move(uint id, double x, double y)
    {
        if (_count == 0) return;
        var origin = id == _first.Id ? _first : _second;
        double dx = x - origin.X, dy = y - origin.Y;
        if (dx * dx + dy * dy > 100) Reset();
    }

    public bool Release(uint id, double x, double y, long now, int remaining, bool pinch)
    {
        Move(id, x, y);
        if (pinch || now - _began > 320 || _count != 2) Reset();
        if (remaining != 0) return false;
        bool tap = _count == 2;
        Reset();
        return tap;
    }
}
