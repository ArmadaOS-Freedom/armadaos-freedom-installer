using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FreedomInstaller.App;
using FreedomInstaller.Core;

namespace FreedomInstaller.Mac;

/// <summary>
/// The connection half of the offline upgrade page: the port of the WPF <c>MainWindow.OfflinePairing.cs</c>
/// (USB key pairing, the key and password routes, adopting the authenticated transport, the host-key prompt).
/// </summary>
public partial class MainWindow
{
    private OfflineUpdateSshIdentity? _offlinePairingIdentity;
    private OfflineUpdateSshHostCandidate? _offlinePairingCandidate;


    /// <summary>The SSH key the page enrols, kept beside the trusted host keys under the Mac cache root.</summary>
    private static string OfflineConnectionsDirectory =>
        Path.Combine(MacCacheRoot, "connections", "offline-upgrade");

    private void ClearOfflinePairing()
    {
        _offlinePairingIdentity = null;
        _offlinePairingCandidate = null;
        if (!_offlineUpgradeInitialized)
            return;
        OfflinePairingPanel.IsVisible = false;
        OfflinePairingCommandBox.Text = string.Empty;
        OfflinePairingReceiptBox.Text = string.Empty;
        SetText(OfflinePairingHostText, "Dynamic.OfflineUpdate.Value", "");
    }

    private void OnOfflinePairingReceiptChanged(object? sender, TextChangedEventArgs e) =>
        RefreshOfflineUpgradeActions();

    /// <summary>
    /// The USB SSH-key route with no manual key files: discover the exact USB
    /// endpoint, then reuse the existing one-time public-key pairing flow.
    /// </summary>
    private async Task BeginOfflineUsbKeyEnrollmentAsync(CancellationToken ct)
    {
        ClearOfflinePairing();

        // Host-key discovery runs ssh-keyscan (on macOS the system /usr/bin one), so it belongs only to the key flow.
        var candidate = await OfflineUpdateSshEnrollment.DiscoverUsbHostAsync(_runner, token: ct);

        // Existing one-time public-key pairing stays available unchanged.
        var identity = await OfflineUpdateSshIdentityStore.EnsureAsync(OfflineConnectionsDirectory, _runner, token: ct);
        var keyOptions = OfflineUpdateSshTrustStore.TryLoadUsbHost(candidate, identity);
        if (keyOptions == null)
        {
            _offlinePairingCandidate = candidate;
            _offlinePairingIdentity = identity;
            OfflinePairingPanel.IsVisible = true;
            OfflinePairingCommandBox.Text =
                OfflineUpdateSshEnrollment.BuildAuthorizationCommand(identity.PublicKey.PublicKey);
            SetText(OfflinePairingHostText, "Dynamic.OfflineUpdate.PairingFingerprints",
                candidate.HostKey.Fingerprint, identity.PublicKey.Fingerprint);
            SetText(OfflineStateText, "Dynamic.OfflineUpdate.PairingNeeded");
            AppendOfflineLog("Dynamic.OfflineUpdate.PairingNeeded");
            RefreshOfflineUpgradeActions();
            return;
        }

        await ConnectOfflineOptionsAsync(keyOptions, ct);
    }

    private async void OnConfirmOfflinePairingAsync(object? sender, RoutedEventArgs e)
    {
        if (_busy || _offlineSsh != null || _offlinePairingCandidate == null || _offlinePairingIdentity == null)
            return;
        string receipt = OfflinePairingReceiptBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(receipt))
            return;
        var capturedCandidate = _offlinePairingCandidate;
        var capturedIdentity = _offlinePairingIdentity;
        await RunOfflineUpgradeAsync(async (_, ct) =>
        {
            var candidate = await OfflineUpdateSshEnrollment.DiscoverUsbHostAsync(_runner, token: ct);
            var identity = await OfflineUpdateSshIdentityStore.EnsureAsync(OfflineConnectionsDirectory, _runner, token: ct);
            if (candidate.HostKey.PublicKey != capturedCandidate.HostKey.PublicKey ||
                identity.PublicKey.PublicKey != capturedIdentity.PublicKey.PublicKey)
            {
                ClearOfflinePairing();
                throw new LocalizedInvalidOperationException(M("Dynamic.OfflineUpdate.PairingChanged"));
            }
            ct.ThrowIfCancellationRequested();
            var options = OfflineUpdateSshTrustStore.TrustUsbHost(candidate, identity, receipt);
            await ConnectOfflineOptionsAsync(options, ct);
        });

        FocusOfflinePasswordIfPending();
    }

    private async void OnCopyOfflinePairingCommand(object? sender, RoutedEventArgs e)
    {
        if (_offlinePairingCandidate == null)
            return;
        try
        {
            if (Clipboard is not { } clipboard)
                throw new InvalidOperationException("Clipboard unavailable.");
            await clipboard.SetTextAsync(OfflinePairingCommandBox.Text ?? string.Empty);
            AppendOfflineLog("Dynamic.OfflineUpdate.PairingCopied");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendOfflineLog("Dynamic.OfflineUpdate.LogError", ex.Message);
            await MessageDialog.ShowAsync(this, T("Static.OfflineUpdate.Title"),
                T("Dynamic.OfflineUpdate.PairingCopyFailed", ex), T("Dynamic.Mac.Dialog.Ok"));
        }
    }

    private async Task ConnectOfflineOptionsAsync(OfflineUpdateSshOptions opts, CancellationToken ct)
    {
        AppendOfflineLog("Dynamic.OfflineUpdate.LogConnecting", opts.Host, opts.Port);
        var conn = await OfflineUpdateSshConnection.ConnectAsync(opts, null, ct);
        await FinishOfflineConnectionAsync(conn, ct);
    }

    private async Task ConnectOfflinePasswordAsync(OfflineUpdateSshPasswordOptions options, CancellationToken ct)
    {
        AppendOfflineLog("Dynamic.OfflineUpdate.LogConnecting", options.Host, options.Port);

        // The bootstrap assistant is build-supplied; a normal build omits it,
        // so the finish hook has to distinguish that from a real install attempt.
        IOfflineUpdateConnection conn;
        try
        {
            conn = await OfflineUpdateSshManagedConnection.ConnectAsync(options, null, ct);
        }
        catch (OfflineUpdateSshManagedException ex)
        {
            throw new LocalizedInvalidOperationException(M(OfflineManagedFailureKey(ex.Reason), ex.Message), ex.Message, ex);
        }
        finally
        {
            // Authenticated or not, this attempt no longer needs the secret.
            options.ClearPassword();
        }

        await FinishOfflineConnectionAsync(conn, ct);
    }

    private async Task FinishOfflineConnectionAsync(
        IOfflineUpdateConnection conn, CancellationToken ct)
    {
        if (!OfflineUpdateUiState.SupportsLocalUpdateService(conn.DeviceInfo))
        {
            await conn.DisposeAsync();
            throw new LocalizedInvalidOperationException(M("Dynamic.OfflineUpdate.LocalServiceRequired"));
        }

        try
        {
            string model = GetJsonString(conn.DeviceInfo, "model") ?? string.Empty;
            if (!UpdatePackageDescriptor.SupportsOfflineUpgrade(model.ToUpperInvariant()))
            {
                throw new LocalizedInvalidOperationException(M("Dynamic.OfflineUpdate.ErrorUnsupportedModel", LocalizeModelName(model)));
            }
            // An ARMADA_BOOT-only model (TB710FU) has no raw Android Boot update path: a device that does not
            // report the complete ARMADA_BOOT shape (bootSource=armada_boot, null slots, no selectedSlot; an
            // install from before the disk boot) is refused here, with the rule the transfer applies again to
            // every info/status document.
            if (ArmadaBootModels.IsArmadaBootOnly(model.ToUpperInvariant())
                && !OfflineUpdateTransfer.AcceptsBootReport(conn.DeviceInfo, model.ToUpperInvariant()))
            {
                throw new LocalizedInvalidOperationException(M("Dynamic.OfflineUpdate.ErrorArmadaBootRequired", LocalizeModelName(model)));
            }
            _offlineSsh = conn;
            _offlineTransfer = new OfflineUpdateTransfer(conn.Rpc);
            _offlineConnectedModel = model.ToUpperInvariant();
            bool legacyController = OfflineUpdateUiState.IsLegacyController(conn.DeviceInfo);
            bool diskDevice = string.Equals(GetJsonString(conn.DeviceInfo, "bootSource"), "armada_boot", StringComparison.Ordinal);
            // selectedSlot is never presented as a proven actual slot.
            _offlineActualSlot = legacyController || diskDevice ? null : GetJsonString(conn.DeviceInfo, "actualSlot");
            _offlineRecoveryPartUuid = GetJsonString(conn.DeviceInfo, "recoveryPartUuid") ?? string.Empty;
            // prepare, execute and restart are gated until the no-slot-control
            // boot policy is advertised.
            _offlineBootPolicySupported =
                OfflineUpdateUiState.SupportsNoSlotControlBootPolicy(conn.DeviceInfo);
            ClearOfflinePairing();
            if (legacyController)
            {
                SetText(OfflineDeviceText, "Dynamic.OfflineUpdate.LegacyDeviceConnected", LocalizeModelName(_offlineConnectedModel));
                AppendOfflineLog("Dynamic.OfflineUpdate.LogLegacyConnected", LocalizeModelName(_offlineConnectedModel));
            }
            else if (diskDevice)
            {
                SetText(OfflineDeviceText, "Dynamic.OfflineUpdate.DiskDeviceConnected", LocalizeModelName(_offlineConnectedModel));
                AppendOfflineLog("Dynamic.OfflineUpdate.LogDiskConnected", LocalizeModelName(_offlineConnectedModel));
            }
            else
            {
                string role = _offlineActualSlot ?? "?";
                SetText(OfflineDeviceText, "Dynamic.OfflineUpdate.DeviceConnected", LocalizeModelName(_offlineConnectedModel), role);
                AppendOfflineLog("Dynamic.OfflineUpdate.LogConnected", LocalizeModelName(_offlineConnectedModel), role);
            }
            SetText(OfflineDetailsText, "Dynamic.OfflineUpdate.Value", FormatJson(conn.DeviceInfo));
            SetText(OfflineStateText, "Dynamic.OfflineUpdate.StateConnected");
            if (!_offlineBootPolicySupported)
            {
                AppendOfflineLog("Dynamic.OfflineUpdate.LogBootPolicyMissing");
                SetText(OfflineStateText, "Dynamic.OfflineUpdate.StateBootPolicyReadOnly");
            }
            // Sessions saved by an earlier run are bound to this device and
            // can be queried read-only without importing the package again.
            LoadSavedOfflineSessionsForDevice();
        }
        catch
        {
            if (_offlineSsh == null)
                await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Called by the managed transport during key exchange, on a background
    /// thread, before any password is sent. The answer is a plain explicit
    /// user decision; a changed key is approved only by answering again.
    /// </summary>
    private Task<bool> ApproveOfflineSshHostKeyAsync(OfflineUpdateSshHostKeyPrompt prompt, CancellationToken token)
    {
        if (_offlineWindowClosed || token.IsCancellationRequested)
            return Task.FromResult(false);

        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_offlineWindowClosed || token.IsCancellationRequested)
                return false;

            string key = prompt.Status == OfflineUpdateSshHostTrustStatus.Changed
                ? "Dynamic.OfflineUpdate.HostKeyChangedPrompt"
                : "Dynamic.OfflineUpdate.HostKeyNewPrompt";

            string message = T(
                key,
                prompt.Host,
                prompt.Port.ToString(CultureInfo.InvariantCulture),
                prompt.Fingerprint,
                prompt.StoredFingerprint ?? string.Empty);

            return await MessageDialog.AskAsync(
                this,
                T("Static.OfflineUpdate.Title"),
                message,
                T("Dynamic.Mac.Dialog.Yes"),
                T("Dynamic.Mac.Dialog.No"));
        });
    }

    /// <summary>
    /// Selects the custom account explicitly, clears only the secret field
    /// and asks the user to enter it. The factory account name is prefilled
    /// only when the field is empty. Focus is applied once the busy state
    /// releases the fields.
    /// </summary>
    private void ShowOfflinePasswordEntry(string messageKey)
    {
        OfflinePasswordBox.Text = string.Empty;
        OfflineCredentialCombo.SelectedIndex = OfflineUpdateConnectionUiState.CustomCredentialIndex;
        if (string.IsNullOrEmpty(OfflineUserBox.Text))
            OfflineUserBox.Text = OfflineUpdateSshDefaultCredentials.Instance.UserName;
        _offlineFocusPasswordOnIdle = true;
        SetText(OfflineStateText, messageKey);
        AppendOfflineLog(messageKey);
        RefreshOfflineUpgradeActions();
    }

    private static bool IsOfflinePasswordRejection(InvalidOperationException exception) =>
        exception.InnerException is OfflineUpdateSshManagedException
        {
            Reason: OfflineUpdateSshManagedFailure.Authentication
        };

    private static string OfflineManagedFailureKey(OfflineUpdateSshManagedFailure reason) => reason switch
    {
        OfflineUpdateSshManagedFailure.Authentication => "Dynamic.OfflineUpdate.ErrorPasswordAuthRejected",
        OfflineUpdateSshManagedFailure.HostKeyRejected => "Dynamic.OfflineUpdate.ErrorHostKeyRejected",
        OfflineUpdateSshManagedFailure.SudoUnavailable => "Dynamic.OfflineUpdate.ErrorSudoUnavailable",
        OfflineUpdateSshManagedFailure.UpdaterUnavailable => "Dynamic.OfflineUpdate.ErrorUpdateComponentsMissing",
        OfflineUpdateSshManagedFailure.Timeout => "Dynamic.OfflineUpdate.ErrorConnectTimeout",
        _ => "Dynamic.OfflineUpdate.ErrorConnectFailed",
    };
}
