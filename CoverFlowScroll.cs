namespace Somnium;

internal sealed class CoverFlowScroll
{
    private const double WheelPause = 0.105;
    private const double FlipResponse = 12.8;
    private const double FastResponse = 27;
    private const double MaximumLead = 6;
    private double _target;
    private double _velocity;
    private double _wheelRate;
    private double _arrivalTime;
    private double _arrivalDuration;
    private double _arrivalDistance;
    private double? _lastWheelTime;
    private int _wheelDirection;
    private int _lastIndex;
    private bool _wheelDriven;

    public double Position { get; private set; }
    public int FocusedIndex => IndexAt(Position);
    public bool IsMoving => _lastWheelTime.HasValue || Position != _target;

    public void Reset(int index, int count)
    {
        SetCount(count);
        Position = _target = Math.Clamp(index, 0, _lastIndex);
        _velocity = 0;
        _wheelDriven = false;
        _arrivalTime = 0;
        ResetWheel();
    }

    public void SetCount(int count) => _lastIndex = Math.Max(0, count - 1);

    public void MoveTo(int index)
    {
        _target = Math.Clamp(index, 0, _lastIndex);
        if ((_target - Position) * _velocity <= 0)
            _velocity = 0;
        _wheelDriven = false;
        _arrivalTime = 0;
        ResetWheel();
    }

    public void Step(int step)
    {
        bool reversing = _target != Position && Math.Sign(step) != Math.Sign(_target - Position);
        int origin = _wheelDriven || reversing ? FocusedIndex : IndexAt(_target);
        if (_wheelDriven || reversing)
            _velocity = 0;
        MoveTo(origin + step);
    }

    public void Wheel(double notches, double now)
    {
        if (notches == 0 || _lastIndex == 0)
            return;

        _arrivalTime = 0;
        int direction = Math.Sign(notches);
        double interval = _lastWheelTime is double last ? now - last : double.PositiveInfinity;
        bool turned = direction != _wheelDirection;
        if (turned || interval >= WheelPause)
        {
            _wheelRate = 0;
            if (direction != Math.Sign(_target - Position) && _target != Position)
            {
                _target = FocusedIndex;
                _velocity = 0;
            }
        }
        else
        {
            double measuredRate = Math.Min(65, Math.Abs(notches) / Math.Max(interval, 0.012));
            _wheelRate += (measuredRate - _wheelRate) * Math.Clamp(interval / 0.055, 0.2, 0.85);
        }

        _lastWheelTime = now;
        _wheelDirection = direction;
        _wheelDriven = true;
        double gain = 1 + 2.0 * Math.Clamp((_wheelRate - 10) / 24, 0, 1);
        double next = _target + notches * gain;
        _target = Math.Clamp(Math.Clamp(next, Position - MaximumLead, Position + MaximumLead), 0, _lastIndex);
    }

    public void Advance(double elapsed, double now)
    {
        if (_arrivalTime > 0)
        {
            _arrivalTime = Math.Max(0, _arrivalTime - elapsed);
            double t = _arrivalTime / _arrivalDuration;
            Position = _target + _arrivalDistance * t * t * (1.5 - 0.5 * t);
            _velocity = -1.5 * _arrivalDistance / _arrivalDuration * t * (2 - t);
            return;
        }

        if (_lastWheelTime is double last && now - last >= WheelPause)
        {
            _target = IndexAt(_target);
            ResetWheel();
        }

        if (elapsed > 0)
        {
            // The exact critically damped spring step keeps its feel at different refresh rates.
            double distance = Position - _target;
            double catchUp = Math.Clamp((Math.Abs(distance) - 1) / 3, 0, 1);
            double response = FlipResponse + (FastResponse - FlipResponse) * catchUp;
            double slope = _velocity + response * distance;
            double decay = Math.Exp(-response * elapsed);
            Position = Math.Clamp(_target + (distance + slope * elapsed) * decay, 0, _lastIndex);
            _velocity = (_velocity - response * slope * elapsed) * decay;
            if (distance != 0 && Math.Sign(Position - _target) != Math.Sign(distance))
            {
                Position = _target;
                _velocity = 0;
            }
            if ((Position == 0 && _velocity < 0) || (Position == _lastIndex && _velocity > 0))
                _velocity = 0;
        }

        double remaining = Position - _target;
        if (!_lastWheelTime.HasValue && Math.Abs(remaining) <= 0.065 && remaining * _velocity < 0)
        {
            // Match the spring's current speed, then reach the center with zero velocity.
            _arrivalDistance = remaining;
            _arrivalTime = _arrivalDuration = -1.5 * remaining / _velocity;
        }
    }

    public int SettleSelection()
    {
        int index = _wheelDriven ? FocusedIndex : IndexAt(_target);
        Reset(index, _lastIndex + 1);
        return index;
    }

    private int IndexAt(double position) => Math.Clamp((int)Math.Floor(position + 0.5), 0, _lastIndex);

    private void ResetWheel()
    {
        _lastWheelTime = null;
        _wheelDirection = 0;
        _wheelRate = 0;
    }
}
