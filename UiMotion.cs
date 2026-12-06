using System.Windows;
using System.Windows.Media.Animation;

namespace Somnium;

internal static class UiMotion
{
    internal static DoubleAnimation Fade(double from, double to, int milliseconds, int delay = 0) => new(from, to, TimeSpan.FromMilliseconds(milliseconds))
    {
        BeginTime = TimeSpan.FromMilliseconds(delay),
        EasingFunction = new CubicEase { EasingMode = to > from ? EasingMode.EaseOut : EasingMode.EaseIn }
    };

    internal static Task<bool> FadeAsync(FrameworkElement element, DoubleAnimation fade)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fade.Completed += (_, _) => Finish(true);
        element.Unloaded += Unloaded;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        return completion.Task;

        void Unloaded(object sender, RoutedEventArgs e) => Finish(false);
        void Finish(bool completed)
        {
            element.Unloaded -= Unloaded;
            completion.TrySetResult(completed);
        }
    }
}
