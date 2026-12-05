using System;
using System.Threading.Tasks;
using System.Windows;
using FreedomInstaller.Core;

namespace FreedomInstaller.App;

public partial class App : Application
{
    internal const string WaitForPreviousInstanceArgument = "--wait-for-previous-installer";
    private readonly InstallerSingleInstance _instance = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var preferences = UserPreferences.Load();
        var text = new UiText(preferences.Language);
        var waitForRelaunch = Array.IndexOf(e.Args, "--tf-reader") >= 0
            && Array.IndexOf(e.Args, WaitForPreviousInstanceArgument) >= 0;
        var result = await _instance.EnterAsync(
            () => Task.FromResult(new ExistingInstallerDialog(text, preferences.IsDark).ShowDialog() == true),
            waitForPreviousExit: waitForRelaunch);
        if (result != InstanceStartResult.Started)
        {
            if (result != InstanceStartResult.Cancelled)
            {
                var reason = result == InstanceStartResult.Busy
                    ? "Dynamic.SingleInstance.Busy"
                    : "Dynamic.SingleInstance.Unavailable";
                new ExistingInstallerDialog(text, preferences.IsDark, reason).ShowDialog();
            }
            Shutdown();
            return;
        }

        // MainWindow starts work-directory maintenance. Only the lock owner may construct it.
        var window = new MainWindow();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        _instance.Listen(token => Dispatcher.InvokeAsync(
            () => !token.IsCancellationRequested && window.TryCloseForReplacement()).Task);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            base.OnExit(e);
        }
        finally
        {
            _instance.Dispose();
        }
    }
}
