using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using FreedomInstaller.Core;

namespace FreedomInstaller.App;

public partial class MainWindow
{
    private TaskCompletionSource<IReadOnlySet<string>>? _globalChoicePending;

    private async Task<IReadOnlySet<string>> ChooseGlobalPartitionsAsync(
        IReadOnlyList<GlobalEdlPartitionChoice> choices, bool customize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!customize && choices.All(c => c.SelectedByDefault))
            return choices.Select(c => c.Role).ToHashSet(StringComparer.Ordinal);
        return await Dispatcher.InvokeAsync(() => ShowGlobalPartitionChoicesAsync(choices, token)).Task.Unwrap();
    }

    private async Task<IReadOnlySet<string>> ShowGlobalPartitionChoicesAsync(
        IReadOnlyList<GlobalEdlPartitionChoice> choices, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = new TaskCompletionSource<IReadOnlySet<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => pending.TrySetCanceled(token));
        _globalChoicePending = pending;
        try
        {
            foreach (var choice in choices)
            {
                var box = new CheckBox { Content = FormatGlobalPartition(choice), Tag = choice,
                    IsChecked = choice.SelectedByDefault, Margin = new Thickness(2) };
                box.SetResourceReference(ForegroundProperty, "InkBrush");
                box.Checked += OnGlobalChoiceChanged;
                box.Unchecked += OnGlobalChoiceChanged;
                GlobalChoiceList.Children.Add(box);
            }

            RefreshGlobalChoiceSummary();
            GlobalChoicePanel.Visibility = Visibility.Visible;
            SetText(GlobalProgressStatusText, "Dynamic.Global.Choice.Pending");
            GlobalChoicePanel.BringIntoView();
            return await pending.Task;
        }
        finally
        {
            _globalChoicePending = null;
            GlobalChoicePanel.Visibility = Visibility.Collapsed;
            GlobalChoiceList.Children.Clear();
        }
    }

    private static string FormatGlobalPartition(GlobalEdlPartitionChoice choice) =>
        $"LUN {choice.Lun} · {choice.Name} · {FormatGlobalBytes(choice.Bytes)}";

    private IEnumerable<GlobalEdlPartitionChoice> SelectedGlobalChoices() =>
        GlobalChoiceList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => (GlobalEdlPartitionChoice)c.Tag);

    private void OnGlobalChoiceChanged(object sender, RoutedEventArgs args) => RefreshGlobalChoiceSummary();

    private void RefreshGlobalChoiceSummary()
    {
        var selected = SelectedGlobalChoices().ToArray();
        GlobalChoiceContinue.IsEnabled = selected.Length != 0;
        SetText(GlobalChoiceSummary, "Dynamic.Global.Choice.Total", selected.Length,
            FormatGlobalBytes(selected.Sum(c => c.Bytes)));
    }

    private void OnGlobalClearChoices(object sender, RoutedEventArgs args)
    {
        foreach (var box in GlobalChoiceList.Children.OfType<CheckBox>()) box.IsChecked = false;
    }

    private void OnGlobalAcceptChoices(object sender, RoutedEventArgs args)
    {
        var selected = SelectedGlobalChoices().Select(c => c.Role).ToHashSet(StringComparer.Ordinal);
        if (selected.Count != 0 && _globalChoicePending?.TrySetResult(selected) == true)
            SetText(GlobalProgressStatusText, "Dynamic.Global.Status.BackupRunning");
    }

    private void OnGlobalCancelChoices(object sender, RoutedEventArgs args) => _globalChoicePending?.TrySetCanceled();

    private void ShowGlobalOutputSpace(long? available)
    {
        if (available is long bytes)
            SetText(GlobalOutputSpaceText, "Dynamic.Global.Choice.Space", FormatGlobalBytes(bytes));
        else
            SetText(GlobalOutputSpaceText, "Dynamic.Global.Choice.SpaceUnknown");
    }

    private void ShowGlobalBackupDetails(GlobalEdlBackupSet set, IReadOnlyList<GlobalEdlPartitionChoice> choices)
    {
        var issues = set.CaptureIssues;
        var omittedRoles = issues.Select(issue => issue.Role).ToHashSet(StringComparer.Ordinal);
        var byRole = choices.ToDictionary(choice => choice.Role, StringComparer.Ordinal);
        string DescribeIssue(GlobalEdlCaptureIssue issue) => byRole.TryGetValue(issue.Role, out var choice)
            ? FormatGlobalPartition(choice)
            : $"LUN {issue.Lun} · {issue.PartitionName ?? issue.Role}";
        GlobalSavedPartitionText.Text = string.Join(Environment.NewLine, choices
            .Where(choice => !omittedRoles.Contains(choice.Role)).Select(FormatGlobalPartition));
        GlobalSkippedPartitionText.Text = string.Join(Environment.NewLine, issues
            .Where(issue => issue.Code == "not-selected").Select(DescribeIssue));
        GlobalFailedPartitionText.Text = string.Join(Environment.NewLine, issues
            .Where(issue => issue.Code is not ("not-selected" or "gpt-unavailable")).Select(DescribeIssue));
        GlobalSkippedPartitions.Visibility = ShowWhen(GlobalSkippedPartitionText.Text.Length != 0);
        GlobalFailedPartitions.Visibility = ShowWhen(GlobalFailedPartitionText.Text.Length != 0);
        GlobalCaptureDetails.Visibility = Visibility.Visible;
        foreach (TextBlock previous in GlobalReasons.Children)
            _localizedProperties.Remove((previous, "Text"));
        GlobalReasons.Children.Clear();
        foreach (var (lun, source) in set.GptSources.Where(item => item.Value != GlobalEdlGptSource.MatchingPair))
        {
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap };
            string key = source switch
            {
                GlobalEdlGptSource.PrimaryOnly => "Dynamic.Global.Gpt.PrimaryOnly",
                GlobalEdlGptSource.BackupOnly => "Dynamic.Global.Gpt.BackupOnly",
                GlobalEdlGptSource.AgreedEntries => "Dynamic.Global.Gpt.AgreedEntries",
                _ => "Dynamic.Global.Gpt.Unavailable",
            };
            SetText(line, key, lun);
            line.SetResourceReference(ForegroundProperty, "InkBrush");
            GlobalReasons.Children.Add(line);
        }
        foreach (string code in set.RestoreLimitations)
        {
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap };
            line.SetResourceReference(TextBlock.TextProperty, GlobalRestoreLimitationKey(code));
            line.SetResourceReference(ForegroundProperty, "InkBrush");
            GlobalReasons.Children.Add(line);
        }
    }

    private static string GlobalRestoreLimitationKey(string code) => code switch
    {
        "non-stock-layout" => "Static.Global.Reason.Layout",
        "incomplete-partition-coverage" => "Static.Global.Reason.Coverage",
        "incomplete-gpt" => "Static.Global.Reason.Gpt",
        "ota-state-unconfirmed" => "Static.Global.Reason.Ota",
        "model-restore-unavailable" => "Static.Global.Reason.Model",
        "capture-read-failure" => "Static.Global.Reason.ReadFailure",
        _ => "Static.Global.Reason.Other",
    };
}
