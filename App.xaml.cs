using System.Configuration;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace GameHub;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    internal static string VersionLabel { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
        ?? typeof(App).Assembly.GetName().Version?.ToString() ?? "";

    protected override async void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(ApplyWindowTheme));
        base.OnStartup(e);

        var splash = new StartupWindow();
        splash.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var window = new MainWindow();
        MainWindow = window;
        await window.LoadLibraryAsync();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        splash.Close();
        window.StartStartupChecks();
    }

    private static void ApplyWindowTheme(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window)
            return;

        window.Icon ??= (ImageSource)Current.FindResource("AppLogo");
        if (window.WindowStyle == WindowStyle.None || SystemParameters.HighContrast ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        const int captionColor = 35;
        const int textColor = 36;
        var handle = new WindowInteropHelper(window).Handle;
        var caption = 0x00221911;
        var text = 0x00FAF7F4;
        DwmSetWindowAttribute(handle, captionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, textColor, ref text, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

