using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;

namespace Somnium;

public static class RoundedChrome
{
    public const double PanelRadius = 32;
    public const double ButtonRadius = 12;

    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(RoundedChrome), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);

    public static readonly DependencyProperty ClipRadiusProperty = DependencyProperty.RegisterAttached(
        "ClipRadius", typeof(double), typeof(RoundedChrome), new PropertyMetadata(-1.0, (element, e) =>
        {
            var surface = (FrameworkElement)element;
            if ((double)e.OldValue < 0)
                surface.SizeChanged += ResizeClip;
            if ((double)e.NewValue < 0)
                surface.SizeChanged -= ResizeClip;
            UpdateClip(surface);
        }));

    public static double GetClipRadius(DependencyObject element) => (double)element.GetValue(ClipRadiusProperty);
    public static void SetClipRadius(DependencyObject element, double value) => element.SetValue(ClipRadiusProperty, value);

    internal static double FitRadius(Size size, double radius) => Math.Clamp(radius, 0, Math.Min(size.Width, size.Height) / 2);

    private static void ResizeClip(object sender, SizeChangedEventArgs e) => UpdateClip((FrameworkElement)sender);

    private static void UpdateClip(FrameworkElement surface)
    {
        double radius = GetClipRadius(surface);
        if (radius < 0)
        {
            surface.ClearValue(UIElement.ClipProperty);
            return;
        }
        var clip = new RectangleGeometry(new Rect(surface.RenderSize), Math.Min(radius, surface.ActualWidth / 2), Math.Min(radius, surface.ActualHeight / 2));
        clip.Freeze();
        surface.Clip = clip;
    }
}

public sealed class ScaledCornerExtension(double radius) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => new Binding
    {
        RelativeSource = RelativeSource.Self,
        Path = new PropertyPath("(0)", RoundedChrome.ScaleProperty),
        Converter = new CornerConverter(radius)
    }.ProvideValue(serviceProvider);

    private sealed class CornerConverter(double radius) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double scaled = radius * (value is double scale ? scale : 1);
            return targetType == typeof(CornerRadius) ? new CornerRadius(scaled) : scaled;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
