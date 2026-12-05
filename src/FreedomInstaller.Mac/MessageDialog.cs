using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace FreedomInstaller.Mac;

/// <summary>The window's own message box, using the same palette and buttons as the pages.</summary>
internal sealed class MessageDialog : Window
{
    private bool _answer;

    private MessageDialog(string title, string body, string primary, string? secondary, bool startup = false)
    {
        Title = title;
        Width = startup ? 640 : 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = startup ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        if (startup)
        {
            this[!ForegroundProperty] = this.GetResourceObservable("InkBrush").ToBinding();
            this[!FontFamilyProperty] = this.GetResourceObservable("InstallerFontFamily").ToBinding();
        }

        var heading = new TextBlock { Text = title, Classes = { "H2Text" } };
        var text = new TextBlock { Text = body, Classes = { "BodyInkText" }, Margin = new Thickness(0, 10, 0, 0) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };

        bool keepIsPrimary = startup && secondary is not null;
        if (secondary is not null)
        {
            var secondaryButton = new Button { Content = secondary, IsCancel = !keepIsPrimary };
            secondaryButton.Theme = (Avalonia.Styling.ControlTheme?)Application.Current!.FindResource("SecondaryButton");
            secondaryButton.Click += (_, _) => CloseWithAnswer(keepIsPrimary);
            buttons.Children.Add(secondaryButton);
        }

        var primaryButton = new Button
        {
            Content = primary, Margin = new Thickness(10, 0, 0, 0), IsDefault = startup, IsCancel = keepIsPrimary,
        };
        primaryButton.Theme = (Avalonia.Styling.ControlTheme?)Application.Current!.FindResource("PrimaryButton");
        primaryButton.Click += (_, _) => CloseWithAnswer(!keepIsPrimary);
        buttons.Children.Add(primaryButton);
        if (startup)
        {
            Opened += (_, _) => primaryButton.Focus();
        }

        Control header = heading;
        if (startup)
        {
            heading.VerticalAlignment = VerticalAlignment.Center;
            var mark = new ContentControl
            {
                Width = 40, Height = 40,
                Theme = (Avalonia.Styling.ControlTheme?)Application.Current!.FindResource("InstallerBrandMark"),
            };
            header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { mark, heading } };
        }

        var card = new Border { Classes = { "CardBorder" }, Margin = new Thickness(16), Child = new StackPanel { Children = { header, text, buttons } } };
        Content = card;
    }

    private void CloseWithAnswer(bool answer)
    {
        _answer = answer;
        Close(answer);
    }

    internal static Task<bool> AskAsync(Window owner, string title, string body, string yes, string no) =>
        new MessageDialog(title, body, yes, no).ShowDialog<bool>(owner);

    internal static Task<bool> ShowAsync(Window owner, string title, string body, string ok) =>
        new MessageDialog(title, body, ok, null).ShowDialog<bool>(owner);

    // Avalonia modal dialogs require an owner. A second process has no installer window yet.
    private Task<bool> ShowStartupAsync()
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => result.TrySetResult(_answer);
        Show();
        return result.Task;
    }

    internal static Task<bool> AskStartupAsync(string title, string body, string keep, string replace) =>
        new MessageDialog(title, body, keep, replace, startup: true).ShowStartupAsync();

    internal static Task ShowStartupErrorAsync(string title, string body, string ok) =>
        new MessageDialog(title, body, ok, null, startup: true).ShowStartupAsync();
}
