using Avalonia;
using Avalonia.Controls;

namespace AirDropPro.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
}
