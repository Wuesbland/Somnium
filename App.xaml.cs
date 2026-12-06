using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace Somnium;

public partial class App : Application
{
    public static FontFamily UiFont { get; } = new(new Uri("pack://application:,,,/Somnium;component/Assets/Fonts/"),
        "./#HarmonyOS Sans SC, Microsoft YaHei UI");

    private Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(true, @"Local\Somnium.GameLibrary", out bool firstInstance);
        if (!firstInstance)
        {
            Shutdown();
            return;
        }

        try
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show($"无法打开 Somnium。\n\n{error.Message}", "Somnium", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }
}
