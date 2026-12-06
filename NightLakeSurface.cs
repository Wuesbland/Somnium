using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace Somnium;

public sealed class NightLakeSurface : Decorator
{
    private const double Waterline = 0.54;
    private readonly ImageBrush _water = new() { Stretch = Stretch.Fill };
    private readonly LakeWaterEffect _effect = new();
    private AnimationClock? _waterLightClock;
    private AnimationClock? _shoreClock;
    private bool _active;
    private (int WaterLight, int AmbientRipples) _levels = (100, 100);

    public NightLakeSurface()
    {
        // Reuse the shaded surface on frames where only the covers move.
        Child = new Border { Background = _water, Effect = _effect, CacheMode = new BitmapCache() };
        Loaded += (_, _) => UpdateClocks();
        Unloaded += (_, _) =>
        {
            StopClock(ref _waterLightClock, LakeWaterEffect.WaterLightPhaseProperty);
            StopClock(ref _shoreClock, LakeWaterEffect.PhaseProperty);
        };
    }

    internal void SetSource(ImageSource source)
    {
        _water.ImageSource = source;
        InvalidateArrange();
    }

    internal void SetMoving(bool moving)
    {
        _active = moving;
        UpdateClocks();
    }

    internal void SetMotion(int waterLight, int ambientRipples)
    {
        if (_levels == (waterLight, ambientRipples))
            return;
        _levels = (waterLight, ambientRipples);
        _effect.SetMotion(Displacement(waterLight), Displacement(ambientRipples));
        Child.Visibility = waterLight > 0 || ambientRipples > 0 ? Visibility.Visible : Visibility.Hidden;
        UpdateClocks();
    }

    private static double Displacement(int percent)
    {
        double level = percent / 100.0;
        return level * (0.45 + 0.55 * level);
    }

    private void UpdateClocks()
    {
        if (!IsLoaded)
            return;
        UpdateClock(ref _waterLightClock, LakeWaterEffect.WaterLightPhaseProperty, _levels.WaterLight);
        UpdateClock(ref _shoreClock, LakeWaterEffect.PhaseProperty, _levels.AmbientRipples);
    }

    private void UpdateClock(ref AnimationClock? clock, DependencyProperty property, int percent)
    {
        bool moving = _active && percent > 0;
        if (clock is null && moving)
        {
            var phase = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(44)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(phase, 30);
            clock = (AnimationClock)phase.CreateClock(true);
            _effect.ApplyAnimationClock(property, clock);
        }

        if (clock?.Controller is not ClockController control)
            return;
        if (moving)
        {
            control.SpeedRatio = 0.25 + 0.75 * percent / 100.0;
            control.Resume();
        }
        else
            control.Pause();
    }

    private void StopClock(ref AnimationClock? clock, DependencyProperty property)
    {
        _effect.ApplyAnimationClock(property, null);
        clock?.Controller?.Remove();
        clock = null;
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_water.ImageSource is not { Width: > 0, Height: > 0 } source || size.Width <= 0 || size.Height <= 0)
        {
            Child.Arrange(new Rect());
            return size;
        }

        // Match the centered UniformToFill crop used by the full lake image.
        double scale = Math.Max(size.Width / source.Width, size.Height / source.Height);
        double width = source.Width * scale;
        double height = source.Height * scale;
        double left = (size.Width - width) / 2;
        double top = (size.Height - height) / 2;
        double waterTop = Math.Max(0, top + Waterline * height);
        var bounds = new Rect(0, waterTop, size.Width, Math.Max(0, size.Height - waterTop));
        var crop = new Rect(-left / width, (waterTop - top) / height, bounds.Width / width, bounds.Height / height);
        if (bounds.Height > 0)
        {
            _water.Viewbox = crop;
            _effect.SetRegion(crop);
        }
        Child.Arrange(bounds);
        return size;
    }

    private sealed class LakeWaterEffect : ShaderEffect
    {
        private static readonly PixelShader Shader = CreateShader();
        private static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty(
            "Input", typeof(LakeWaterEffect), 0, SamplingMode.Bilinear);
        private static readonly DependencyProperty RegionProperty = DependencyProperty.Register(
            "Region", typeof(Point4D), typeof(LakeWaterEffect),
            new UIPropertyMetadata(new Point4D(0, Waterline, 1, 1 - Waterline), PixelShaderConstantCallback(0)));
        internal static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
            "Phase", typeof(double), typeof(LakeWaterEffect), new UIPropertyMetadata(0.0, PixelShaderConstantCallback(1)));
        internal static readonly DependencyProperty WaterLightPhaseProperty = DependencyProperty.Register(
            "WaterLightPhase", typeof(double), typeof(LakeWaterEffect), new UIPropertyMetadata(0.0, PixelShaderConstantCallback(3)));
        private static readonly DependencyProperty MotionProperty = DependencyProperty.Register(
            "Motion", typeof(Point4D), typeof(LakeWaterEffect),
            new UIPropertyMetadata(new Point4D(1, 1, 0, 0), PixelShaderConstantCallback(2)));

        public LakeWaterEffect()
        {
            PixelShader = Shader;
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(RegionProperty);
            UpdateShaderValue(PhaseProperty);
            UpdateShaderValue(WaterLightPhaseProperty);
            UpdateShaderValue(MotionProperty);
        }

        public void SetRegion(Rect crop) => SetValue(RegionProperty, new Point4D(crop.X, crop.Y, crop.Width, crop.Height));
        public void SetMotion(double waterLight, double ambientRipples) => SetValue(MotionProperty, new Point4D(waterLight, ambientRipples, 0, 0));

        private static PixelShader CreateShader()
        {
            var shader = new PixelShader { UriSource = new Uri("pack://application:,,,/Somnium;component/LakeWater.ps") };
            shader.Freeze();
            return shader;
        }
    }
}
