using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using FreedomInstaller.Core;

namespace FreedomInstaller.Mac;

public partial class App : Application
{
    internal InstallerSingleInstance SingleInstance { private get; set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Closing the startup prompt must leave the dispatcher running until ownership is decided.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Dispatcher.UIThread.Post(async () => await StartInstallerAsync(desktop));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartInstallerAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        Localization? startupText = null;
        string Text(string key)
        {
            if (startupText is null)
            {
                var preferences = Preferences.Load();
                RequestedThemeVariant = preferences.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
                startupText = new Localization(preferences.Language);
            }

            return startupText.T(key);
        }

        var result = await SingleInstance.EnterAsync(() => MessageDialog.AskStartupAsync(
            Text("Dynamic.SingleInstance.Title"), Text("Dynamic.SingleInstance.Prompt"),
            Text("Dynamic.SingleInstance.Keep"), Text("Dynamic.SingleInstance.Replace")));
        if (result == InstanceStartResult.Started)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            window.Show();
            SingleInstance.Listen(window.RequestReplacementCloseAsync);
            return;
        }

        if (result != InstanceStartResult.Cancelled)
        {
            await MessageDialog.ShowStartupErrorAsync(Text("Dynamic.SingleInstance.Title"),
                Text(result == InstanceStartResult.Busy ? "Dynamic.SingleInstance.Busy" : "Dynamic.SingleInstance.Unavailable"),
                Text("Dynamic.SingleInstance.Acknowledge"));
        }

        desktop.Shutdown();
    }
}
