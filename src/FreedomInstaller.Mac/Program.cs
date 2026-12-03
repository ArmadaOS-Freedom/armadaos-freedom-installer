using System.Runtime.Versioning;
using Avalonia;
using FreedomInstaller.Core;

[assembly: SupportedOSPlatform("macos12.0")]

namespace FreedomInstaller.Mac;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var singleInstance = new InstallerSingleInstance();
        BuildAvaloniaApp()
            .AfterSetup(builder => ((App)builder.Instance!).SingleInstance = singleInstance)
            .StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
