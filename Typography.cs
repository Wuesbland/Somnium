using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace Somnium;

public static class Typography
{
    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(Typography), new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);
}

public sealed class ScaledSizeExtension(double size) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => new Binding
    {
        RelativeSource = RelativeSource.Self,
        Path = new PropertyPath("(0)", Typography.ScaleProperty),
        Converter = new SizeConverter(size)
    }.ProvideValue(serviceProvider);

    private sealed class SizeConverter(double size) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            size * (value is double scale ? scale : 1);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
