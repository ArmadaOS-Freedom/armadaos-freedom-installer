using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FreedomInstaller.App;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed class SourceWiringTests
{
    private static string ReadEmbedded(string logicalName)
    {
        Assembly asm = typeof(SourceWiringTests).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(logicalName);
        Assert.True(stream is not null, $"Missing embedded resource {logicalName}");
        using var reader = new StreamReader(stream!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string SliceMethod(string source, string signature, string nextSignature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing method signature: {signature}");
        int end = source.IndexOf(nextSignature, start + signature.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing next method signature: {nextSignature}");
        return source.Substring(start, end - start);
    }

    [Fact]
    public void RefreshActions_DoesNotGateSupportButtonsOnBusy()
    {
        string source = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml.cs");

        Assert.DoesNotContain("SupportProjectButton.IsEnabled = !_busy", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SupportBackButton.IsEnabled = !_busy", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SupportHandlers_UseOnlySupportVisibilityGuardsAndApplyFunctionView()
    {
        string support = ReadEmbedded("FreedomInstaller.Tests.MainWindow.Support.cs");

        string show = SliceMethod(support, "private void OnShowSupport(", "private void OnCloseSupport(");
        Assert.Contains("_closed || _showingSupport", show, StringComparison.Ordinal);
        Assert.DoesNotContain("_busy", show, StringComparison.Ordinal);
        Assert.Contains("_showingSupport = true;", show, StringComparison.Ordinal);
        Assert.Contains("ApplyFunctionView();", show, StringComparison.Ordinal);

        string close = SliceMethod(support, "private void OnCloseSupport(", "private void OnOpenAboutRepository(");
        Assert.DoesNotContain("_busy", close, StringComparison.Ordinal);
        Assert.Contains("_showingSupport = false;", close, StringComparison.Ordinal);
        Assert.Contains("ApplyFunctionView();", close, StringComparison.Ordinal);
    }

    [Fact]
    public void Diagnostics_PrefersSupportPresentationWithoutClearingFlagsAndRestoresSupport()
    {
        string views = ReadEmbedded("FreedomInstaller.Tests.MainWindow.Functions.cs");

        Assert.Contains(
            "DiagnosticExportPage.Visibility = (_showingDiagnostics && !_showingSupport) ? Visibility.Visible : Visibility.Collapsed;",
            views, StringComparison.Ordinal);

        string diagnostics = ReadEmbedded("FreedomInstaller.Tests.MainWindow.Diagnostics.cs");

        string export = SliceMethod(diagnostics, "private void OnExportDiagnostics(", "private void ShowDiagnosticPage(");
        Assert.Contains("_returnToSupportAfterDiagnostics = _showingSupport;", export, StringComparison.Ordinal);
        Assert.Contains("_showingSupport = false;", export, StringComparison.Ordinal);
        Assert.Contains("ShowDiagnosticPage();", export, StringComparison.Ordinal);

        int captureIdx = export.IndexOf("_returnToSupportAfterDiagnostics = _showingSupport;", StringComparison.Ordinal);
        int clearIdx = captureIdx >= 0 ? export.IndexOf("_showingSupport = false;", captureIdx + "_returnToSupportAfterDiagnostics = _showingSupport;".Length, StringComparison.Ordinal) : -1;
        int showIdx = export.IndexOf("ShowDiagnosticPage();", StringComparison.Ordinal);
        Assert.True(captureIdx >= 0 && clearIdx > captureIdx && showIdx > clearIdx,
            "Expected capture, then clear, then ShowDiagnosticPage();");
        Assert.DoesNotContain("_showingDiagnostics = true;", export, StringComparison.Ordinal);

        string closeDiag = SliceMethod(diagnostics, "private void OnCloseDiagnosticPage(", "private void OnChooseDiagnosticDestination(");
        Assert.Contains("if (_diagnosticExporting) return;", closeDiag, StringComparison.Ordinal);
        Assert.Contains("_showingDiagnostics = false;", closeDiag, StringComparison.Ordinal);
        Assert.Contains("_showingSupport = _returnToSupportAfterDiagnostics;", closeDiag, StringComparison.Ordinal);
    }

    [Fact]
    public void Diagnostics_DefaultsAvailableBootAttachmentsToCheckedAndHonorsExportSelection()
    {
        string diagnostics = ReadEmbedded("FreedomInstaller.Tests.MainWindow.Diagnostics.cs");
        string page = SliceMethod(diagnostics, "private void ShowDiagnosticPage(", "private void OnOpenDiagnosticIssues(");
        Assert.Contains("DiagnosticIncludeAblBox.IsChecked = _diagnosticAblAvailable;", page, StringComparison.Ordinal);
        Assert.Contains("DiagnosticIncludeLargeBootBox.IsChecked = _diagnosticBootAvailable;", page, StringComparison.Ordinal);

        string confirm = SliceMethod(diagnostics, "private async void OnConfirmDiagnosticExport(", "private string BuildUiLogFallback(");
        Assert.Contains("HasAblBootRole(bootFiles) && DiagnosticIncludeAblBox?.IsChecked == true", confirm, StringComparison.Ordinal);
        Assert.Contains("HasBootRole(bootFiles) && DiagnosticIncludeLargeBootBox?.IsChecked == true", confirm, StringComparison.Ordinal);
    }

    [Fact]
    public void InternalInstallPreparationFailure_PassesPageMessageToBannerAndKeepsDiagnosticDetail()
    {
        string capacity = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Capacity.cs");
        string prepare = SliceMethod(capacity, "private async Task PrepareInternalInstallConfirmationAsync()", "private void RenderInternalInstallPreparedSummary(");

        // WPF cannot be started by the cross-platform Core suite. Pin this call boundary so
        // passing exception.Message back through the generic classifier cannot regress the banner.
        Match report = Regex.Match(prepare,
            @"SetInternalInstallConfirmStatus\((?<message>\w+)\);(?:(?!RecordDiagnosticFailure).)*RecordDiagnosticFailure\(\s*M\(""Dynamic\.Diagnostics\.Stage\.Prepare""\),\s*(?<detail>[^,;]+),\s*\k<message>\s*\);",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);

        Assert.True(report.Success, "The preparation page and failure banner must use the same localized reason.");
        Assert.Contains("DescribeFailure(exception)", report.Groups["detail"].Value, StringComparison.Ordinal);

        string diagnostics = ReadEmbedded("FreedomInstaller.Tests.MainWindow.Diagnostics.cs");
        Assert.Matches(
            @"SetText\(DiagnosticFailureText,\s*""Dynamic\.Diagnostics\.Failure"",\s*stage,\s*displayDetail\);",
            diagnostics);
    }

    [Fact]
    public void MacInternalInstall_UsesSharedFailureReasonAndConfirmsTheActualErasePlan()
    {
        string install = ReadEmbedded("FreedomInstaller.Tests.Mac.MainWindow.Install.cs");
        Assert.Matches(
            @"var (?<reason>\w+) = UiText\.InternalInstallPreparationFailure\(exception, check\.FastbootLockState\);\s*SetText\(InternalInstallCapacityStatusText, \k<reason>\);",
            install);
        Assert.Contains("var preserveAndroid = prepared.AndroidDataErase == false;", install, StringComparison.Ordinal);
        Assert.Matches(
            @"T\(prepared\.AndroidDataErase == false\s*\? ""Dynamic\.InternalInstall\.Execution\.Dialog\.Body\.PreserveAndroid""\s*: ""Dynamic\.InternalInstall\.Execution\.Dialog\.Body""",
            install);
    }

    // ---------------------------------------------------------------- first-install UI wiring

    private static string Slice(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker: {endMarker} after {startMarker}");
        return source.Substring(start, end - start);
    }

    [Fact]
    public void InternalInstallPackageImport_OwnsAProgressBarBetweenStatusTextAndCapacityCard()
    {
        string xaml = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml");

        // The import progress bar must sit directly after the package status text and before the capacity card.
        int status = xaml.IndexOf("x:Name=\"InternalInstallPackageStatusText\"", StringComparison.Ordinal);
        int importBar = xaml.IndexOf("x:Name=\"InternalInstallPackageImportProgressBar\"", StringComparison.Ordinal);
        int card = xaml.IndexOf("Text=\"{DynamicResource Static.InternalInstall.Capacity.CardTitle}\"", StringComparison.Ordinal);
        Assert.True(status >= 0 && importBar > status && card > importBar,
            "InternalInstallPackageImportProgressBar must follow InternalInstallPackageStatusText and precede the capacity card.");

        // It starts hidden; only a real import shows it.
        string bar = Slice(xaml, "x:Name=\"InternalInstallPackageImportProgressBar\"", "/>");
        Assert.Contains("Visibility=\"Collapsed\"", bar, StringComparison.Ordinal);

        // Only the import may drive this bar; nothing else references it.
        string capacity = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Capacity.cs");
        Assert.True(
            CountOccurrences(capacity, "InternalInstallPackageImportProgressBar") == 2,
            "Only the import start/stop may touch the import bar.");

        // The import must no longer light the capacity / confirm preparation bars; it drives its own bar.
        string import = Slice(
            capacity,
            "private async Task ImportInternalInstallPackageAsync(CancellationToken token)",
            "private void RenderInternalInstallPackageValidation(");
        Assert.DoesNotContain("SetInternalInstallConfirmProgressIndeterminate(true)", import, StringComparison.Ordinal);
        Assert.Contains("SetInternalInstallPackageImportProgress(true);", import, StringComparison.Ordinal);
        // Every exit path (success, failure, cancellation) collapses it again from the finally block.
        Assert.Contains("SetInternalInstallPackageImportProgress(false);", import, StringComparison.Ordinal);

        // The helper is the only place that touches the import bar, and it never touches the prepare bars.
        string importProgress = Slice(
            capacity,
            "private void SetInternalInstallPackageImportProgress(bool running)",
            "running ? Visibility.Visible : Visibility.Collapsed;");
        Assert.Contains("InternalInstallPackageImportProgressBar.IsIndeterminate = running;", importProgress, StringComparison.Ordinal);
        Assert.Contains("InternalInstallPackageImportProgressBar.Visibility =", importProgress, StringComparison.Ordinal);
        Assert.DoesNotContain("InternalInstallConfirmProgressBar", importProgress, StringComparison.Ordinal);
        Assert.DoesNotContain("InternalInstallCapacityPreparationProgressBar", importProgress, StringComparison.Ordinal);

        // Prepare keeps the real host-side indicator on the capacity page.
        string prepare = Slice(
            capacity,
            "private async Task PrepareInternalInstallConfirmationAsync()",
            "private void RenderInternalInstallPreparedSummary(");
        Assert.Contains("SetInternalInstallConfirmProgressIndeterminate(true);", prepare, StringComparison.Ordinal);
    }

    [Fact]
    public void InternalInstallAutomaticBackupPanel_ExposesARealActionButtonThatReusesTheBackupPipeline()
    {
        string xaml = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml");
        string backup = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Backup.cs");

        // A real clickable button lives inside the automatic backup panel, wired to the automatic handler.
        string panel = Slice(xaml, "x:Name=\"InternalInstallAutomaticBackupPanel\"", "</Border>");
        Assert.Contains("x:Name=\"InternalInstallAutomaticBackupActionButton\"", panel, StringComparison.Ordinal);
        Assert.Matches(@"Click=""(\w+)""", panel);
        string actionButton = Slice(xaml, "x:Name=\"InternalInstallAutomaticBackupActionButton\"", "/>");
        Assert.Contains("Click=\"OnInternalInstallAutomaticBackupAction\"", actionButton, StringComparison.Ordinal);

        // The handler waits on the same real backup pipeline and then navigates to the capacity step.
        string action = Slice(
            backup,
            "private async void OnInternalInstallAutomaticBackupAction(object sender, RoutedEventArgs e)",
            "private void RefreshInternalInstallAutomaticBackupAction()");
        Assert.Contains("await BackupInternalInstallCoreAsync();", action, StringComparison.Ordinal);
        Assert.Contains("NavigateInternalInstallStep(2);", action, StringComparison.Ordinal);

        // The failure note is a dedicated helper: the automatic branch points at its visible retry button,
        // while the shared / interactive page keeps its original wording.
        string failureNote = Slice(
            backup,
            "private UiMessage InternalInstallBackupFailureNote(bool internalAutoBranch, bool useExisting)",
            "private void SetInternalInstallBackupProgressIndeterminate(bool indeterminate, double value = 0d)");
        Assert.Contains("\"Dynamic.InternalInstall.Backup.AutomaticFailedNote\"", failureNote, StringComparison.Ordinal);
        Assert.Contains("\"Dynamic.InternalInstall.Backup.ExistingFailedNote\"", failureNote, StringComparison.Ordinal);
        Assert.Contains("\"Dynamic.InternalInstall.Backup.FailedNote\"", failureNote, StringComparison.Ordinal);
        Assert.Contains("if (internalAutoBranch)", failureNote, StringComparison.Ordinal);

        string attempt = Slice(backup, "_internalInstallAutomaticBackupAttempted = true;", "parentPath = TemporaryWorkRoot;");
        Assert.Contains("RefreshInternalInstallAutomaticBackupAction();", attempt, StringComparison.Ordinal);

        // The step-0 OnNext path still waits for the same real backup; no second pipeline is introduced.
        string window = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml.cs");
        Assert.Contains("await BackupInternalInstallCoreAsync();", window, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(window, "await BackupInternalInstallCoreAsync();"));
    }

    [Fact]
    public void InternalInstallCapacity_ShowsARatioBarDrivenByTheRealPlan()
    {
        string xaml = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml");
        string capacity = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Capacity.cs");

        // The ratio bar sits above the slider inside the capacity card.
        int ratio = xaml.IndexOf("x:Name=\"InternalInstallCapacityRatioBar\"", StringComparison.Ordinal);
        int slider = xaml.IndexOf("x:Name=\"InternalInstallCapacitySlider\"", StringComparison.Ordinal);
        Assert.True(ratio >= 0 && slider > ratio, "The ratio bar must precede the capacity slider.");

        // Left Android, right Linux, using the existing theme brushes rather than hard-coded colours.
        string bar = Slice(xaml, "x:Name=\"InternalInstallCapacityRatioBar\"", "</Grid>");
        Assert.Contains("x:Name=\"InternalInstallCapacityRatioAndroidColumn\"", bar, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"InternalInstallCapacityRatioLinuxColumn\"", bar, StringComparison.Ordinal);
        int androidColumn = bar.IndexOf("x:Name=\"InternalInstallCapacityRatioAndroidColumn\"", StringComparison.Ordinal);
        int linuxColumn = bar.IndexOf("x:Name=\"InternalInstallCapacityRatioLinuxColumn\"", StringComparison.Ordinal);
        Assert.True(androidColumn < linuxColumn, "Android is the left segment, Linux the right one.");
        Assert.Contains("{DynamicResource AccentBrush}", bar, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource LinuxSegmentBrush}", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("#8FB6D2", bar, StringComparison.Ordinal);

        // The bar starts collapsed: only a real plan may show it, so no 1:1 placeholder is ever mistaken for a ratio.
        string barTag = Slice(xaml, "x:Name=\"InternalInstallCapacityRatioBar\"", ">");
        Assert.Contains("Visibility=\"Collapsed\"", barTag, StringComparison.Ordinal);

        // ApplyInternalInstallCapacityPlan feeds the bar from the real plan bytes.
        string apply = Slice(capacity, "private bool ApplyInternalInstallCapacityPlan(long androidGiB)", "private void DisableInternalInstallCapacitySlider(");
        Assert.Contains("plan.AndroidBytes", apply, StringComparison.Ordinal);
        Assert.Contains("plan.LinuxBytes", apply, StringComparison.Ordinal);
        Assert.Contains("InternalInstallCapacityRatioAndroidColumn.Width", apply, StringComparison.Ordinal);
        Assert.Contains("InternalInstallCapacityRatioLinuxColumn.Width", apply, StringComparison.Ordinal);

        // Only the renderer that received real plan bytes makes the bar visible.
        string render = Slice(
            capacity,
            "private void RenderInternalInstallCapacityRatio(long androidBytes, long linuxBytes)",
            "private void ResetInternalInstallCapacityRatio()");
        Assert.Contains("InternalInstallCapacityRatioBar.Visibility = Visibility.Visible;", render, StringComparison.Ordinal);
        foreach (string system in new[] { "Android", "Linux" })
        {
            Match label = Regex.Match(render,
                $$"""SetText\(\s*InternalInstallCapacityRatio{{system}}Text,\s*"([^"]+)",\s*FormatBytes\({{system.ToLowerInvariant()}}Bytes\)\s*\)""");
            Assert.True(label.Success, $"Missing {system} capacity label");
            var message = new UiMessage(label.Groups[1].Value, "100.5 GiB");
            Assert.Equal("100.5 GiB", new UiText(UiText.ChineseLanguage).FormatForDisplay(message));
            Assert.Equal("100.5 GiB", new UiText(UiText.EnglishLanguage).FormatForDisplay(message));
        }

        // A waiting / invalid state collapses the bar again instead of showing an equal-width placeholder.
        string invalidate = Slice(capacity, "private void InvalidateInternalInstallAllocation(bool clearPackage)", "private void ReleaseInternalInstallPackage()");
        Assert.Contains("ResetInternalInstallCapacityRatio()", invalidate, StringComparison.Ordinal);
        string reset = Slice(
            capacity,
            "private void ResetInternalInstallCapacityRatio()",
            "private void DisableInternalInstallCapacitySlider(");
        Assert.Contains("InternalInstallCapacityRatioBar.Visibility = Visibility.Collapsed;", reset, StringComparison.Ordinal);

        string changed = Slice(capacity, "private void OnInternalInstallCapacityChanged(", "private void OnInternalInstallCapacityDragCompleted(");
        Assert.DoesNotMatch(@"\.Value\s*=", changed);
        Assert.DoesNotContain("SnapAndroidGiBToRecommendation", changed, StringComparison.Ordinal);
        Assert.Contains("ApplyInternalInstallCapacityPlan(value);", changed, StringComparison.Ordinal);

        string sliderTag = Slice(xaml, "x:Name=\"InternalInstallCapacitySlider\"", "/>");
        Assert.Contains("Thumb.DragCompleted=\"OnInternalInstallCapacityDragCompleted\"", sliderTag, StringComparison.Ordinal);
        string completed = Slice(capacity, "private void OnInternalInstallCapacityDragCompleted(", "private bool ApplyInternalInstallCapacityPlan(");
        Assert.Contains("e.Canceled", completed, StringComparison.Ordinal);
        Assert.Contains("InternalPartitionPlanner.SnapAndroidGiBToRecommendation(", completed, StringComparison.Ordinal);
        Assert.Contains("slider.Value = snapped;", completed, StringComparison.Ordinal);
    }

    [Fact]
    public void InternalInstallExitPanel_LivesInTheSidebarAndStaysVisibleButDisabledDuringExecution()
    {
        string xaml = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml");
        string exit = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Exit.cs");

        // The shared exit panel is a child of the sidebar border, below the navigation steps.
        string sidebar = Slice(xaml, "x:Name=\"WorkflowSidebar\"", "<!-- 页内内容（向导本体）");
        Assert.Contains("x:Name=\"InternalInstallExitMaintenancePanel\"", sidebar, StringComparison.Ordinal);
        int nav = sidebar.LastIndexOf("x:Name=\"AuxiliaryWorkflowStepNav\"", StringComparison.Ordinal);
        int panel = sidebar.IndexOf("x:Name=\"InternalInstallExitMaintenancePanel\"", StringComparison.Ordinal);
        Assert.True(nav >= 0 && panel > nav, "The exit panel must sit below the navigation steps.");
        Assert.Matches(@"x:Name=""InternalInstallExitMaintenancePanel""[^>]*Visibility=""Collapsed""", sidebar);

        // Once writing has started the panel stays visible but its button is disabled: never a mid-write reset.
        // Only a genuinely completed execution may hide it again (that nested branch is excluded from this slice).
        string refresh = Slice(exit, "private void RefreshInternalInstallExitActions()", "private void SetInternalInstallExitStatus(");
        string inProgress = Slice(
            refresh,
            "if (HasInternalInstallExecutionStarted)",
            "live ? Visibility.Visible : Visibility.Collapsed;");
        Assert.Contains("IsCompletedInternalInstallExecution", inProgress, StringComparison.Ordinal);
        Assert.Contains("InternalInstallExitMaintenancePanel.Visibility = Visibility.Collapsed;", inProgress, StringComparison.Ordinal);

        string writing = Slice(
            refresh,
            "InternalInstallExitMaintenancePanel.Visibility = Visibility.Visible;",
            "live ? Visibility.Visible : Visibility.Collapsed;");
        Assert.DoesNotContain("Visibility.Collapsed", writing, StringComparison.Ordinal);
        Assert.Contains("InternalInstallExitMaintenanceButton.IsEnabled = false;", writing, StringComparison.Ordinal);
        Assert.Contains("Dynamic.InternalInstall.Exit.BlockedDuringExecution", writing, StringComparison.Ordinal);
        Assert.Contains("UiText.InternalInstallExitRequiresCloseGuidance", writing, StringComparison.Ordinal);
        Assert.Contains("Dynamic.InternalInstall.Exit.TerminatedAfterWrite", writing, StringComparison.Ordinal);
    }

    [Fact]
    public void FirstInstallPcRecoveryFallback_ExplainsReadOnlySelectionBeforePicker()
    {
        string backup = ReadEmbedded("FreedomInstaller.Tests.MainWindow.InternalInstall.Backup.cs");
        string fallback = Slice(
            backup,
            "ChooseRecoveryFromPcAsync(",
            "var resolved = UninstallBackupDirectorySelection.Resolve");

        int explanation = fallback.IndexOf(
            "ConfirmInternalInstallBackupFolderSelection(\"Dynamic.RecoverySource.PickOriginalExplain\")",
            StringComparison.Ordinal);
        int picker = fallback.IndexOf(
            "PickExistingDirectory(null, \"Dynamic.RecoverySource.PickOriginal\")",
            StringComparison.Ordinal);
        Assert.True(explanation >= 0 && picker > explanation,
            "The read-only explanation must precede the existing-backup picker.");
    }

    [Fact]
    public void InternalInstallExitButton_WrapsItsLocalizedText()
    {
        string xaml = ReadEmbedded("FreedomInstaller.Tests.MainWindow.xaml");
        string button = Slice(
            xaml,
            "<Button x:Name=\"InternalInstallExitMaintenanceButton\"",
            "</Button>");

        Assert.Contains("<Button.ContentTemplate>", button, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding}\"", button, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"Wrap\"", button, StringComparison.Ordinal);
        Assert.Contains("TextAlignment=\"Center\"", button, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
