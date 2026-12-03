using System.Windows;

namespace FreedomInstaller.App;

internal partial class ExistingInstallerDialog : Window
{
    internal ExistingInstallerDialog(UiText text, bool dark, string? reasonKey = null)
    {
        InitializeComponent();
        Resources.MergedDictionaries.Insert(0, WindowTheme.LoadPalette(dark));
        SourceInitialized += (_, _) => WindowTheme.ApplyNativeTitleBar(this, dark);
        Title = text.Get("Dynamic.SingleInstance.Title");
        PromptText.Text = text.Get(reasonKey ?? "Dynamic.SingleInstance.Prompt");
        KeepButton.Content = text.Get(reasonKey is null ? "Dynamic.SingleInstance.Keep" : "Dynamic.SingleInstance.Acknowledge");
        ReplaceButton.Content = text.Get("Dynamic.SingleInstance.Replace");
        ReplaceButton.Visibility = reasonKey is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReplaceExisting(object sender, RoutedEventArgs e) => DialogResult = true;
}
