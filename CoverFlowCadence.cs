namespace Somnium;

internal sealed class CoverFlowCadence
{
    private double _interval;
    private double _nextFrame = double.NaN;

    internal int RefreshRate { get; private set; }

    internal void SetRefreshRate(int refreshRate)
    {
        if (RefreshRate == refreshRate)
            return;
        RefreshRate = refreshRate;
        _interval = refreshRate > 0 ? 1.0 / refreshRate : 0;
        Reset();
    }

    internal void Reset() => _nextFrame = double.NaN;

    internal bool TakeFrame(double now)
    {
        if (_interval == 0)
            return true;

        // Keep the display cadence through small compositor timing fluctuations.
        double tolerance = Math.Min(0.0015, _interval * 0.14);
        if (now + tolerance < _nextFrame)
            return false;

        // Missed frames are skipped rather than rendered in a burst.
        _nextFrame = double.IsNaN(_nextFrame) || now >= _nextFrame + _interval
            ? now + _interval
            : _nextFrame + _interval;
        return true;
    }
}
