using System.Text.Json;
using FreedomInstaller.App;
using FreedomInstaller.Core;
using Xunit;

namespace FreedomInstaller.Core.Tests;

/// <summary>
/// Regression for the pure receipt-classification gate <see cref="OfflineUpdateUiState"/>
/// (real helper compiled into this assembly via csproj link; no WPF, no string asserts on UI).
/// </summary>
public class OfflineUpdateUiStateTests
{
    private static JsonElement? Parse(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static JsonElement? Receipt(string? state, bool jobInterrupted = false, bool attentionRequired = false) =>
        state is null
            ? null
            : Parse($"{{\"state\":\"{state}\",\"jobInterrupted\":{JsonSerializer.Serialize(jobInterrupted)},\"attentionRequired\":{JsonSerializer.Serialize(attentionRequired)}}}");

    // ---------- State ----------

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"state\":5}")]
    [InlineData("{\"state\":\"\"}")]
    [InlineData("{\"result\":{\"state\":\"prepared\"}}")]
    [InlineData("[1,2,3]")]
    [InlineData("\"prepared\"")]
    public void State_NullOrMalformedReceipts_ReturnsNull(string? json)
    {
        Assert.Null(OfflineUpdateUiState.State(Parse(json)));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("awaiting_recovery_export")]
    [InlineData("executing")]
    [InlineData("failed")]
    public void State_KnownStates_ReturnsValue(string state)
    {
        Assert.Equal(state, OfflineUpdateUiState.State(Receipt(state)));
    }

    [Fact]
    public void FailureDetail_ReadsDeviceWorkerResultError()
    {
        var receipt = Parse(
            "{\"state\":\"failed\",\"result\":{\"state\":\"failed\",\"error\":\"payload checksum mismatch\"}}");

        Assert.Equal("payload checksum mismatch", OfflineUpdateUiState.FailureDetail(receipt));
    }

    // ---------- HasBlockingFlags ----------

    [Theory]
    [InlineData("{\"state\":\"failed\"}", true)]
    [InlineData("{\"state\":\"prepared\",\"jobInterrupted\":true}", true)]
    [InlineData("{\"state\":\"prepared\",\"attentionRequired\":true}", true)]
    [InlineData("{\"state\":\"prepared\",\"jobInterrupted\":false,\"attentionRequired\":false}", false)]
    [InlineData("{\"state\":\"prepared\",\"jobInterrupted\":\"yes\"}", false)]
    [InlineData("{}", false)]
    public void HasBlockingFlags_FlagCases(string json, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.HasBlockingFlags(Parse(json)));
    }

    [Fact]
    public void HasBlockingFlags_NullReceipt_IsNotBlocking()
    {
        Assert.False(OfflineUpdateUiState.HasBlockingFlags(null));
    }

    // ---------- CanPrepare ----------

    [Fact]
    public void CanPrepare_InitialNoSessions_NullReceipt_CanPrepare()
    {
        Assert.True(OfflineUpdateUiState.CanPrepare(null, hasMatchingSessions: false, hasSelectedSession: false));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"state\":\"prepared\"}")]
    [InlineData("{\"state\":5}")]
    [InlineData("{\"result\":{\"state\":\"prepared\"}}")]
    public void CanPrepare_NoSessions_ButNonNullReceipt_RequiresRefresh(string json)
    {
        Assert.False(OfflineUpdateUiState.CanPrepare(Parse(json), hasMatchingSessions: false, hasSelectedSession: false));
    }

    [Fact]
    public void CanPrepare_MatchingSessions_Unselected_Denied()
    {
        Assert.False(OfflineUpdateUiState.CanPrepare(null, hasMatchingSessions: true, hasSelectedSession: false));
        Assert.False(OfflineUpdateUiState.CanPrepare(Receipt("prepared"), hasMatchingSessions: true, hasSelectedSession: false));
    }

    [Theory]
    [InlineData("uploading")]
    [InlineData("uploaded")]
    [InlineData("prepare_queued")]
    [InlineData("preparing")]
    [InlineData("prepared")]
    public void CanPrepare_AllKnownResumablePrepareStates_Allowed(string state)
    {
        Assert.True(OfflineUpdateUiState.CanPrepare(Receipt(state), hasMatchingSessions: true, hasSelectedSession: true));
    }

    [Theory]
    [InlineData("execute_queued")]
    [InlineData("executing")]
    [InlineData("awaiting_reboot")]
    [InlineData("awaiting_recovery_export")]
    [InlineData("up_to_date")]
    [InlineData("failed")]
    public void CanPrepare_WriteDeniedStates_Denied(string state)
    {
        Assert.False(OfflineUpdateUiState.CanPrepare(Receipt(state), hasMatchingSessions: true, hasSelectedSession: true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void CanPrepare_InterruptedOrAttention_DeniedEvenForPrepared(bool jobInterrupted, bool attentionRequired)
    {
        var receipt = Receipt("prepared", jobInterrupted, attentionRequired);
        Assert.False(OfflineUpdateUiState.CanPrepare(receipt, hasMatchingSessions: true, hasSelectedSession: true));
    }

    // ---------- CanExecute ----------

    [Fact]
    public void CanExecute_PreparedReceipt_TrueOnlyWithSavedRecovery()
    {
        var receipt = Receipt("prepared");
        Assert.False(OfflineUpdateUiState.CanExecute(receipt, hasSavedRecovery: false, preflightPassed: true));
        Assert.True(OfflineUpdateUiState.CanExecute(receipt, hasSavedRecovery: true, preflightPassed: true));
    }

    [Theory]
    [InlineData("awaiting_recovery_export")]
    [InlineData("executing")]
    [InlineData("execute_queued")]
    [InlineData("awaiting_reboot")]
    [InlineData("up_to_date")]
    [InlineData("failed")]
    [InlineData("uploading")]
    public void CanExecute_NonPreparedStates_DeniedEvenWithSavedRecovery(string state)
    {
        Assert.False(OfflineUpdateUiState.CanExecute(Receipt(state), hasSavedRecovery: true, preflightPassed: true));
    }

    [Fact]
    public void CanExecute_TopPreparedWithResultAwaitingRecoveryExport_OnlyTopStateCounts()
    {
        // Only the top-level state drives the gate; a nested result must never enable execution.
        var nested = Parse("{\"state\":\"prepared\",\"result\":{\"state\":\"awaiting_recovery_export\"}}");
        Assert.True(OfflineUpdateUiState.CanExecute(nested, hasSavedRecovery: true, preflightPassed: true));
        Assert.False(OfflineUpdateUiState.CanExecute(nested, hasSavedRecovery: false, preflightPassed: true));

        var nestedOnly = Parse("{\"result\":{\"state\":\"prepared\"}}");
        Assert.False(OfflineUpdateUiState.CanExecute(nestedOnly, hasSavedRecovery: true, preflightPassed: true));
    }

    [Theory]
    [InlineData("{\"state\":\"prepared\",\"jobInterrupted\":true}")]
    [InlineData("{\"state\":\"prepared\",\"attentionRequired\":true}")]
    public void CanExecute_BlockingFlags_DeniedEvenForPrepared(string json)
    {
        Assert.False(OfflineUpdateUiState.CanExecute(Parse(json), hasSavedRecovery: true, preflightPassed: true));
    }

    [Fact]
    public void CanExecute_NullOrMalformedReceipt_Denied()
    {
        Assert.False(OfflineUpdateUiState.CanExecute(null, hasSavedRecovery: true, preflightPassed: true));
        Assert.False(OfflineUpdateUiState.CanExecute(Parse("{}"), hasSavedRecovery: true, preflightPassed: true));
        Assert.False(OfflineUpdateUiState.CanExecute(Parse("{\"state\":5}"), hasSavedRecovery: true, preflightPassed: true));
    }

    [Fact]
    public void TopExecutingWithNestedPrepared_And_TopPreparedWithNestedAwaitingRecoveryExport_GatesCorrectly()
    {
        var executingWithNestedPrepared = Parse("{\"state\":\"executing\",\"result\":{\"state\":\"prepared\"}}");
        Assert.Equal("executing", OfflineUpdateUiState.State(executingWithNestedPrepared));
        Assert.False(OfflineUpdateUiState.CanPrepare(executingWithNestedPrepared, hasMatchingSessions: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanExecute(executingWithNestedPrepared, hasSavedRecovery: true, preflightPassed: true));

        var preparedWithNestedExport = Parse("{\"state\":\"prepared\",\"result\":{\"state\":\"awaiting_recovery_export\"}}");
        Assert.True(OfflineUpdateUiState.CanPrepare(preparedWithNestedExport, hasMatchingSessions: true, hasSelectedSession: true));
    }

    [Fact]
    public void MatchingAndSelected_NoReceiptOrMalformedOrUnknownState_DeniesGates()
    {
        Assert.False(OfflineUpdateUiState.CanPrepare(null, hasMatchingSessions: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanExecute(null, hasSavedRecovery: true, preflightPassed: true));

        var malformedNonString = Parse("{\"state\":[\"prepared\"]}");
        Assert.False(OfflineUpdateUiState.CanPrepare(malformedNonString, hasMatchingSessions: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanExecute(malformedNonString, hasSavedRecovery: true, preflightPassed: true));

        var unknownState = Parse("{\"state\":\"unknown_custom_state\"}");
        Assert.False(OfflineUpdateUiState.CanPrepare(unknownState, hasMatchingSessions: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanExecute(unknownState, hasSavedRecovery: true, preflightPassed: true));
    }

    // ---------- Completion ----------

    private static JsonElement? CompletionReceipt(
        string state,
        bool restartEligible,
        string? restartState = null,
        string completionState = "awaiting_reboot",
        bool jobInterrupted = false)
    {
        string restart = restartState is null ? "null" : JsonSerializer.Serialize(restartState);
        return Parse(
            $"{{\"state\":\"{state}\",\"jobInterrupted\":{JsonSerializer.Serialize(jobInterrupted)}," +
            $"\"completion\":{{\"schemaVersion\":1,\"state\":\"{completionState}\"," +
            $"\"restartEligible\":{JsonSerializer.Serialize(restartEligible)}," +
            $"\"restartState\":{restart}}}}}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"state\":\"awaiting_reboot\"}")]
    [InlineData("{\"state\":\"awaiting_reboot\",\"completion\":null}")]
    [InlineData("{\"state\":\"awaiting_reboot\",\"completion\":[]}")]
    [InlineData("{\"state\":\"awaiting_reboot\",\"completion\":\"confirmed\"}")]
    public void Completion_NullOrMalformed_ReturnsNull(string? json)
    {
        Assert.Null(OfflineUpdateUiState.Completion(Parse(json)));
        Assert.Null(OfflineUpdateUiState.CompletionState(Parse(json)));
        Assert.Null(OfflineUpdateUiState.RestartState(Parse(json)));
        Assert.False(OfflineUpdateUiState.IsCompletionConfirmed(Parse(json)));
    }

    [Theory]
    [InlineData("unverified")]
    [InlineData("mismatch")]
    [InlineData("awaiting_reboot")]
    [InlineData("awaiting_confirmation")]
    [InlineData("finalizing")]
    [InlineData("confirmed")]
    [InlineData("rolled_back")]
    [InlineData("failed")]
    public void Completion_States_AreReadVerbatim(string state)
    {
        var receipt = CompletionReceipt("awaiting_reboot", restartEligible: false, completionState: state);
        Assert.Equal(state, OfflineUpdateUiState.CompletionState(receipt));
        Assert.Equal(state == "confirmed", OfflineUpdateUiState.IsCompletionConfirmed(receipt));
    }

    [Theory]
    [InlineData("dispatching")]
    [InlineData("dispatched")]
    [InlineData("uncertain")]
    [InlineData("failed")]
    public void Completion_RestartState_IsReadVerbatim(string state)
    {
        var receipt = CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: state);
        Assert.Equal(state, OfflineUpdateUiState.RestartState(receipt));
    }

    [Fact]
    public void CanRestartToVerify_EligibleAwaitingReboot_True()
    {
        var receipt = CompletionReceipt("awaiting_reboot", restartEligible: true);
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(receipt));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"state\":\"prepared\"}")]
    [InlineData("{\"state\":\"executing\"}")]
    [InlineData("{\"state\":\"failed\"}")]
    public void CanRestartToVerify_NullOrNonAwaitingReceipts_False(string? json)
    {
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(Parse(json)));
    }

    [Fact]
    public void CanRestartToVerify_RequiresCompletionBlock()
    {
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            Parse("{\"state\":\"awaiting_reboot\"}")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            Parse("{\"state\":\"awaiting_reboot\",\"completion\":{\"state\":\"awaiting_reboot\"}}")));
    }

    [Theory]
    [InlineData("awaiting_confirmation")]
    [InlineData("finalizing")]
    [InlineData("confirmed")]
    [InlineData("rolled_back")]
    [InlineData("failed")]
    [InlineData("mismatch")]
    [InlineData("unverified")]
    public void CanRestartToVerify_NonAwaitingCompletion_False(string completionState)
    {
        var receipt = CompletionReceipt("awaiting_reboot", restartEligible: true,
            completionState: completionState);
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(receipt));
    }

    [Fact]
    public void CanRestartToVerify_IneligibleOrInterruptedOrAlreadyDispatched_False()
    {
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: false)));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, jobInterrupted: true)));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "dispatching")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "dispatched")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "uncertain")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "pending")));
    }

    [Fact]
    public void CanRestartToVerify_OnlyAPreviouslyRejectedRequestMayBeRetried()
    {
        // A request the system explicitly rejected can be sent again by the
        // user; a pending or unknown request must never be re-issued.
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "failed")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "uncertain")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "dispatching")));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "dispatched")));
    }

    [Fact]
    public void CanRestartToVerify_RejectedRequestWithABlockingFlag_StaysBlocked()
    {
        // An explicit rejection alone may be retried after a fresh status read,
        // but a receipt that also reports an interrupted job must not: the
        // rejected-restart path shows the device message and drops its receipt,
        // so this gate must never offer the action from the same receipt.
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "failed")));

        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "failed", jobInterrupted: true)));
    }

    [Fact]
    public void CanRestartToVerify_AbsentOrNullRestartStateIsRetryable()
    {
        // The tablet omits restartState until it records a dispatch; an
        // explicit null is the same "never recorded" meaning.
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(
            Parse("{\"state\":\"awaiting_reboot\",\"completion\":{\"state\":\"awaiting_reboot\",\"restartEligible\":true}}")));
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(
            Parse("{\"state\":\"awaiting_reboot\",\"completion\":{\"state\":\"awaiting_reboot\"," +
                  "\"restartEligible\":true,\"restartState\":null}}")));
        Assert.True(OfflineUpdateUiState.CanRestartToVerify(
            CompletionReceipt("awaiting_reboot", restartEligible: true, restartState: "failed")));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\"pending\"")]
    [InlineData("\"FAILED\"")]
    public void CanRestartToVerify_MalformedOrUnknownRawRestartStateIsBlocked(string rawRestartState)
    {
        // Only the exact "failed" rejection may be retried. Another string,
        // an empty string or any malformed type could already have reached
        // the firmware, so the gate must not fall back to "absent".
        var receipt = Parse(
            "{\"state\":\"awaiting_reboot\",\"completion\":{\"state\":\"awaiting_reboot\"," +
            "\"restartEligible\":true,\"restartState\":" + rawRestartState + "}}");

        Assert.False(OfflineUpdateUiState.CanRestartToVerify(receipt));
    }

    [Fact]
    public void CanRestartToVerify_NonBooleanEligibility_False()
    {
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(
            Parse("{\"state\":\"awaiting_reboot\",\"completion\":{\"state\":\"awaiting_reboot\",\"restartEligible\":\"true\"}}")));
    }

    // ---------- Session-only refresh gates ----------

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void CanRefreshStatus_NeedsOnlyTheConnectionAndASelectedSession(
        bool connected, bool hasSelectedSession, bool expected)
    {
        // A saved result can be read after an app restart without importing or
        // re-validating the package.
        Assert.Equal(expected, OfflineUpdateUiState.CanRefreshStatus(connected, hasSelectedSession));
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, false)]
    public void CanMutateSession_StillRequiresTheValidatedPackage(
        bool connected, bool imported, bool hasSelectedSession, bool expected)
    {
        Assert.Equal(expected,
            OfflineUpdateUiState.CanMutateSession(connected, imported, hasSelectedSession));
    }

    // ---------- Preflight retry after a failed validation (no session yet) ----------

    [Fact]
    public void FailedPreflightWithNoSession_KeepsTheImportedPackageRefreshable()
    {
        // Validation imports the package before the read-only preflight runs,
        // so a failure leaves a valid package and no session at all. Refreshing
        // must be able to retry that read-only step from the same package
        // instead of demanding a session that does not exist yet.
        Assert.True(OfflineUpdateUiState.CanRetryPreflightWithoutSession(
            connected: true, imported: true, hasSavedSessions: false));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    public void CanRetryPreflightWithoutSession_NeedsTheConnectionAndTheValidatedPackage(
        bool connected, bool imported, bool hasSavedSessions, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.CanRetryPreflightWithoutSession(
            connected, imported, hasSavedSessions));
    }

    [Fact]
    public void SavedSessionStatusRead_IsUnchangedByThePreflightRetry()
    {
        // A saved session's status is still read with only the connection and
        // a selection, and never with the retry gate standing in for it.
        Assert.True(OfflineUpdateUiState.CanRefreshStatus(connected: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanRefreshStatus(connected: true, hasSelectedSession: false));
        Assert.False(OfflineUpdateUiState.CanRefreshStatus(connected: false, hasSelectedSession: true));

        // Sessions exist but none is selected: the saved status read needs the
        // choice, and the retry must not silently pick one.
        Assert.False(OfflineUpdateUiState.CanRetryPreflightWithoutSession(
            connected: true, imported: true, hasSavedSessions: true));
    }

    [Fact]
    public void SuccessfulRetry_OnlyUnlocksPreparation_ExecutionStillNeedsRecovery()
    {
        // The retry exchange itself is read-only and enables nothing. Only the
        // pass it records unlocks preparation, and execution still needs the
        // prepared receipt with the saved recovery bundle.
        Assert.True(OfflineUpdateUiState.CanRetryPreflightWithoutSession(true, true, hasSavedSessions: false));

        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: false, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));
        Assert.True(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));

        Assert.False(OfflineUpdateUiState.CanExecute(
            Receipt("prepared"), hasSavedRecovery: false, preflightPassed: true));
        Assert.True(OfflineUpdateUiState.CanExecute(
            Receipt("prepared"), hasSavedRecovery: true, preflightPassed: true));
    }

    // ---------- Combined prepare gate (exactly what the button uses) ----------

    [Fact]
    public void CanPrepareSession_FirstUpgrade_NeedsConnectionPackageAndPreflight()
    {
        // A tablet that has never been upgraded has no saved session and no
        // receipt yet; preparing is what creates the first session. Requiring a
        // selection here would disable Prepare forever on the first upgrade.
        // The read-only preflight pass is still required.
        Assert.True(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));

        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: false, imported: true, preflightPassed: true, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: false, preflightPassed: true, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));
    }

    [Fact]
    public void CanPrepareSession_ExistingSessionsWithoutSelection_AreAmbiguousAndBlocked()
    {
        // More than one saved session and no choice made: preparing could
        // target the wrong transaction, so the button stays disabled until the
        // user selects one.
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{\"state\":\"uploaded\"}"),
            hasMatchingSessions: true, hasSelectedSession: false));

        Assert.True(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{\"state\":\"uploaded\"}"),
            hasMatchingSessions: true, hasSelectedSession: true));
        Assert.True(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{\"state\":\"prepare_queued\"}"),
            hasMatchingSessions: true, hasSelectedSession: true));
    }

    [Fact]
    public void CanPrepareSession_CompletedOrMalformedReceipt_IsBlocked()
    {
        // A finished upgrade is not preparable again.
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{\"state\":\"awaiting_reboot\"}"),
            hasMatchingSessions: false, hasSelectedSession: false));
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{\"state\":\"failed\"}"),
            hasMatchingSessions: false, hasSelectedSession: false));

        // A receipt nobody can interpret must be refreshed, not treated as
        // "no session yet".
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("{}"),
            hasMatchingSessions: false, hasSelectedSession: false));
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: Parse("[]"),
            hasMatchingSessions: false, hasSelectedSession: false));
    }

    [Theory]
    [InlineData("{\"bootContext\":\"legacy-controller\",\"actualSlot\":null,\"inactiveSlot\":null,\"selectedSlot\":\"b\"}", true)]
    [InlineData("{\"bootContext\":\"legacy-controller\",\"actualSlot\":\"a\",\"inactiveSlot\":\"b\",\"selectedSlot\":\"b\"}", false)]
    [InlineData("{\"actualSlot\":\"a\",\"inactiveSlot\":\"b\"}", false)]
    [InlineData("{\"bootContext\":\"legacy-controller\",\"actualSlot\":null,\"inactiveSlot\":null}", false)]
    public void LegacyController_RequiresTheExactNullSlotShape(string json, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.IsLegacyController(Parse(json)!.Value));
    }

    [Theory]
    [InlineData("0.8.0", true)]
    [InlineData("0.8.1", true)]
    [InlineData("0.7.9", false)]
    [InlineData("not-a-version", false)]
    public void UpdaterVersion_ComparisonIsHonest(string version, bool expected)
    {
        var info = Parse("{\"updaterVersion\":\"" + version + "\"}")!.Value;
        Assert.Equal(expected, OfflineUpdateUiState.IsUpdaterVersionAtLeast(info, "0.8.0"));
    }

    // ---------- Runtime capability gate ----------

    [Fact]
    public void PreflightSessionCapability_AdvertisedByTheUpdater_IsAccepted()
    {
        var info = Parse("{\"updaterVersion\":\"0.8.0\",\"capabilities\":[\"preflight-session-v1\"]}")!.Value;
        Assert.True(OfflineUpdateUiState.SupportsPreflightSession(info));

        // Unknown future capabilities are ignored rather than rejected.
        var withExtras = Parse("{\"capabilities\":[\"something-new\",\"preflight-session-v1\"]}")!.Value;
        Assert.True(OfflineUpdateUiState.SupportsPreflightSession(withExtras));
    }

    [Fact]
    public void SameVersionWithoutTheCapability_IsRejectedEvenThoughTheVersionPasses()
    {
        // A 0.8 updater can lack the optional preflight session parameter, so
        // the version string alone must never be accepted as proof.
        var info = Parse("{\"updaterVersion\":\"0.8.0\"}")!.Value;
        Assert.True(OfflineUpdateUiState.IsUpdaterVersionAtLeast(info, "0.8.0"));
        Assert.False(OfflineUpdateUiState.SupportsPreflightSession(info));

        var differentCapability =
            Parse("{\"updaterVersion\":\"0.8.0\",\"capabilities\":[\"preflight-session-v2\"]}")!.Value;
        Assert.False(OfflineUpdateUiState.SupportsPreflightSession(differentCapability));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"capabilities\":[]}")]
    [InlineData("{\"capabilities\":null}")]
    [InlineData("{\"capabilities\":\"preflight-session-v1\"}")]
    [InlineData("{\"capabilities\":{\"preflight-session-v1\":true}}")]
    [InlineData("{\"capabilities\":[1]}")]
    [InlineData("{\"capabilities\":[null]}")]
    [InlineData("{\"capabilities\":[\"preflight-session-v1\",5]}")]
    [InlineData("{\"capabilities\":[\"preflight-session-v1 \"]}")]
    [InlineData("{\"capabilities\":[\"PREFLIGHT-SESSION-V1\"]}")]
    [InlineData("[]")]
    [InlineData("\"preflight-session-v1\"")]
    public void MissingOrMalformedCapabilityAdvertisement_IsRejected(string json)
    {
        Assert.False(OfflineUpdateUiState.SupportsPreflightSession(Parse(json)!.Value));
    }

    // ---------- Mutating boot policy gate ----------

    [Theory]
    [InlineData("{\"bootPolicy\":\"dual-boot-no-slot-control\"}", true)]
    [InlineData("{\"bootPolicy\":\"dual-boot-slot-control\"}", false)]
    [InlineData("{\"bootPolicy\":\"Dual-Boot-No-Slot-Control\"}", false)]
    [InlineData("{\"bootPolicy\":\"dual-boot-no-slot-control \"}", false)]
    [InlineData("{\"bootPolicy\":\"\"}", false)]
    [InlineData("{\"bootPolicy\":5}", false)]
    [InlineData("{\"bootPolicy\":null}", false)]
    [InlineData("{\"bootPolicy\":[\"dual-boot-no-slot-control\"]}", false)]
    [InlineData("{\"capabilities\":[\"preflight-session-v1\"]}", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    public void BootPolicy_RequiresTheExactNoSlotControlString(string json, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.SupportsNoSlotControlBootPolicy(Parse(json)!.Value));
    }

    // ---------- Read-only preflight gate ----------

    private const string ExactPreflight =
        "{\"schemaVersion\":1," +
        "\"phase\":\"preflight_passed\"," +
        "\"bootWriteState\":\"not_started\"," +
        "\"model\":\"TB323FU\"," +
        "\"bootContext\":\"uefi\"," +
        "\"actualSlot\":\"a\"," +
        "\"selectedSlot\":\"b\"," +
        "\"currentDeployment\":\"deployment-2026.11\"," +
        "\"recoveryPartUuid\":\"11111111-2222-3333-4444-555555555555\"," +
        "\"recoveryDescriptorVersion\":2," +
        "\"recoveryMigrationRequired\":false," +
        "\"channel\":\"stable\"}";

    [Fact]
    public void PreflightPassed_ExactSuccessSchema_IsARecordedPass()
    {
        var preflight = Parse(ExactPreflight);

        Assert.True(OfflineUpdateUiState.PreflightPassed(preflight));
        Assert.Equal("deployment-2026.11", OfflineUpdateUiState.PreflightDeployment(preflight));
        Assert.Equal("preflight_passed", OfflineUpdateUiState.PreflightPhase(preflight));

        // The UI and the opt-in probe read one shared Core contract, so the
        // forwarding method can never drift into a looser check.
        Assert.True(OfflineUpdatePreflight.Passed(preflight));
        Assert.Equal(OfflineUpdatePreflight.Deployment(preflight), OfflineUpdateUiState.PreflightDeployment(preflight));
        Assert.Equal(OfflineUpdatePreflight.Phase(preflight), OfflineUpdateUiState.PreflightPhase(preflight));
        Assert.Equal("not_started", OfflineUpdatePreflight.BootWriteState(preflight));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("\"preflight_passed\"")]
    [InlineData("{}")]
    // A legacy success shape must never count as a pass.
    [InlineData("{\"deployment\":\"A\",\"state\":\"preflight_passed\"}")]
    [InlineData("{\"deployment\":\"A\",\"status\":\"preflight_passed\"}")]
    // Schema version is part of the contract.
    [InlineData("{\"schemaVersion\":2,\"phase\":\"preflight_passed\",\"bootWriteState\":\"not_started\"}")]
    [InlineData("{\"schemaVersion\":\"1\",\"phase\":\"preflight_passed\",\"bootWriteState\":\"not_started\"}")]
    // Both the phase and the no-write proof are required.
    [InlineData("{\"schemaVersion\":1,\"phase\":\"preflight_failed\",\"bootWriteState\":\"not_started\"}")]
    [InlineData("{\"schemaVersion\":1,\"phase\":\"preflight_passed\"}")]
    [InlineData("{\"schemaVersion\":1,\"phase\":\"preflight_passed\",\"bootWriteState\":\"started\"}")]
    public void PreflightPassed_MalformedOrForeignShapes_AreNotAPass(string? json)
    {
        Assert.False(OfflineUpdateUiState.PreflightPassed(Parse(json)));
        // The probe asks the same Core predicate; a device-side rejection is
        // never reported as ok.
        Assert.False(OfflineUpdatePreflight.Passed(Parse(json)));
    }

    [Fact]
    public void PreflightFields_UseCurrentDeploymentAndPhaseOnly()
    {
        var legacy = Parse("{\"deployment\":\"A\",\"state\":\"preflight_passed\",\"status\":\"preflight_passed\"}");
        Assert.Null(OfflineUpdateUiState.PreflightDeployment(legacy));
        Assert.Null(OfflineUpdateUiState.PreflightPhase(legacy));

        var wrongTypes = Parse("{\"currentDeployment\":5,\"phase\":true}");
        Assert.Null(OfflineUpdateUiState.PreflightDeployment(wrongTypes));
        Assert.Null(OfflineUpdateUiState.PreflightPhase(wrongTypes));
    }

    [Fact]
    public void CanPrepareSession_FailedOrResetPreflight_BlocksPrepare()
    {
        // A connection and a validated package are not enough: the preflight
        // pass is bound to this package/device and may have been reset.
        Assert.False(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: false, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));

        Assert.True(OfflineUpdateUiState.CanPrepareSession(
            connected: true, imported: true, preflightPassed: true, receipt: null,
            hasMatchingSessions: false, hasSelectedSession: false));
    }

    [Fact]
    public void CanExecute_WithoutPassedPreflight_BlocksExecution()
    {
        var prepared = Receipt("prepared");

        Assert.False(OfflineUpdateUiState.CanExecute(
            prepared, hasSavedRecovery: true, preflightPassed: false));
        Assert.True(OfflineUpdateUiState.CanExecute(
            prepared, hasSavedRecovery: true, preflightPassed: true));
    }

    // ---------- Recovery export routing (the Plan action) ----------

    [Fact]
    public void CanExportRecovery_PreparedReceiptWithMatchingMetadata_NeedsOnlyTheLocalBundle()
    {
        // The tablet finished preparing and the receipt carries the nested
        // export metadata Core SaveRecoveryAsync reads, so the Plan action must
        // reach the recovery export without another PrepareAsync.
        var receipt = PreparedExportReceipt();
        Assert.True(OfflineUpdateUiState.NeedsRecoveryExport(receipt));
        Assert.True(OfflineUpdateUiState.CanExportRecovery(receipt, hasSavedRecovery: false));

        // A verified acknowledgement is already held: exporting again is not
        // the remaining step, executing is.
        Assert.False(OfflineUpdateUiState.CanExportRecovery(receipt, hasSavedRecovery: true));
    }

    [Theory]
    [InlineData("uploading")]
    [InlineData("uploaded")]
    [InlineData("prepare_queued")]
    [InlineData("preparing")]
    [InlineData("execute_queued")]
    [InlineData("executing")]
    [InlineData("awaiting_reboot")]
    [InlineData("up_to_date")]
    [InlineData("failed")]
    [InlineData("unknown_custom_state")]
    // The device maps its nested export phase into top-level prepared, so the
    // raw worker state is never a session receipt.
    [InlineData("awaiting_recovery_export")]
    public void CanExportRecovery_NeverForOtherStates(string state)
    {
        Assert.False(OfflineUpdateUiState.NeedsRecoveryExport(Receipt(state)));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(Receipt(state), hasSavedRecovery: false));
    }

    [Fact]
    public void CanExportRecovery_BlockedOrMissingReceipt_IsDenied()
    {
        Assert.False(OfflineUpdateUiState.CanExportRecovery(null, hasSavedRecovery: false));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(Parse("{}"), hasSavedRecovery: false));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(Parse("{\"state\":5}"), hasSavedRecovery: false));
        Assert.False(OfflineUpdateUiState.NeedsRecoveryExport(Receipt("prepared", jobInterrupted: true)));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(
            Receipt("prepared", attentionRequired: true), hasSavedRecovery: false));
    }

    [Fact]
    public void CanExportRecovery_PreparedWithoutValidMetadata_IsRefused()
    {
        // Core would reject these before writing any bundle, so the Plan action
        // must not claim the export is available.
        var bare = Parse("{\"state\":\"prepared\"}");
        Assert.True(OfflineUpdateUiState.NeedsRecoveryExport(bare));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(bare, hasSavedRecovery: false));

        var partial = Parse("{\"state\":\"prepared\",\"result\":{" +
            "\"state\":\"awaiting_recovery_export\",\"transactionId\":\"" + TxId + "\"}}");
        Assert.False(OfflineUpdateUiState.CanExportRecovery(partial, hasSavedRecovery: false));

        var conflict = Parse("{\"state\":\"prepared\",\"result\":" + ExportBlock() +
            ",\"transaction\":" + ExportBlock(manifest: OtherManifestSha) + "}");
        Assert.False(OfflineUpdateUiState.CanExportRecovery(conflict, hasSavedRecovery: false));

        // The button gate shares the rule and still has no boot-policy input.
        Assert.False(OfflineUpdateUiState.CanExportRecoverySession(
            connected: true, imported: true, preflightPassed: true, hasSelectedSession: true,
            receipt: conflict, hasSavedRecovery: false));
    }

    [Fact]
    public void CanExportRecovery_NakedTopLevelExportPhase_IsRefused()
    {
        // The canonical wire keeps the export phase inside result/transaction
        // under a prepared top-level state. A receipt that reports it at the
        // top level is not what the tablet emits and must not route to export.
        var naked = NakedExportReceipt();
        Assert.False(OfflineUpdateUiState.NeedsRecoveryExport(naked));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(naked, hasSavedRecovery: false));
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(naked, out _, out _, out _));
    }

    // ---------- Read-only export gate (the button) ----------

    [Fact]
    public void CanExportRecoverySession_DoesNotNeedTheWriteBootPolicy()
    {
        // Recovery export is read-only: a helper that never declared
        // dual-boot-no-slot-control may still export the bundle its prepared
        // transaction already holds. The gate therefore has no boot-policy
        // input at all, while a real prepare/execute still needs it.
        var info = Parse("{\"capabilities\":[\"preflight-session-v1\"],\"bootPolicy\":\"dual-boot-slot-control\"}")!.Value;
        Assert.False(OfflineUpdateUiState.SupportsNoSlotControlBootPolicy(info));

        Assert.True(OfflineUpdateUiState.CanExportRecoverySession(
            connected: true, imported: true, preflightPassed: true, hasSelectedSession: true,
            receipt: PreparedExportReceipt(), hasSavedRecovery: false));

        // A single nested block is the canonical shape too: the device stores
        // the same triple under result and transaction, but only present
        // blocks are compared.
        var resultOnly = Parse("{\"state\":\"prepared\",\"result\":" + ExportBlock() + "}");
        Assert.True(OfflineUpdateUiState.CanExportRecoverySession(
            connected: true, imported: true, preflightPassed: true, hasSelectedSession: true,
            receipt: resultOnly, hasSavedRecovery: false));
    }

    [Theory]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, true, true, true)]
    public void CanExportRecoverySession_RequiresEveryLiveGateAndNoHeldBundle(
        bool connected, bool imported, bool preflightPassed, bool hasSelectedSession, bool hasSavedRecovery)
    {
        Assert.False(OfflineUpdateUiState.CanExportRecoverySession(
            connected, imported, preflightPassed, hasSelectedSession,
            receipt: PreparedExportReceipt(), hasSavedRecovery: hasSavedRecovery));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("uploading")]
    [InlineData("preparing")]
    [InlineData("awaiting_recovery_export")]
    [InlineData("execute_queued")]
    [InlineData("executing")]
    [InlineData("awaiting_reboot")]
    [InlineData("failed")]
    [InlineData("unknown_custom_state")]
    public void CanExportRecoverySession_NeverOpensTheMutatingStates(string? state)
    {
        Assert.False(OfflineUpdateUiState.CanExportRecoverySession(
            connected: true, imported: true, preflightPassed: true, hasSelectedSession: true,
            receipt: state is null ? null : Receipt(state), hasSavedRecovery: false));
    }

    // ---------- Read-only preflight refresh ----------

    [Theory]
    [InlineData("uploading", true)]
    [InlineData("uploaded", true)]
    [InlineData("prepare_queued", true)]
    [InlineData("preparing", true)]
    [InlineData("prepared", true)]
    // The export phase is nested inside a prepared receipt, never a top-level
    // session state, so only prepared keeps the pass for an export-only session.
    [InlineData("awaiting_recovery_export", false)]
    [InlineData("up_to_date", true)]
    [InlineData("execute_queued", false)]
    [InlineData("executing", false)]
    [InlineData("awaiting_reboot", false)]
    [InlineData("failed", false)]
    [InlineData("unknown_custom_state", false)]
    [InlineData(null, false)]
    public void ShouldRefreshPreflight_CoversThePreparedExportState(string? state, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.ShouldRefreshPreflight(state));
    }

    // ---------- Recovery metadata precedence (must match Core) ----------

    private const string TxId = "123e4567-e89b-12d3-a456-426614174000";
    private static readonly string PlanSha = new('a', 64);
    private static readonly string ManifestSha = new('b', 64);
    private static readonly string OtherManifestSha = new('c', 64);

    private static string ExportBlock(string tx = TxId, string? plan = null, string? manifest = null) =>
        "{\"state\":\"awaiting_recovery_export\"," +
        $"\"transactionId\":\"{tx}\"," +
        $"\"planSha256\":\"{plan ?? PlanSha}\"," +
        $"\"recoveryManifestSha256\":\"{manifest ?? ManifestSha}\"}}";

    private static JsonElement? PreparedExportReceipt() =>
        Parse("{\"state\":\"prepared\",\"result\":" + ExportBlock() +
              ",\"transaction\":" + ExportBlock() + "}");

    private static JsonElement? NakedExportReceipt() =>
        Parse("{\"state\":\"awaiting_recovery_export\",\"result\":" + ExportBlock() +
              ",\"transaction\":" + ExportBlock() + "}");

    [Fact]
    public void RecoveryMetadata_ResultAndTransactionAreBothRequiredAndMustAgree()
    {
        var both = Parse(
            $"{{\"state\":\"prepared\",\"result\":{ExportBlock()},\"transaction\":{ExportBlock()}}}");
        Assert.True(OfflineUpdateUiState.TryGetRecoveryMetadata(both,
            out string? tx, out string? plan, out string? manifest));
        Assert.Equal(TxId, tx);
        Assert.Equal(PlanSha, plan);
        Assert.Equal(ManifestSha, manifest);

        // Same precedence as the Core validator: two blocks that disagree are
        // contradictory evidence, never "last one wins".
        var conflict = Parse(
            $"{{\"state\":\"prepared\",\"result\":{ExportBlock()}," +
            $"\"transaction\":{ExportBlock(manifest: OtherManifestSha)}}}");
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(conflict, out _, out _, out _));
    }

    [Fact]
    public void RecoveryMetadata_TransactionOnlyIsAccepted_TopLevelFieldsAreNot()
    {
        var transactionOnly = Parse($"{{\"state\":\"prepared\",\"transaction\":{ExportBlock()}}}");
        Assert.True(OfflineUpdateUiState.TryGetRecoveryMetadata(transactionOnly, out _, out _, out _));

        // The Core never reads these fields from the receipt root, so a
        // receipt carrying them there must not name local recovery bytes.
        var topLevelOnly = Parse(
            $"{{\"state\":\"prepared\",\"transactionId\":\"{TxId}\"," +
            $"\"planSha256\":\"{PlanSha}\",\"recoveryManifestSha256\":\"{ManifestSha}\"}}");
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(topLevelOnly, out _, out _, out _));
    }

    [Fact]
    public void RecoveryMetadata_RequiresAPreparedReceiptAndCanonicalValues()
    {
        // Only a prepared receipt binds the nested export transaction to a
        // session the tablet actually prepared; the raw worker state is not a
        // session receipt at all.
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(
            NakedExportReceipt(), out _, out _, out _));

        var resultOnly = Parse("{\"state\":\"prepared\",\"result\":" + ExportBlock() + "}");
        Assert.True(OfflineUpdateUiState.TryGetRecoveryMetadata(resultOnly, out string? tx, out _, out _));
        Assert.Equal(TxId, tx);

        // Core rejects a non-canonical transaction id or hash, so the UI must
        // not accept the same receipt and then fail inside SaveRecoveryAsync.
        var upperCaseId = Parse("{\"state\":\"prepared\",\"result\":" +
            ExportBlock(tx: TxId.ToUpperInvariant()) + "}");
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(upperCaseId, out _, out _, out _));

        var upperCaseHash = Parse("{\"state\":\"prepared\",\"result\":" +
            ExportBlock(manifest: new string('B', 64)) + "}");
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(upperCaseHash, out _, out _, out _));
    }

    [Theory]
    // A present block that is not an export transaction is not this metadata.
    [InlineData("{\"state\":\"prepared\",\"result\":{\"state\":\"prepared\",\"transactionId\":\"123e4567-e89b-12d3-a456-426614174000\",\"planSha256\":\"PLAN\",\"recoveryManifestSha256\":\"MANIFEST\"}}")]
    [InlineData("{\"state\":\"prepared\",\"result\":\"awaiting_recovery_export\"}")]
    // A partial triple is refused rather than completed from somewhere else.
    [InlineData("{\"state\":\"prepared\",\"result\":{\"state\":\"awaiting_recovery_export\",\"transactionId\":\"123e4567-e89b-12d3-a456-426614174000\"}}")]
    [InlineData("{\"state\":\"prepared\",\"result\":{\"state\":\"awaiting_recovery_export\",\"transactionId\":\"123e4567-e89b-12d3-a456-426614174000\",\"planSha256\":\"PLAN\"}}")]
    [InlineData("{}")]
    public void RecoveryMetadata_ForeignOrPartialReceiptIsRefused(string json)
    {
        var receipt = Parse(json.Replace("PLAN", PlanSha).Replace("MANIFEST", ManifestSha));
        Assert.False(OfflineUpdateUiState.TryGetRecoveryMetadata(receipt, out _, out _, out _));
    }

    // ---------- Replacement of a failed preparation ----------

    private const string Sid = "0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a";
    private const string Model = "TB322FC";
    private static readonly string DescriptorSha = new('d', 64);
    private static readonly OfflineUpdateSession Selected =
        new(Sid, Model, TxId, DescriptorSha);

    // The exact receipt the producer stores for a preparation the tablet failed
    // before any boot write (offline_jobs.py: the job keeps jobOperation=prepare
    // at the top level, and its worker result is recorded with only state and
    // error). The nested result deliberately has no jobOperation.
    private const string FailedPrepareJson =
        "{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\"," +
        "\"result\":{\"state\":\"failed\",\"error\":\"free space too small\"}}";

    private static JsonElement? FailedPrepare(string? json = null) =>
        Parse((json ?? FailedPrepareJson).Replace("SID", Sid));

    [Fact]
    public void JobOperationAndSessionId_AreReadFromTheReceipt()
    {
        var receipt = FailedPrepare();
        Assert.Equal("prepare", OfflineUpdateUiState.JobOperation(receipt));
        Assert.Equal(Sid, OfflineUpdateUiState.SessionId(receipt));

        Assert.Null(OfflineUpdateUiState.JobOperation(Parse("{\"jobOperation\":5}")));
        Assert.Null(OfflineUpdateUiState.JobOperation(null));
        Assert.Null(OfflineUpdateUiState.SessionId(Parse("{\"state\":\"failed\"}")));
    }

    [Fact]
    public void BelongsToSession_KeepsAnotherSessionsReceiptApart()
    {
        // The selected failed record's own result is the only receipt allowed
        // to become its live state and overwrite its saved last-receipt.json.
        Assert.True(OfflineUpdateUiState.BelongsToSession(FailedPrepare(), Selected));

        // A terminal begin result for a replacement names a different session.
        // Binding it to the still-selected failed record would replace that
        // record's evidence and could expose the wrong recovery action.
        const string ReplacementSid = "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b";
        var replacementReceipt = Parse(
            "{\"state\":\"failed\",\"jobOperation\":\"prepare\"," +
            $"\"sessionId\":\"{ReplacementSid}\"," +
            "\"result\":{\"state\":\"failed\",\"error\":\"replacement failed\"}}");
        Assert.False(OfflineUpdateUiState.BelongsToSession(replacementReceipt, Selected));
        Assert.True(OfflineUpdateUiState.BelongsToSession(
            replacementReceipt, new OfflineUpdateSession(ReplacementSid, Model, TxId, DescriptorSha)));

        // The original failed receipt is unchanged and still binds only its
        // own explicit replacement, never the other session's evidence.
        Assert.True(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, Model, TxId, DescriptorSha));

        // A receipt without a session, a missing selection and a missing
        // receipt all fail closed.
        Assert.False(OfflineUpdateUiState.BelongsToSession(
            FailedPrepare("{\"state\":\"failed\",\"jobOperation\":\"prepare\"," +
                "\"result\":{\"state\":\"failed\"}}"), Selected));
        Assert.False(OfflineUpdateUiState.BelongsToSession(FailedPrepare(), null));
        Assert.False(OfflineUpdateUiState.BelongsToSession(null, Selected));
    }

    [Fact]
    public void IsVerifiedFailedPrepare_CanonicalFailedPreparation_IsVerified()
    {
        // The producer's exact receipt: a failed prepare job at the top level
        // and a nested failed result with no operation marker of its own.
        Assert.True(OfflineUpdateUiState.IsVerifiedFailedPrepare(FailedPrepare()));

        // The operation is optional in the retained result, but a marker that
        // is present must still be the exact prepare string.
        Assert.True(OfflineUpdateUiState.IsVerifiedFailedPrepare(FailedPrepare(
            "{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\"," +
            "\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"," +
            "\"error\":\"free space too small\"}}")));

        // An explicit false on either flag contradicts nothing.
        Assert.True(OfflineUpdateUiState.IsVerifiedFailedPrepare(FailedPrepare(
            "{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\"," +
            "\"jobInterrupted\":false,\"attentionRequired\":false," +
            "\"result\":{\"state\":\"failed\",\"jobInterrupted\":false,\"attentionRequired\":false}}")));
    }

    [Theory]
    // Another top-level operation is never a failed preparation.
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"execute\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"recovery\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"Prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    // The retained result may repeat the operation, but then it must name the
    // same prepare job. An execution or recovery result refutes the claim, and
    // so does a present marker that is not the exact string.
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"execute\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"recovery\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"Prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":5}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":null}}")]
    // Another terminal state is never a failed preparation.
    [InlineData("{\"state\":\"executing\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"prepared\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"awaiting_reboot\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    // An ambiguous nested result proves nothing: only an exact failed prepare
    // may authorize a new begin.
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"preparing\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"uncertain\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed_unknown\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"jobOperation\":\"prepare\"}}")]
    // A missing or non-object nested result cannot prove the operation at all.
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\"}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":\"failed\"}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":[]}")]
    // Interrupted or attention-bound jobs are ambiguous at either level, and a
    // malformed flag is not evidence that the job finished.
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"jobInterrupted\":true,\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"jobInterrupted\":\"yes\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"attentionRequired\":true,\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"jobInterrupted\":true}}")]
    [InlineData("{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"sessionId\":\"SID\",\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\",\"attentionRequired\":1}}")]
    // Not a receipt at all.
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"failed\"")]
    public void IsVerifiedFailedPrepare_AmbiguousOrForeignFailure_IsRefused(string json)
    {
        Assert.False(OfflineUpdateUiState.IsVerifiedFailedPrepare(FailedPrepare(json)));
    }

    [Fact]
    public void IsVerifiedFailedPrepare_NullReceipt_IsRefused()
    {
        Assert.False(OfflineUpdateUiState.IsVerifiedFailedPrepare(null));
    }

    [Fact]
    public void IsBoundForReplacement_RequiresTheSameSessionDeviceAndPackage()
    {
        Assert.True(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, Model, TxId, DescriptorSha));

        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), null, Model, TxId, DescriptorSha));
        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, "TB323FU", TxId, DescriptorSha));
        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, Model, Guid.Empty.ToString("D"), DescriptorSha));
        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, Model, TxId, new string('e', 64)));
        // A receipt read for another record never authorizes this one.
        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare("{\"state\":\"failed\",\"jobOperation\":\"prepare\"," +
                "\"sessionId\":\"0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b\"," +
                "\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}"),
            Selected, Model, TxId, DescriptorSha));
        Assert.False(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare("{\"state\":\"failed\",\"jobOperation\":\"prepare\"," +
                "\"result\":{\"state\":\"failed\",\"jobOperation\":\"prepare\"}}"),
            Selected, Model, TxId, DescriptorSha));
    }

    [Fact]
    public void CanStartReplacementSession_RequiresEveryLiveGateButNotAnEarlierPass()
    {
        Assert.True(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: true, selectionBound: true));

        // Connection, package, readable records, a live receipt, a selection
        // and its exact binding are each required. The earlier preflight pass
        // is not one of them: see the realistic resume below.
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: false, imported: true, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: true, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: false, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: true, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: false,
            receiptLive: true, hasSelectedSession: true, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: false, hasSelectedSession: true, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: false, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: true, selectionBound: false));
    }

    [Fact]
    public void ReplacementSession_RealisticResume_OffersAfterRefreshAndBeginsOnlyOnAFreshPass()
    {
        // Validate: the package is imported and re-validating clears the live
        // flag, so the persisted failed receipt is shown but nothing may begin
        // from it yet.
        Assert.False(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: false, hasSelectedSession: true, selectionBound: true));

        // Refresh: the failed receipt is re-read live from this connection and
        // the earlier pass is dropped. The refresh never re-runs the preflight
        // for a failed receipt, so this is the state a realistic resume
        // reaches - and it must offer the explicit action.
        Assert.False(OfflineUpdateUiState.ShouldRefreshPreflight("failed"));
        Assert.True(OfflineUpdateUiState.IsBoundForReplacement(
            FailedPrepare(), Selected, Model, TxId, DescriptorSha));
        Assert.True(OfflineUpdateUiState.CanStartReplacementSession(
            connected: true, imported: true, catalogAvailable: true,
            receiptLive: true, hasSelectedSession: true, selectionBound: true));

        // Click: the handler runs the read-only preflight fresh. Its denial
        // begins nothing; its pass, with the same live bound selection, is what
        // authorizes the begin.
        Assert.False(OfflineUpdateUiState.CanBeginReplacementSession(
            freshPreflightPassed: false, receiptLive: true,
            hasSelectedSession: true, selectionBound: true));
        Assert.True(OfflineUpdateUiState.CanBeginReplacementSession(
            freshPreflightPassed: true, receiptLive: true,
            hasSelectedSession: true, selectionBound: true));

        // The begin still rides on the live receipt and the same selection: a
        // receipt or selection that changed while the fresh exchange ran
        // begins nothing even when that exchange passed.
        Assert.False(OfflineUpdateUiState.CanBeginReplacementSession(
            freshPreflightPassed: true, receiptLive: false,
            hasSelectedSession: true, selectionBound: true));
        Assert.False(OfflineUpdateUiState.CanBeginReplacementSession(
            freshPreflightPassed: true, receiptLive: true,
            hasSelectedSession: false, selectionBound: false));
    }

    [Fact]
    public void FailedPreparation_NeverReopensPrepareExecuteOrRestart()
    {
        var receipt = FailedPrepare();

        // The failed record is never retried, executed or restarted; only the
        // separate replacement begin may follow it.
        Assert.False(OfflineUpdateUiState.CanPrepare(receipt, hasMatchingSessions: true, hasSelectedSession: true));
        Assert.False(OfflineUpdateUiState.CanExecute(receipt, hasSavedRecovery: true, preflightPassed: true));
        Assert.False(OfflineUpdateUiState.CanExportRecovery(receipt, hasSavedRecovery: false));
        Assert.False(OfflineUpdateUiState.NeedsRecoveryExport(receipt));
        Assert.False(OfflineUpdateUiState.CanRestartToVerify(receipt));
    }
    [Theory]
    [InlineData("""{"capabilities":["preflight-session-v1","local-update-v1"]}""", true)]
    [InlineData("""{"capabilities":["preflight-session-v1"]}""", false)]
    [InlineData("""{"capabilities":["local-update-v1"]}""", false)]
    [InlineData("""{"capabilities":["preflight-session-v1","local-update-v1",null]}""", false)]
    [InlineData("""{"capabilities":"local-update-v1"}""", false)]
    public void SupportsLocalUpdateService_RequiresBothExactCapabilities(string json, bool expected)
    {
        Assert.Equal(expected, OfflineUpdateUiState.SupportsLocalUpdateService(Parse(json)!.Value));
    }

}
