using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Somnium;

internal sealed class LakeRipples : FrameworkElement
{
    private const double Lifetime = 0.74;
    private static readonly Pen Glint = MakePen(Colors.White, 1.35);
    private static readonly Pen Trough = MakePen(Colors.Black, 1.6);
    private readonly DrawingVisual _water = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Wave> _waves = [];
    private TimeSpan? _lastFrame;
    private double _motion = 1;

    public LakeRipples()
    {
        IsHitTestVisible = false;
        AddVisualChild(_water);
        Unloaded += (_, _) => Clear();
        SizeChanged += (_, _) => Clear();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _water : throw new ArgumentOutOfRangeException(nameof(index));

    public void SetMotion(int percent)
    {
        double motion = percent / 100.0;
        if (_motion == motion)
            return;
        _motion = motion;
        if (_motion == 0)
            Clear();
    }

    public void Emit(Point contact, double coverWidth, double strength)
    {
        if (_motion == 0)
            return;
        if (_waves.Count == 0)
        {
            _lastFrame = null;
            CompositionTarget.Rendering += RenderWavefronts;
        }
        double duration = Lifetime / (0.45 + 0.55 * _motion);
        _waves.Add(new Wave(contact, coverWidth, strength, _clock.Elapsed.TotalSeconds, _motion, duration));
    }

    private void RenderWavefronts(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame || _lastFrame == frame.RenderingTime)
            return;
        _lastFrame = frame.RenderingTime;
        double now = _clock.Elapsed.TotalSeconds;
        _waves.RemoveAll(wave => now - wave.Born >= wave.Duration);
        if (_waves.Count == 0)
            CompositionTarget.Rendering -= RenderWavefronts;

        using DrawingContext drawing = _water.RenderOpen();
        foreach (Wave wave in _waves)
        {
            double time = (now - wave.Born) / wave.Duration;
            DrawRing(drawing, wave, time);
            if (time > 0.16)
                DrawRing(drawing, wave with { Strength = wave.Strength * 0.64 }, (time - 0.16) / 0.84);
        }
    }

    private static void DrawRing(DrawingContext drawing, Wave wave, double time)
    {
        double expansion = 1 - (1 - time) * (1 - time);
        double radius = wave.Width * (0.07 + 0.46 * expansion) * wave.Motion;
        double depth = radius * 0.15;
        var center = new Point(wave.Contact.X, wave.Contact.Y + 2 + expansion * 6 * wave.Motion);
        double fade = Math.Min(1, time * 12) * (1 - time) * (1 - time) * wave.Strength;
        drawing.PushOpacity(fade);
        drawing.DrawEllipse(null, Trough, new Point(center.X, center.Y + 1.6), radius, depth);
        drawing.DrawEllipse(null, Glint, center, radius, depth);
        drawing.Pop();
    }

    private void Clear()
    {
        _waves.Clear();
        CompositionTarget.Rendering -= RenderWavefronts;
        _water.RenderOpen().Close();
    }

    private static Pen MakePen(Color color, double width)
    {
        var pen = new Pen(new SolidColorBrush(color), width);
        pen.Freeze();
        return pen;
    }

    private readonly record struct Wave(Point Contact, double Width, double Strength, double Born, double Motion, double Duration);
}
