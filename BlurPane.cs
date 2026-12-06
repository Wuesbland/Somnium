using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Somnium;

public sealed class BlurPane : Grid
{
    private readonly Border _sample = new();
    private readonly BlurEffect _blur = Gaussian(0);
    private bool _followingBackdrop;

    public static readonly DependencyProperty BackdropProperty = DependencyProperty.RegisterAttached(
        "Backdrop", typeof(FrameworkElement), typeof(BlurPane), BackdropMetadata(null));

    private static readonly DependencyProperty StrengthProperty = DependencyProperty.RegisterAttached(
        "Strength", typeof(int), typeof(BlurPane), BackdropMetadata(DisplayPreferences.DefaultBlurStrength));
    private static readonly DependencyProperty BrightnessProperty = DependencyProperty.RegisterAttached(
        "Brightness", typeof(int), typeof(BlurPane), BackdropMetadata(DisplayPreferences.DefaultBlurBrightness));

    public static FrameworkElement? GetBackdrop(DependencyObject element) => (FrameworkElement?)element.GetValue(BackdropProperty);
    public static void SetBackdrop(DependencyObject element, FrameworkElement? source) => element.SetValue(BackdropProperty, source);

    internal static int GetStrength(DependencyObject element) => (int)element.GetValue(StrengthProperty);
    internal static void SetStrength(DependencyObject element, int percent) => element.SetValue(StrengthProperty, percent);
    internal static void SetBrightness(DependencyObject element, int percent) => element.SetValue(BrightnessProperty, percent);

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(BlurPane), new PropertyMetadata(32.0,
            (element, _) => ((BlurPane)element).ResizeClip()));

    public static readonly DependencyProperty SamplingAnchorProperty = DependencyProperty.Register(
        nameof(SamplingAnchor), typeof(FrameworkElement), typeof(BlurPane),
        new PropertyMetadata(null, (element, _) => ((BlurPane)element).FollowBackdrop()));

    public BlurPane()
    {
        IsHitTestVisible = false;
        Children.Add(_sample);
        SizeChanged += (_, _) => ResizeClip();
        Loaded += (_, _) => FollowBackdrop();
        Unloaded += (_, _) => FollowBackdrop();
        IsVisibleChanged += (_, _) => FollowBackdrop();
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public FrameworkElement? SamplingAnchor
    {
        get => (FrameworkElement?)GetValue(SamplingAnchorProperty);
        set => SetValue(SamplingAnchorProperty, value);
    }

    internal bool SampleWithoutBlur { get; set; }

    private static FrameworkPropertyMetadata BackdropMetadata(object? defaultValue) => new(defaultValue,
        FrameworkPropertyMetadataOptions.Inherits, (element, _) =>
        {
            if (element is BlurPane pane)
                pane.FollowBackdrop();
        });

    private void FollowBackdrop()
    {
        bool follow = IsLoaded && IsVisible && (SampleWithoutBlur || GetStrength(this) > 0) && GetBackdrop(this) is not null;
        if (_followingBackdrop != follow)
        {
            _followingBackdrop = follow;
            if (follow)
                LayoutUpdated += BackdropLayoutUpdated;
            else
                LayoutUpdated -= BackdropLayoutUpdated;
        }
        if (follow)
            BackdropLayoutUpdated(this, EventArgs.Empty);
        else
            ClearBackdrop();
    }

    private void BackdropLayoutUpdated(object? sender, EventArgs e) => RefreshBackdrop();

    private void RefreshBackdrop()
    {
        if (GetBackdrop(this) is not FrameworkElement source || (!SampleWithoutBlur && GetStrength(this) == 0))
        {
            ClearBackdrop();
            return;
        }
        if (ActualWidth <= 0 || ActualHeight <= 0 || source.ActualWidth <= 0 || source.ActualHeight <= 0)
            return;

        FrameworkElement area = SamplingAnchor ?? this;
        var crop = new Rect(area.TranslatePoint(new Point(), source), area.RenderSize);
        double radius = RadiusFor(GetStrength(this));
        _blur.Radius = radius;
        _sample.Effect = radius > 0 ? _blur : null;
        Background = Brushes.Black;
        _sample.Opacity = (int)GetValue(BrightnessProperty) / 100.0;
        // Blur pixels from beyond the panel before clipping to its outline.
        crop.Inflate(radius, radius);
        _sample.Margin = new Thickness(-radius);
        if (_sample.Background is VisualBrush old && old.Visual == source)
        {
            if (old.Viewbox != crop)
                old.Viewbox = crop;
        }
        else
        {
            var backdrop = new VisualBrush(source) { AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = crop, Stretch = Stretch.Fill };
            RenderOptions.SetCachingHint(backdrop, CachingHint.Cache);
            _sample.Background = backdrop;
        }
    }

    private void ClearBackdrop()
    {
        Background = null;
        _sample.Background = null;
        _sample.Effect = null;
        _sample.Margin = default;
    }

    private void ResizeClip()
    {
        double radius = Math.Max(0, CornerRadius);
        var clip = new RectangleGeometry(new Rect(RenderSize), Math.Min(radius, ActualWidth / 2), Math.Min(radius, ActualHeight / 2));
        clip.Freeze();
        Clip = clip;
    }

    internal static double RadiusFor(int percent) => percent * 0.72;

    internal static BlurEffect Gaussian(double radius) => new()
    {
        Radius = radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance
    };

}
