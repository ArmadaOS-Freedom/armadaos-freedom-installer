using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FreedomInstaller.Core;

namespace FreedomInstaller.App;

/// <summary>
/// 「安装到内部存储」第 2 步（系统备份）：用户在电脑上显式选择一个已存在的文件夹，校验随附 EDL 工具链，
/// 重新确认同一台平板后只自动进入一次 9008，再用 Core 的 <see cref="InternalInstallBackup"/> 做真实只读备份。
/// <para>
/// 界面只保存工厂实际返回的 <see cref="InternalBackupSet"/>；它只用于打开第 3 步（分配空间），
/// 不参与任何「已完成 / 已校验」的推断。备份成功后客户端、工具链与 9008 入口证据继续保留，
/// 供后续容量分配与安装复用；这里从不重置设备、不删除备份文件，也不自动重试进入 9008。
/// </para>
/// </summary>
public partial class MainWindow
{
    /// <summary>最近一次真实返回的只读备份；null 表示没有可用于打开分配页的结果。</summary>
    private InternalBackupSet? _internalInstallBackup;

    /// <summary>本次真实 9008 会话的暂存工具链；成功后一直持有到功能切换或关闭。</summary>
    private EdlToolchain? _internalInstallEdlTools;

    /// <summary>与 <see cref="_internalInstallEdlTools"/> 配对的唯一客户端；同一个会话不重建。</summary>
    private EdlClient? _internalInstallEdlClient;

    /// <summary>唯一一次真实 <see cref="EdlEntry.EnterAsync"/> 返回的 USB 证据。</summary>
    private EdlEntryResult? _internalInstallEdlEntry;

    /// <summary>用户显式选择的电脑文件夹，只作为新建备份的父目录；绝不回退到系统临时目录。</summary>
    private string? _internalInstallBackupParent;

    /// <summary>内部安装自动分支中板读失败所对应的在线客户端；同一客户端重试时直接走电脑目录。</summary>
    private EdlClient? _rejectedInternalBoardClient;

    /// <summary>
    /// 内部安装在当前模式下实际使用的工作父目录：新建模式仍是用户选择的电脑备份位置；
    /// 复用模式改用环境准备已建立的会话目录，因此不再要求新的备份位置。
    /// 该属性只读取已存在的会话，绝不在刷新 / 渲染路径中创建会话。
    /// </summary>
    private string? InternalInstallWorkParent =>
        IsInternalInstallMode
            ? _workSession?.DirectoryPath
            : _internalInstallBackupParent;

    /// <summary>
    /// 当前内部安装活动备份的 <see cref="Guid"/> 令牌（<see langword="null"/> 表示无活动备份），
    /// 而非窗口级保留布尔值。释放活动备份仅清除此 UI 令牌，绝不会确认或移除
    /// <see cref="InstallerWorkSession"/> 中对应的待处理记录；只有实际完成的安装才会在会话中确认自己的令牌，
    /// 任何其他未验证记录都会继续保护清理操作。
    /// </summary>
    private Guid? _internalInstallActiveBackupAttempt;

    /// <summary>是否复用用户已有的只读备份目录；只由复选框与浏览按钮写入，不是任何完成证据。</summary>
    private bool _internalInstallBackupUseExisting;

    /// <summary>用户显式选择的已有备份目录；为空表示尚未选择。</summary>
    private string? _internalInstallBackupExistingDirectory;

    /// <summary>
    /// 在真正调用 <see cref="EdlEntry.EnterAsync"/> 之前立刻置位。进入 9008 的结果可能未知，
    /// 因此只要尝试过就禁止第二次自动进入，也禁止把 9008 当成安卓再检查一次。
    /// </summary>
    private bool _internalInstallEdlEntryAttempted;

    /// <summary>真实的 9008 会话或未确认的进入尝试：此时不允许切换功能或正常关闭窗口。</summary>
    private bool HasInternalInstallLiveEdlState =>
        _internalInstallEdlEntryAttempted || _internalInstallEdlEntry is not null;

    // ---------- 第 2 步入口 ----------

    /// <summary>
    /// 「浏览…」：只选择一个已存在的文件夹，不创建目录、不触发备份、不碰设备。
    /// 换目录会作废上一份备份对象（只释放只读锁），已有的 9008 会话与工具链保持不动。
    /// </summary>
    private void OnBrowseInternalInstallBackupFolder(object sender, RoutedEventArgs e)
    {
        // 共享谓词：安装/维护/卸载模式都允许选择备份父目录；保护状态拒绝。
        if (!_ready || _busy || _internalInstallOperationActive || !UsesSharedDevicePreparationPages)
        {
            return;
        }

        if (IsBootMaintenanceMode && ProtectedBootMaintenanceState)
        {
            return;
        }

        if (IsModernUserdataUninstallMode && ProtectedModernUserdataUninstallState)
        {
            return;
        }

        // TF 卡安装受保护状态或仍持有 TF 会话时拒绝选择 / 更换备份父目录。
        if (ProtectedModernTfInstallState || HasAnyPreparedModernTfInstall)
        {
            return;
        }

        if (!(IsBootMaintenanceMode || IsModernUserdataUninstallMode
                ? HasBootMaintenanceBackupPrerequisite
                : HasCheckedInternalInstallDevice))
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedCheck"));
            return;
        }

        // 打开目录选择窗之前先说明：为什么需要 9008 恢复资料、应选哪种目录、原备份只读不改写。
        // 用户确认后才弹目录窗；取消说明或目录窗时保留当前状态，不自动进入设备操作。
        if (!ConfirmInternalInstallBackupFolderSelection(
                "Dynamic.InternalInstall.Backup.SelectFolderExplain"))
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("Dynamic.InternalInstall.Backup.SelectFolderTitle"),
        };

        if (dialog.ShowDialog(this) != true)
        {
            // 取消或关闭对话框：现有选择与备份对象都不变。
            return;
        }

        var folder = (dialog.FolderName ?? string.Empty).Trim();
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedFolder"));
            return;
        }

        // 用户明确选的目录（哪怕和现在的相同）：换恢复来源时不再作废它。
        _userdataUninstallBackupParentFromSource = false;
        ApplyInternalInstallBackupParent(folder);
    }

    /// <summary>
    /// 目录选择窗之前的说明与确认。返回 true 只表示用户同意继续选择目录，不代表任何备份或设备状态；
    /// 取消时显示当前页可执行的下一步，不触发任何设备操作。
    /// </summary>
    private bool ConfirmInternalInstallBackupFolderSelection(string bodyKey)
    {
        var answer = MessageBox.Show(
            this,
            T(bodyKey),
            T("Dynamic.InternalInstall.Backup.SelectFolderExplainTitle"),
            MessageBoxButton.OKCancel,
            MessageBoxImage.Information,
            MessageBoxResult.OK);

        if (answer == MessageBoxResult.OK)
        {
            return true;
        }

        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.SelectFolderCancelled"));
        return false;
    }

    /// <summary>
    /// 「已有备份」复选框：只切换模式并作废旧备份对象，不创建目录、不读设备。
    /// 被拒绝的切换会立即把勾选状态恢复成字段里的真实值。
    /// </summary>
    private void OnInternalInstallBackupUseExistingChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var useExisting = InternalInstallBackupUseExistingCheck.IsChecked == true;
        if (useExisting == _internalInstallBackupUseExisting)
        {
            return;
        }

        if (_busy
            || _internalInstallOperationActive
            || HasInternalInstallExecutionStarted
            || !IsInternalInstallMode
            || !HasCheckedInternalInstallDevice)
        {
            SyncInternalInstallBackupModeControls();
            return;
        }

        ApplyInternalInstallBackupMode(useExisting);
    }

    /// <summary>
    /// 「浏览…」（已有备份）：只选择一个已存在的原始备份文件夹，不创建目录、不触设备、不伪造备份对象。
    /// 取消对话框不改变任何状态。
    /// </summary>
    private void OnBrowseInternalInstallBackupExistingFolder(object sender, RoutedEventArgs e)
    {
        if (!_ready
            || _busy
            || _internalInstallOperationActive
            || HasInternalInstallExecutionStarted
            || !IsInternalInstallMode)
        {
            return;
        }

        if (!HasCheckedInternalInstallDevice)
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedCheck"));
            return;
        }

        // 打开目录选择窗之前先说明：为什么需要 9008 恢复资料、应选哪种目录、原备份只读不改写。
        // 用户确认后才弹目录窗；取消说明或目录窗时保留当前状态，不自动进入设备操作。
        if (!ConfirmInternalInstallBackupFolderSelection(
                "Dynamic.InternalInstall.Backup.SelectExistingFolderExplain"))
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("Dynamic.InternalInstall.Backup.SelectExistingFolderTitle"),
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var folder = (dialog.FolderName ?? string.Empty).Trim();
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedExistingFolder"));
            return;
        }

        ApplyInternalInstallBackupExistingDirectory(folder);
    }

    /// <summary>
    /// 切换备份模式：只作废上一份真实备份对象与其派生结果，客户端、工具链与 9008 证据原样保留。
    /// 原始备份文件与清单从不删除，也不从路径推断任何已完成结果。
    /// </summary>
    private void ApplyInternalInstallBackupMode(bool useExisting)
    {
        _internalInstallBackupUseExisting = useExisting;

        // 备份对象一换，容量规划与旧确认对象随既有级联一起作废；原始文件保持原样。
        ReleaseInternalInstallBackupObject();
        ClearInternalInstallRetainedBackupEvidence();
        AppendLocalizedLog(
            M(
                useExisting
                    ? "Dynamic.InternalInstall.Backup.ModeChangedExisting"
                    : "Dynamic.InternalInstall.Backup.ModeChangedNew"));

        SyncInternalInstallBackupModeControls();
        RenderInternalInstallBackupDetail();
        SetInternalInstallBackupProgressIndeterminate(false);

        if (useExisting)
        {
            SetInternalInstallBackupStatus(
                string.IsNullOrWhiteSpace(_internalInstallBackupExistingDirectory)
                    ? M("Dynamic.InternalInstall.Backup.NeedExistingFolder")
                    : M(
                        "Dynamic.InternalInstall.Backup.ExistingSelected",
                        _internalInstallBackupExistingDirectory!));
        }
        else
        {
            SetInternalInstallBackupStatus(
                string.IsNullOrWhiteSpace(_internalInstallBackupParent)
                    ? M("Dynamic.InternalInstall.Backup.NeedFolder")
                    : M("Dynamic.InternalInstall.Backup.Selected", _internalInstallBackupParent!));
        }

        RefreshInternalInstallActions();
    }

    /// <summary>
    /// 写入新的已有备份目录；与旧目录不同时只作废备份对象。原始目录只记日志，绝不改写或删除。
    /// </summary>
    private void ApplyInternalInstallBackupExistingDirectory(string folder)
    {
        if (string.Equals(folder, _internalInstallBackupExistingDirectory, StringComparison.Ordinal))
        {
            SyncInternalInstallBackupModeControls();
            return;
        }

        var previousBackup = _internalInstallBackup;
        var previousDirectory = previousBackup?.DirectoryPath;
        var previousManifest = previousBackup?.ManifestPath;
        _internalInstallBackupExistingDirectory = folder;
        ReleaseInternalInstallBackupObject();
        ClearInternalInstallRetainedBackupEvidence();

        if (previousBackup is not null)
        {
            AppendLocalizedLog(
                M(
                    "Dynamic.InternalInstall.Backup.ExistingFolderChanged",
                    folder,
                    previousDirectory ?? UnknownValue,
                    previousManifest ?? UnknownValue));
        }
        else
        {
            AppendLocalizedLog(
                M("Dynamic.InternalInstall.Backup.ExistingFolderChangedNoBackup", folder));
        }

        SyncInternalInstallBackupModeControls();
        RenderInternalInstallBackupDetail();
        SetInternalInstallBackupProgressIndeterminate(false);
        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.ExistingSelected", folder));
        RefreshInternalInstallActions();
    }

    /// <summary>
    /// 把模式字段回写到复选框、目录框与按钮文字；语言 / 主题重绘后仍保持原有选择。
    /// 这里只改界面，不触发任何备份或设备操作。
    /// </summary>
    private void SyncInternalInstallBackupModeControls()
    {
        if (!_ready)
        {
            return;
        }

        var useExisting = _internalInstallBackupUseExisting;
        if (InternalInstallBackupUseExistingCheck.IsChecked != useExisting)
        {
            InternalInstallBackupUseExistingCheck.IsChecked = useExisting;
        }

        InternalInstallBackupExistingRow.Visibility =
            useExisting ? Visibility.Visible : Visibility.Collapsed;
        // 只隐藏内部安装的复用模式；共享维护 / 卸载模式从不复用，始终保留「新备份位置」输入。
        InternalInstallBackupNewFolderPanel.Visibility =
            IsInternalInstallMode && useExisting ? Visibility.Collapsed : Visibility.Visible;
        InternalInstallBackupStartLabel.Visibility =
            useExisting ? Visibility.Collapsed : Visibility.Visible;
        InternalInstallBackupExistingLabel.Visibility =
            useExisting ? Visibility.Visible : Visibility.Collapsed;

        var existing = _internalInstallBackupExistingDirectory ?? string.Empty;
        if (!string.Equals(
            InternalInstallBackupExistingFolderBox.Text,
            existing,
            StringComparison.Ordinal))
        {
            InternalInstallBackupExistingFolderBox.Text = existing;
        }
    }

    /// <summary>
    /// 写入新的父目录；与旧目录不同时只作废备份对象与其派生结果。旧备份的文件与清单保留，
    /// 只把旧位置写进日志，绝不删除用户文件。
    /// </summary>
    private void ApplyInternalInstallBackupParent(string folder)
    {
        if (string.Equals(folder, _internalInstallBackupParent, StringComparison.Ordinal))
        {
            // 同一个目录：内部沿用（例如 9008 恢复资料检查）不改变它是不是“按卸载来源推导”的；
            // 用户在对话框里重新选了它，由对话框那里清掉标记。
            return;
        }

        // 换成别的目录：不再是卸载按来源推导的那个；卸载准备推导时会在写入之后自己再标记。
        _userdataUninstallBackupParentFromSource = false;

        var previousBackup = _internalInstallBackup;
        var previousDirectory = previousBackup?.DirectoryPath;
        var previousManifest = previousBackup?.ManifestPath;

        // 换父目录属于预写入输入变化：先作废旧维护准备，再释放旧备份对象。
        InvalidateBootMaintenancePreparation();

        _internalInstallBackupParent = folder;

        if (previousBackup is not null)
        {
            // 旧备份的目录与清单只写进日志，绝不删除；释放的只是它自己的只读锁。
            ReleaseInternalInstallBackupObject();
            AppendLocalizedLog(
                M(
                    "Dynamic.InternalInstall.Backup.FolderChanged",
                    folder,
                    previousDirectory ?? UnknownValue,
                    previousManifest ?? UnknownValue));
        }
        else
        {
            AppendLocalizedLog(M("Dynamic.InternalInstall.Backup.FolderChangedNoBackup", folder));
        }

        if (_ready)
        {
            InternalInstallBackupFolderBox.Text = folder;
        }

        RenderInternalInstallBackupDetail();
        SetInternalInstallBackupProgressIndeterminate(false);
        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.Selected", folder));
        RefreshInternalInstallActions();
    }

    /// <summary>
    /// 「开始备份」事件包装：只等待同一份真实备份实现；卸载准备也直接等待该实现，绝不调用 async void。
    /// </summary>
    private async void OnBackupInternalInstall(object sender, RoutedEventArgs e)
    {
        await BackupInternalInstallCoreAsync();
    }

    /// <summary>
    /// 自动备份面板上的可见动作按钮：与第 0 步「下一步」完全相同的路径——等待同一份真实备份实现，
    /// 成功返回真实备份对象且检查仍有效时才导航到分配空间。不复制备份流水线，也不新增绕过备份的路线。
    /// </summary>
    private async void OnInternalInstallAutomaticBackupAction(object sender, RoutedEventArgs e)
    {
        if (!_ready || _busy || _internalInstallOperationActive || !IsInternalInstallMode)
        {
            return;
        }

        if (_internalInstallStep != 0 || !HasCheckedInternalInstallDevice)
        {
            return;
        }

        if (_internalInstallBackup is null)
        {
            await BackupInternalInstallCoreAsync();
        }

        if (_internalInstallBackup is null || !HasCheckedInternalInstallDevice)
        {
            return;
        }

        NavigateInternalInstallStep(2);
    }

    /// <summary>
    /// 自动备份面板按钮的状态与文案：空闲且设备检查通过时可用；已尝试过但尚未成功时写「重试备份并继续」，
    /// 否则写「开始备份并继续」。忙碌或检查未通过时禁用。
    /// </summary>
    private void RefreshInternalInstallAutomaticBackupAction()
    {
        if (!_ready || !IsInternalInstallMode)
        {
            return;
        }

        var idle = !_busy && !_internalInstallOperationActive;
        var enabled = idle && HasCheckedInternalInstallDevice && _internalInstallBackup is null;
        InternalInstallAutomaticBackupActionButton.IsEnabled = enabled;

        SetContent(
            InternalInstallAutomaticBackupActionButton,
            _internalInstallAutomaticBackupAttempted
                ? "Dynamic.InternalInstall.Backup.AutomaticRetry"
                : "Dynamic.InternalInstall.Backup.AutomaticStart");
    }

    /// <summary>自动备份是否已经真实尝试过（无论成败），只用于按钮文案，不参与任何门槛。</summary>
    private bool _internalInstallAutomaticBackupAttempted;

    /// <summary>
    /// 真实只读备份的唯一实现（原「开始备份」正文）：已有 9008 会话时严格复用同一客户端与工具链；
    /// 没有会话时先加载并校验工具链、重新确认同一台平板，然后只自动进入一次 9008。
    /// </summary>
    private async System.Threading.Tasks.Task BackupInternalInstallCoreAsync()
    {
        // 共享谓词：安装与维护都从这里发起（全新）备份；维护受保护状态拒绝。
        if (!_ready || _busy || _internalInstallOperationActive || !UsesSharedDevicePreparationPages)
        {
            return;
        }

        if (IsBootMaintenanceMode && ProtectedBootMaintenanceState)
        {
            return;
        }

        if (IsModernUserdataUninstallMode && ProtectedModernUserdataUninstallState)
        {
            return;
        }

        // TF 卡安装受保护状态或仍持有 TF 会话时拒绝开始 / 作废 / 释放备份路径。
        if (ProtectedModernTfInstallState || HasAnyPreparedModernTfInstall)
        {
            return;
        }

        // 维护/卸载模式且已勾选「平板已在 9008」：走真实的 9008 只读备份入口，绝不读安卓。
        // TF 卡安装同构：同一历史 9008 只读备份入口。
        if (IsModernTfInstallMode && _bootMaintenanceAlreadyEdl)
        {
            await BackupBootMaintenanceEdlAsync();
            return;
        }

        if (IsModernUserdataUninstallMode && _bootMaintenanceAlreadyEdl)
        {
            await BackupBootMaintenanceEdlAsync();
            return;
        }

        if (IsBootMaintenanceMode && _bootMaintenanceAlreadyEdl)
        {
            await BackupBootMaintenanceEdlAsync();
            return;
        }

        var transport = _transport;
        // 非内部模式的默认路线没有完整检查对象：使用共享读取的真实安卓身份；
        // 内部安装（或已有完整检查）保持原样。
        var storedAndroid = IsSharedNonInternalDeviceMode && !HasCheckedInternalInstallDevice
            ? CurrentAndroidForBackup
            : _internalInstallDeviceCheck?.Android;
        // 内部安装没有交互备份页：自动分支的工作父目录只取环境准备已建立的临时会话，
        // 绝不要求、也不写入用户选择的备份位置；绝不回退到系统临时目录或触发目录选择。
        var internalAutoBranch = IsInternalInstallMode;
        string? parent = internalAutoBranch ? null : _internalInstallBackupParent;

        // 共享模式只允许全新备份；内部安装也不再提供交互式复用已有备份，
        // 复用模式（及其已有备份目录）只保留给来自旧内部安装流程的显式状态，
        // 但内部自动分支一律按全新临时会话处理。
        var useExisting = !internalAutoBranch
            && !IsSharedNonInternalDeviceMode
            && _internalInstallBackupUseExisting;
        var existingDirectory = _internalInstallBackupExistingDirectory;

        // 非内部模式按共享事实门槛判定；内部安装保持原有完整检查门槛。
        var hasDeviceGate = IsSharedNonInternalDeviceMode
            ? HasBootMaintenanceBackupPrerequisite
            : HasCheckedInternalInstallDevice;
        if (transport is null || storedAndroid is null || !hasDeviceGate)
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedCheck"));
            return;
        }

        // 自动分支从此处起就算一次真实尝试：下面任何提前返回都可能留下「重试」失败说明，
        // 按钮文案必须与它一致。该标记只用于文案，不参与任何门槛。
        if (internalAutoBranch)
        {
            _internalInstallAutomaticBackupAttempted = true;
            RefreshInternalInstallAutomaticBackupAction();
        }

        // 复用模式完全忽略用户新的备份位置：工作父目录只能来自环境准备建立的会话。
        // 内部安装自动分支同样只使用临时会话根目录（其恢复资料在关闭时受保留标志保护）；
        // 新建 / 共享模式仍要求一个真实存在的电脑备份父目录。
        string parentPath;
        if (internalAutoBranch)
        {
            try
            {
                parentPath = TemporaryWorkRoot;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or System.Security.SecurityException)
            {
                SetInternalInstallBackupStatus(
                    M(
                        "Dynamic.InternalInstall.Backup.ExistingEnvironmentWorkspaceUnavailable",
                        exception));
                SetInternalInstallBackupVerified(
                    InternalInstallBackupFailureNote(internalAutoBranch, useExisting));
                return;
            }
        }
        else if (useExisting)
        {
            if (string.IsNullOrWhiteSpace(existingDirectory) || !Directory.Exists(existingDirectory))
            {
                SetInternalInstallBackupStatus(
                    M("Dynamic.InternalInstall.Backup.NeedExistingFolder"));
                return;
            }

            // 环境工作区不能是原始备份目录本身或位于其中：在创建会话、进入 9008 之前就拒绝，
            // 保证复用永远不会写进原始备份。这里报告的是环境准备问题，不再要求改选备份文件夹。
            var environmentRoot = _workSession?.DirectoryPath ?? _workDirectory?.RootPath;
            if (!string.IsNullOrWhiteSpace(environmentRoot)
                && !IsInternalInstallBackupParentOutsideExisting(environmentRoot, existingDirectory!))
            {
                SetInternalInstallBackupStatus(
                    M(
                        "Dynamic.InternalInstall.Backup.ExistingEnvironmentWorkspaceConflict",
                        existingDirectory!));
                return;
            }

            // 会话只在这次显式校验动作中建立；失败时在进入 9008 之前用本地化错误停下。
            try
            {
                parentPath = TemporaryWorkRoot;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or System.Security.SecurityException)
            {
                SetInternalInstallBackupStatus(
                    M(
                        "Dynamic.InternalInstall.Backup.ExistingEnvironmentWorkspaceUnavailable",
                        exception));
                return;
            }

            // 会话实际路径同样必须在原始备份之外；异常的自定义工作目录可能正好落在来源里面。
            if (!IsInternalInstallBackupParentOutsideExisting(parentPath, existingDirectory!))
            {
                SetInternalInstallBackupStatus(
                    M(
                        "Dynamic.InternalInstall.Backup.ExistingEnvironmentWorkspaceConflict",
                        existingDirectory!));
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            {
                SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.NeedFolder"));
                return;
            }

            parentPath = parent!;
        }

        // 共享模式（含 TF 卡安装）：备份父目录绝不能落在已选原厂 / 项目来源目录里面；来源永不作为当前目录。
        if (IsSharedNonInternalDeviceMode)
        {
            foreach (var source in SharedBackupProtectedSourceDirectories)
            {
                if (string.IsNullOrWhiteSpace(source))
                {
                    continue;
                }

                if (!IsInternalInstallBackupParentOutsideExisting(parentPath, source!))
                {
                    SetInternalInstallBackupStatus(
                        M("Dynamic.InternalInstall.Backup.ExistingWorkRootConflict", source!));
                    return;
                }
            }

            // 即将开始全新备份：先作废旧准备（卸载优先，再维护）。
            // 卸载准备本身调用本实现时已无自有准备对象，helper 自带的保护判定允许此处安全空转。
            if (IsModernUserdataUninstallMode)
            {
                InvalidateModernUserdataUninstallPreparation();
            }

            InvalidateBootMaintenancePreparation();
        }

        var client = _internalInstallEdlClient;
        var entry = _internalInstallEdlEntry;
        var reuse = client is not null && _internalInstallEdlTools is not null && entry is not null;

        if (!reuse && _internalInstallEdlEntryAttempted)
        {
            // 进入 9008 的结果尚未确认：不允许第二次自动进入，也不允许假装没有发生。
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.EntryUnconfirmed"));
            return;
        }

        // 信任的 EDL 配置只按实际核对到的型号选择：缺失、不完整、不支持这台平板的完整身份，
        // 或还没有随附工具归档时，一律停在安卓，不发设备命令，也不解包任何工具。
        var selectedIdentity = storedAndroid.Identity;

        // 当前模式的写入路线尚未开放的型号（TB710FU 的维护 / 卸载 / TF 卡）：在进入 9008 之前停下。
        if (IsCurrentModeRoutePending(selectedIdentity.Model))
        {
            SetInternalInstallBackupStatus(
                M("Dynamic.Model.RoutePending", UiText.ModelName(selectedIdentity.Model)));
            return;
        }

        var profile = EdlDeviceProfiles.FindByModel(selectedIdentity.Model);
        if (profile is null
            || !profile.IsComplete
            || !profile.SupportsIdentity(selectedIdentity)
            || string.IsNullOrWhiteSpace(profile.ArchiveLogicalName))
        {
            SetInternalInstallBackupStatus(
                M(
                    "Dynamic.InternalInstall.Backup.ProfileUnavailable",
                    UiText.ModelName(selectedIdentity.Model),
                    Placeholder(selectedIdentity.Firmware?.DisplayId)));
            return;
        }

        if (reuse && !InternalInstallEntryMatchesCheckedDevice(entry!))
        {
            // 现有会话不是这次检查确认的那台平板：停止，但保留会话与工具，等用户回到第 1 步重查。
            ReleaseInternalInstallBackupObject();
            RenderInternalInstallBackupDetail();
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.BindingChanged"));
            RefreshInternalInstallActions();
            return;
        }

        // 上一份备份对象与其派生结果先作废；客户端、工具链与 9008 证据保持原样。
        ReleaseInternalInstallBackupObject();

        // 内部安装自动备份真正开始时先报告「正在自动备份」；在真实读取之前登记待定备份令牌，
        // 该令牌与本次读取的实际生命周期绑定，成功时转移，失败/取消时放弃。
        if (internalAutoBranch)
        {
            InternalInstallAutomaticBackupPanel.Visibility = Visibility.Visible;
        }
        // 新的真实备份尝试开始：作废旧失败尝试快照，只保留本次回调真正完成的 ABL 记录。
        _diagnosticAttemptBootEvidence = null;
        var diagnosticAblCaptures = new List<DiagnosticBootFile>();
        ClearInternalInstallRetainedBackupEvidence();
        RenderInternalInstallBackupDetail();
        SetInternalInstallBackupProgressIndeterminate(true);
        // 正常进行中不得预告失败：这里只写「正在准备并校验」。
        SetInternalInstallBackupVerified(
            useExisting
                ? M("Dynamic.InternalInstall.Backup.ExistingRunningNote")
                : M("Dynamic.InternalInstall.Backup.RunningNote"));
        if (useExisting)
        {
            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.ExistingRunning"));
        }

        var expected = storedAndroid;
        var existingClient = client;

        _internalInstallOperationActive = true;
        try
        {
            await RunBusyAsync(async token =>
            {
                var acceptProgress = true;

                // 本次刚加载、尚未交给字段的工具链；只要还没进入 9008，失败时就释放它自己的暂存目录。
                EdlToolchain? pendingTools = null;
                Guid? pending = null;

                try
                {
                    EdlClient activeClient;

                    if (existingClient is null)
                    {
                        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.PreparingTools"));

                        // 只解包所选可信配置自己的归档，绝不回退到固定资源名。
                        using var archive = Assembly.GetExecutingAssembly()
                            .GetManifestResourceStream(profile.ArchiveLogicalName!);
                        if (archive is null)
                        {
                            acceptProgress = false;
                            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.ToolsRequired"));
                            return;
                        }

                        // 工具解包到本次工作目录，与用户选择的备份目录分离。
                        var workRoot = Path.Combine(TemporaryWorkRoot, "tools");
                        var loaded = await EdlToolchain.LoadAsync(archive, workRoot, token);
                        pendingTools = loaded;

                        // 加载结果必须仍然引用同一份内置配置，并且该配置确实支持这台平板的完整身份；
                        // 允许的 display id 集合由配置决定，不再比对写死的单一固件。
                        if (!ReferenceEquals(loaded.Profile, profile)
                            || !profile.SupportsIdentity(expected.Identity))
                        {
                            var loadedModel = UiText.ModelName(loaded.Model);
                            var loadedBuild = loaded.AndroidBuild;

                            // 尚未切换到任何模式：释放这份刚加载、没有被使用的工具链。
                            loaded.Dispose();
                            pendingTools = null;
                            acceptProgress = false;
                            SetInternalInstallBackupStatus(
                                M(
                                    "Dynamic.InternalInstall.Backup.ToolchainMismatch",
                                    loadedModel,
                                    loadedBuild));
                            return;
                        }

                        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.Reproving"));

                        // 模式切换前重新读取真实安卓身份与 SoC 序列号，并与第 1 步的结果逐项比对。
                        var freshIdentity = await transport.ReadAdbIdentityAsync(
                            expected.Identity.Serial,
                            token);
                        var maintenance = new MaintenanceEntry(
                            transport.AdbPath,
                            transport.FastbootPath,
                            _runner);
                        var freshAndroid = await maintenance.ReadAndroidAsync(freshIdentity, token);

                        // 除与原检查逐项一致外，重新读到的完整身份也必须仍被所选可信配置支持。
                        if (!InternalInstallAndroidMatches(expected, freshAndroid)
                            || !profile.SupportsIdentity(freshAndroid.Identity))
                        {
                            loaded.Dispose();
                            pendingTools = null;
                            InvalidateInternalInstallCheckFromMismatch();
                            SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.IdentityMismatch"));
                            acceptProgress = false;
                            return;
                        }

                        if (internalAutoBranch && !useExisting
                            && profile.Model == "TB323FU"
                            && _internalInstallDeviceCheck is { FastbootLockState: BootloaderState.Locked, CurrentSlot: "a" or "b" } checkedSlot)
                        {
                            var slotCheck = new InternalInstallDeviceCheck(
                                transport.AdbPath,
                                transport.FastbootPath,
                                _runner);
                            try
                            {
                                await slotCheck.RequireUnchangedAndroidSlotAsync(
                                    freshIdentity.Serial,
                                    checkedSlot.CurrentSlot!,
                                    token);
                            }
                            catch (InvalidOperationException)
                            {
                                InvalidateInternalInstallCheckFromMismatch();
                                throw;
                            }
                        }

                        // 已有采样时才在进入 9008 之前刷新一次；没有采样就不凭空补一个。
                        if (_internalInstallPower is not null)
                        {
                            _internalInstallPower = await CaptureInternalInstallPowerAsync(
                                transport.AdbPath,
                                freshIdentity.Serial,
                                token);
                            RenderInternalInstallPower();
                        }

                        // 工具链先落到字段：进入 9008 之后即使失败也保留现场供诊断。
                        _internalInstallEdlTools = loaded;
                        pendingTools = null;

                        _internalInstallEdlEntryAttempted = true;
                        SetInternalInstallBackupStatus(M("Dynamic.InternalInstall.Backup.EnteringEdl"));

                        // 整个流程只会在这里真实进入一次 9008，不自动重试、不回退手动 Fastboot；
                        // 显式传入刚加载并核对过的可信配置，绝不使用默认 G4 重载或自行构造配置。
                        var entered = await new EdlEntry(
                                transport.AdbPath,
                                _runner,
                                new WindowsEdlEndpointDiscovery())
                            .EnterAsync(freshAndroid, loaded.Profile, token);

                        _internalInstallEdlEntry = entered;
                        activeClient = new EdlClient(
                            loaded,
                            entered,
                            _runner,
                            new WindowsEdlEndpointDiscovery());
                        _internalInstallEdlClient = activeClient;
                    }
                    else
                    {
                        // 复用同一会话：不重新加载工具链、不再走 adb、也不再进入 9008。
                        activeClient = existingClient;
                    }

                    SetInternalInstallBackupProgressIndeterminate(true);
                    SetInternalInstallBackupStatus(
                        useExisting
                            ? M("Dynamic.InternalInstall.Backup.ExistingRunning")
                            : M("Dynamic.InternalInstall.Backup.Reading"));

                    // 非内部共享路线复用已有会话时，客户端可能还没有首次 Sahara 证明：
                    // 在真正的读取之前只读探测一次，失败照常走异常处理。
                    if (IsSharedNonInternalDeviceMode
                        && activeClient is { } sharedProbeClient
                        && !sharedProbeClient.HasInitialSaharaProof)
                    {
                        await sharedProbeClient.ProbeAsync(0, true, token);
                    }

                    var progress = new Progress<InternalBackupProgress>(report =>
                    {
                        // 终态一旦写出，迟到的进度回调不允许再覆盖它。
                        if (!acceptProgress)
                        {
                            return;
                        }

                        RenderInternalInstallBackupProgress(report);
                    });

                    // 唯一一次真实调用：已有模式只校验原始目录，正常模式才在父目录下新建子目录。
                    // 修复模式（非内部使用板备份分支）走修复专用助手，其他模式保持原样。
                    InternalBackupSet? set;
                    UiMessage? recoveredSourceStatus = null;
                    if (internalAutoBranch)
                    {
                        SetInternalInstallBackupStatus(M("Dynamic.RecoverySource.ReadingBoard"));
                        // 连接/前置检查已完成、真实读取开始之前先登记内部自动分支的待定备份令牌；
                        // 该令牌与本次读取的实际生命周期绑定，成功时转移，失败/取消时放弃。
                        pending = _workSession?.BeginRecoveryBackup();
                        var prepared = await TryPrepareInternalRecoverySnapshotAsync(
                            activeClient, parentPath, progress, token);
                        recoveredSourceStatus = prepared.SourceStatus;
                        set = prepared.Snapshot;
                    }
                    else set = null;
                    if (set is null)
                    {
                        if (IsRepairInstallationMode && IsBootMaintenanceMode && !useExisting)
                        {
                            set = await CaptureRepairCurrentAsync(activeClient, parentPath, progress, token);
                        }
                        else set = useExisting
                            ? await InternalInstallBackup.OpenExistingAsync(
                                activeClient,
                                existingDirectory!,
                                progress,
                                token)
                            : internalAutoBranch
                            ? await InternalInstallBackup.CreateForFirstInstallAsync(
                                activeClient,
                                parentPath,
                                _internalInstallDeviceCheck,
                                progress,
                                token,
                                diagnosticAblCaptures.Add)
                            : await InternalInstallBackup.CreateAsync(
                                activeClient,
                                parentPath,
                                progress,
                                token);
                    }

                    acceptProgress = false;

                    // 非内部共享路线：备份真实返回后、提交之前，先从备份目录读取真实历史身份。
                    // 源备份租约先保存在局部；读取失败时释放它并按失败处理，文件 / 客户端 / entry / 工具全部保留。
                    if (IsSharedNonInternalDeviceMode && !useExisting)
                    {
                        var pendingSet = set;
                        try
                        {
                            var sharedHistory = await BootMaintenanceBackend.ReadHistoricalIdentityAsync(
                                pendingSet.DirectoryPath,
                                token);

                            // 读取成功才提交真实备份与真实历史；这是当前清单锚点，不是当前 OS / 锁态声明。
                            _internalInstallBackup = pendingSet;
                            _bootMaintenanceHistoricalIdentity = sharedHistory;
                        }
                        catch
                        {
                            pendingSet.Dispose();
                            throw;
                        }
                    }
                    else
                    {
                        if (internalAutoBranch)
                        {
                            // 局部令牌已在实际读取前登记；此处只把它转移到活跃尝试字段。
                            _internalInstallActiveBackupAttempt = pending;
                            pending = null;
                        }
                        _internalInstallBackup = set;
                    }

                    if (recoveredSourceStatus is not null)
                    {
                        SetInternalInstallBackupProgressIndeterminate(false, 100);
                        SetInternalInstallBackupVerified(M("Dynamic.InternalInstall.Backup.KeepEdl"));
                        RenderInternalInstallBackupDetail();
                        SetInternalInstallBackupStatus(recoveredSourceStatus);
                    }
                    else RenderInternalInstallBackupSuccess(useExisting ? set : _internalInstallBackup!, useExisting);
                    RefreshInternalInstallActions();
                }
                catch (OperationCanceledException)
                {
                    acceptProgress = false;
                    _internalInstallBackup = null;
                    StopInternalInstallBackupProgress();
                    // 已有模式从不声称新建了子目录；只说明校验取消、原始目录保持原样。
                    SetInternalInstallBackupStatus(
                        useExisting
                            ? M(
                                "Dynamic.InternalInstall.Backup.ExistingCancelled",
                                existingDirectory!)
                            : M("Dynamic.InternalInstall.Backup.Cancelled", parentPath));
                    SetInternalInstallBackupVerified(
                        InternalInstallBackupFailureNote(internalAutoBranch, useExisting));
                    RenderInternalInstallBackupDetail();
                    throw;
                }
                catch (Exception exception) when (exception is IOException
                    or UnauthorizedAccessException
                    or InvalidDataException
                    or InvalidOperationException
                    or TimeoutException
                    or ArgumentException
                    or NotSupportedException
                    or NotImplementedException)
                {
                    acceptProgress = false;
                    _internalInstallBackup = null;

                    var failure = useExisting
                        ? M(
                            "Dynamic.InternalInstall.Backup.ExistingFailed",
                            exception,
                            existingDirectory!)
                        : M(
                            "Dynamic.InternalInstall.Backup.Failed",
                            exception,
                            parentPath);

                    StopInternalInstallBackupProgress();
                    SetInternalInstallBackupStatus(failure);
                    SetInternalInstallBackupVerified(
                        InternalInstallBackupFailureNote(internalAutoBranch, useExisting));
                    RenderInternalInstallBackupDetail();
                    AppendLocalizedLog(failure);
                    // 首次安装自动备份失败：把本次尝试已完成的 ABL 捕获快照发布到诊断状态；
                    // 其余（含已有备份模式）传 null，按既有流程清除旧快照。
                    RecordDiagnosticFailure(
                        M("Dynamic.Diagnostics.Stage.Backup"),
                        InstallerLog.DescribeFailure(exception),
                        UiText.DisplayError(exception),
                        internalAutoBranch && !useExisting ? diagnosticAblCaptures : null);
                }
                finally
                {
                    // 未转移的待定令牌一律放弃；只处理本尝试登记的令牌，不动其它活跃写入保护。
                    if (pending is { } abandoned)
                    {
                        _workSession?.AbandonRecoveryBackup(abandoned);
                    }

                    // 本次工作已结束却没有留下完整备份（含工具链 / 身份校验的提前返回）：此刻才把运行提示换成失败提示；
                    // 成功返回的备份已写入 KeepEdl，绝不覆盖。
                    if (_internalInstallBackup is null)
                    {
                        SetInternalInstallBackupVerified(
                            InternalInstallBackupFailureNote(internalAutoBranch, useExisting));
                    }

                    // 从未用于任何设备命令的暂存工具链在失败后释放；已经进入 9008 的那一份由字段保留。
                    if (pendingTools is not null
                        && !ReferenceEquals(pendingTools, _internalInstallEdlTools))
                    {
                        try
                        {
                            pendingTools.Dispose();
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                }
            });
        }
        finally
        {
            // 只有客户端命令确实返回之后才解除保护；进入 9008 的字段与工具链继续保留。
            _internalInstallOperationActive = false;
            RefreshInternalInstallActions();
            UpdateSummary();
        }
    }

    /// <summary>
    /// 内部安装自动分支：先尝试从平板读取既有恢复目录；已校验的出厂 GPT 返回 null，
    /// 让首次安装捕获新的备份，无效归档转为已校验的电脑目录回退。
    /// </summary>
    private async Task<(InternalBackupSet? Snapshot, UiMessage? SourceStatus)>
        TryPrepareInternalRecoverySnapshotAsync(
            EdlClient activeClient,
            string parentPath,
            IProgress<InternalBackupProgress>? progress,
            CancellationToken token)
    {
        if (!ReferenceEquals(_rejectedInternalBoardClient, activeClient))
        {
            BoardRecoveryExtraction? extraction = null;
            InternalBackupSet? recovery = null;
            try
            {
                try
                {
                    extraction = await BoardRecoveryBackup.ReadDirectoryAsync(
                        activeClient, parentPath, TemporaryWorkRoot, token, allowRetainedCopy: false,
                        validateInternalInstallLayout: true);
                    if (extraction is null)
                    {
                        // 权威判定为出厂（无内部安装布局）：直接走正常首次安装流程。
                        return (null, null);
                    }
                    else
                    {
                        // 租约跨打开、绑定与准备快照存活；失败时先释放锁再执行租约清理。
                        recovery = await InternalInstallBackup.OpenRecoveryAsync(
                            activeClient, extraction.DirectoryPath, token: token);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException
                    or IOException
                    or TimeoutException
                    or UnauthorizedAccessException
                    or InvalidDataException
                    or System.Text.Json.JsonException
                    or FormatException)
                {
                    AppendLocalizedLog(M("Dynamic.RecoverySource.BoardInvalid", error.Message));
                    _rejectedInternalBoardClient = activeClient;
                }

                if (recovery is not null)
                {
                    var set = await InternalInstallBackup.CreatePreparationSnapshotAsync(
                        activeClient, recovery, TemporaryWorkRoot, progress, token);
                    _internalInstallRecoverySource = recovery;
                    _boardRecoveryDiscoveredDirectory = extraction!.DirectoryPath;
                    _boardRecoveryAttemptManifest = set.ManifestSha256;
                    extraction.Retain();
                    recovery = null;
                    return (set, M("Dynamic.RecoverySource.BoardReady", _internalInstallRecoverySource.DirectoryPath));
                }
            }
            finally
            {
                recovery?.Dispose();
                extraction?.Dispose();
            }
        }

        return await ChooseRecoveryFromPcAsync(activeClient, progress, token);
    }

    private async Task<(InternalBackupSet? Snapshot, UiMessage? SourceStatus)> ChooseRecoveryFromPcAsync(
        EdlClient activeClient,
        IProgress<InternalBackupProgress>? progress,
        CancellationToken token)
    {
        SetInternalInstallBackupStatus(M("Dynamic.RecoverySource.BoardRetryWithPc"));
        if (!ConfirmInternalInstallBackupFolderSelection("Dynamic.RecoverySource.PickOriginalExplain"))
        {
            throw new OperationCanceledException(token);
        }
        var selected = PickExistingDirectory(null, "Dynamic.RecoverySource.PickOriginal");
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(selected))
        {
            if (ReferenceEquals(_rejectedInternalBoardClient, activeClient))
            {
                _rejectedInternalBoardClient = null;
            }
            throw new OperationCanceledException(token);
        }
        var resolved = UninstallBackupDirectorySelection.Resolve(selected!);
        if (resolved is null
            || resolved.Kind != UninstallBackupDirectorySelection.SelectionKind.Selected
            || resolved.DirectoryPath is null)
        {
            throw new LocalizedInvalidOperationException(M("Dynamic.RecoverySource.NeedOriginal"), T("Dynamic.RecoverySource.NeedOriginal"));
        }

        var directoryPath = resolved.DirectoryPath;
        var workRoot = TemporaryWorkRoot;
        if (!IsInternalInstallBackupParentOutsideExisting(workRoot, directoryPath))
        {
            throw new LocalizedInvalidOperationException(
                M("Dynamic.InternalInstall.Backup.ExistingWorkRootConflict", directoryPath),
                T("Dynamic.InternalInstall.Backup.ExistingWorkRootConflict", directoryPath));
        }
        InternalBackupSet? recovery = null;
        try
        {
            recovery = await InternalInstallBackup.OpenRecoveryAsync(activeClient, directoryPath, token: token);
            var set = await InternalInstallBackup.CreatePreparationSnapshotAsync(
                activeClient, recovery!, workRoot, progress, token);
            _internalInstallRecoverySource = recovery;
            _boardRecoveryDiscoveredDirectory = null;
            _boardRecoveryAttemptManifest = set.ManifestSha256;
            recovery = null;
            AppendLocalizedLog(M("Dynamic.RecoverySource.PcReady", directoryPath));
            return (set, M("Dynamic.RecoverySource.PcReady", directoryPath));
        }
        finally
        {
            recovery?.Dispose();
        }
    }

    // ---------- 结果渲染 ----------

    /// <summary>按 Core 的四个稳定阶段与真实计数绘制进度；总量未知时只显示「正在确认」，不写 0%。</summary>
    private void RenderInternalInstallBackupProgress(InternalBackupProgress report)
    {
        if (!_ready)
        {
            return;
        }

        var stage = M(InternalInstallBackupStageKey(report.Stage));
        var detail = report.Role is null
            ? stage
            : M("Dynamic.InternalInstall.Backup.Progress.Role", stage, report.Role);

        if (report.TotalBytes <= 0 && report.TotalFiles <= 0)
        {
            // 总数尚未确定：进度条保持不确定状态，绝不填一个编造的百分比。
            InternalInstallBackupProgressBar.IsIndeterminate = true;
            InternalInstallBackupProgressBar.Value = 0;
            SetInternalInstallBackupStatus(
                M("Dynamic.InternalInstall.Backup.Progress.Discovering", detail));
            return;
        }

        var ratio = report.TotalBytes > 0
            ? (double)report.CompletedBytes / report.TotalBytes
            : (double)report.CompletedFiles / report.TotalFiles;

        InternalInstallBackupProgressBar.IsIndeterminate = false;
        InternalInstallBackupProgressBar.Value = Math.Clamp(ratio * 100d, 0d, 100d);

        SetInternalInstallBackupStatus(
            M(
                "Dynamic.InternalInstall.Backup.Progress.Counters",
                detail,
                report.CompletedFiles,
                report.TotalFiles,
                FormatBytes(report.CompletedBytes),
                FormatBytes(report.TotalBytes)));
    }

    private void RenderInternalInstallBackupSuccess(InternalBackupSet set, bool useExisting)
    {
        InternalInstallBackupProgressBar.IsIndeterminate = false;
        InternalInstallBackupProgressBar.Value = 100;

        // 复用模式明确写「已有备份已校验」；修复模式使用修复专属成功 / KeepEdl 文案，
        // 其余详情仍只来自真实返回的集合。
        if (IsRepairInstallationMode)
        {
            SetInternalInstallBackupStatus(M("Dynamic.BootMaintenance.Repair.Succeeded", set.Files.Count));
            SetInternalInstallBackupVerified(M("Dynamic.BootMaintenance.Repair.BackupKeepEdl"));
        }
        else
        {
            SetInternalInstallBackupStatus(
                useExisting
                    ? M("Dynamic.InternalInstall.Backup.ExistingSucceeded", set.Files.Count)
                    : M("Dynamic.InternalInstall.Backup.Succeeded", set.Files.Count));
            SetInternalInstallBackupVerified(M("Dynamic.InternalInstall.Backup.KeepEdl"));
        }
        RenderInternalInstallBackupDetail();
        AppendLocalizedLog(
            M(
                useExisting
                    ? "Dynamic.InternalInstall.Backup.ExistingSucceededLog"
                    : "Dynamic.InternalInstall.Backup.SucceededLog",
                set.DirectoryPath,
                set.ManifestSha256));
    }

    /// <summary>
    /// 备份位置详情：目录、清单与清单摘要全部来自实际返回的备份对象；没有结果时写未知，
    /// 不推测路径、不拼一个假的摘要。
    /// </summary>
    private void RenderInternalInstallBackupDetail()
    {
        if (!_ready)
        {
            return;
        }

        // 每次重绘都按字段回写模式控件，语言 / 主题切换不会丢掉用户已有的选择。
        SyncInternalInstallBackupModeControls();

        SetText(InternalInstallBackupDetailTitle, "Dynamic.InternalInstall.Backup.DetailTitle");
        SetText(InternalInstallBackupFolderLabel, "Dynamic.InternalInstall.Backup.DetailDirectoryLabel");
        SetText(InternalInstallBackupManifestLabel, "Dynamic.InternalInstall.Backup.DetailManifestLabel");
        SetText(
            InternalInstallBackupManifestHashLabel,
            "Dynamic.InternalInstall.Backup.DetailManifestHashLabel");

        // 退出维护后只读锁会释放，但已确认的目录、清单与摘要作为证据继续显示，不丢字符串。
        var set = IsInternalInstallMode ? _internalInstallRecoverySource ?? _internalInstallBackup : _internalInstallBackup;
        SetText(
            InternalInstallBackupDirectoryText,
            "Dynamic.RawValue",
            set?.DirectoryPath ?? _internalInstallRetainedBackupDirectory ?? UnknownValue);
        SetText(
            InternalInstallBackupManifestText,
            "Dynamic.RawValue",
            set?.ManifestPath ?? _internalInstallRetainedBackupManifest ?? UnknownValue);
        SetText(
            InternalInstallBackupManifestHashText,
            "Dynamic.RawValue",
            set?.ManifestSha256 ?? _internalInstallRetainedBackupManifestHash ?? UnknownValue);
    }

    private void SetInternalInstallBackupStatus(UiMessage message)
    {
        if (!_ready)
        {
            return;
        }

        SetText(InternalInstallBackupStatusText, message);

        // 卸载中全新备份页不可见：把同一份真实状态同时写到可见的来源页准备状态栏。
        // 修复模式同样隐藏备份页，需要同一份真实状态。(仅状态镜像，不产生写入。)
        if (IsModernUserdataUninstallMode || IsRepairInstallationMode)
        {
            SetText(BootMaintenancePrepareStatusText, message);
        }
    }

    private void SetInternalInstallBackupVerified(UiMessage message)
    {
        if (!_ready)
        {
            return;
        }

        SetText(InternalInstallBackupVerifiedText, message);
    }

    /// <summary>
    /// 备份失败后的「下一步」提示：首次安装的自动分支没有「开始备份」按钮，必须指向自动备份面板上
    /// 真实可见的动作按钮；共享 / 交互备份页继续保留原来的「开始备份」/「校验已有备份」文案。
    /// </summary>
    private UiMessage InternalInstallBackupFailureNote(bool internalAutoBranch, bool useExisting)
    {
        if (internalAutoBranch)
        {
            return M("Dynamic.InternalInstall.Backup.AutomaticFailedNote");
        }

        return M(
            useExisting
                ? "Dynamic.InternalInstall.Backup.ExistingFailedNote"
                : "Dynamic.InternalInstall.Backup.FailedNote");
    }

    private void SetInternalInstallBackupProgressIndeterminate(bool indeterminate, double value = 0d)
    {
        if (!_ready)
        {
            return;
        }

        InternalInstallBackupProgressBar.IsIndeterminate = indeterminate;
        InternalInstallBackupProgressBar.Value = indeterminate ? 0d : Math.Clamp(value, 0d, 100d);
    }

    /// <summary>停止不确定动画，但保留已经实际观察到的比例；失败时绝不把进度补到满格。</summary>
    private void StopInternalInstallBackupProgress()
    {
        if (!_ready)
        {
            return;
        }

        InternalInstallBackupProgressBar.IsIndeterminate = false;
    }

    /// <summary>Core 的四个稳定阶段各自对应的显示文案；未知阶段只写通用说明，不猜进度含义。</summary>
    private static string InternalInstallBackupStageKey(string stage) => stage switch
    {
        "reading-gpt" => "Dynamic.InternalInstall.Backup.Progress.ReadingGpt",
        "reading-partition" => "Dynamic.InternalInstall.Backup.Progress.ReadingPartition",
        "verifying" => "Dynamic.InternalInstall.Backup.Progress.Verifying",
        "complete" => "Dynamic.InternalInstall.Backup.Progress.Complete",
        _ => "Dynamic.InternalInstall.Backup.Progress.Working",
    };

    /// <summary>
    /// 复用已有备份时的工作目录约束：完整路径规范化后，父目录既不能等于原始备份目录，
    /// 也不能位于它内部（Windows 大小写不敏感，并按分隔符边界比较）。同级或上级父目录允许。
    /// </summary>
    private static bool IsInternalInstallBackupParentOutsideExisting(
        string parent,
        string existingDirectory)
    {
        try
        {
            var normalizedParent = NormalizeInternalInstallDirectoryPath(parent);
            var normalizedExisting = NormalizeInternalInstallDirectoryPath(existingDirectory);
            if (normalizedParent.Length == 0 || normalizedExisting.Length == 0)
            {
                return false;
            }

            if (string.Equals(
                normalizedParent,
                normalizedExisting,
                StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var existingPrefix = normalizedExisting.EndsWith(
                Path.DirectorySeparatorChar.ToString(),
                StringComparison.Ordinal)
                ? normalizedExisting
                : normalizedExisting + Path.DirectorySeparatorChar;

            return !normalizedParent.StartsWith(
                existingPrefix,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or IOException)
        {
            // 路径无法规范化时一律拒绝复用，由调用方显示同一个本地化原因。
            return false;
        }
    }

    private static string NormalizeInternalInstallDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    // ---------- 证据比对与失效 ----------

    /// <summary>重新读取到的安卓身份必须与第 1 步完全一致，才允许切换模式。</summary>
    private static bool InternalInstallAndroidMatches(
        AndroidMaintenanceIdentity expected,
        AndroidMaintenanceIdentity actual)
    {
        var left = expected.Identity;
        var right = actual.Identity;
        if (left is null || right is null)
        {
            return false;
        }

        return string.Equals(left.Model, right.Model, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Serial, right.Serial, StringComparison.Ordinal)
            && string.Equals(
                left.Firmware?.DisplayId,
                right.Firmware?.DisplayId,
                StringComparison.Ordinal)
            && string.Equals(expected.SocSerial, actual.SocSerial, StringComparison.Ordinal);
    }

    /// <summary>
    /// 现有客户端的绑定必须仍是本次确认（完整检查或共享读取事实）的那台平板；
    /// Core 会在每条命令前重新枚举实际端点。
    /// </summary>
    private bool InternalInstallEntryMatchesCheckedDevice(EdlEntryResult entry)
    {
        var expected = CurrentAndroidForBackup;
        if (expected is null)
        {
            return false;
        }

        return InternalInstallAndroidMatches(expected, entry.AndroidIdentity);
    }

    /// <summary>
    /// 身份不一致时直接作废检查结论与派生界面（不经过会因为「操作进行中」提前返回的清理入口），
    /// 并清掉备份门槛；绝不改写用户已选的目录，也不碰设备。
    /// </summary>
    private void InvalidateInternalInstallCheckFromMismatch()
    {
        _internalInstallDeviceCheck = null;
        _internalInstallPower = null;
        // 身份不一致时共享读取事实同源作废。
        ClearSharedAndroidIdentity();
        ReleaseInternalInstallBackupObject();
        RenderInternalInstallCheckPlaceholders();
        SetInternalInstallCheckStatus(M("Dynamic.InternalInstall.Backup.IdentityMismatch"));
        RenderInternalInstallBackupDetail();
        StopInternalInstallBackupProgress();
        RefreshInternalInstallActions();
    }

    /// <summary>释放备份对象只持有的只读锁；备份文件、清单与元数据一律保留。</summary>
    private void ReleaseInternalInstallBackupObject()
    {
        // 卸载模式优先：方案对象先于备份租约作废（helper 自带保护状态守卫）。
        if (IsModernUserdataUninstallMode)
        {
            InvalidateModernUserdataUninstallPreparation();
        }

        // 备份对象一换，容量规划与旧确认对象都必须作废；有效的系统包可以留到同一型号的下一次备份。
        InvalidateInternalInstallAllocation(clearPackage: false);
        _internalInstallRecoverySource?.Dispose();
        _internalInstallRecoverySource = null;
        _boardRecoveryAttemptManifest = null;

        _internalInstallActiveBackupAttempt = null;

        var backup = _internalInstallBackup;
        _internalInstallBackup = null;
        if (backup is null)
        {
            return;
        }

        try
        {
            backup.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------- 离开保护与生命周期 ----------

    /// <summary>
    /// 最近一次已校验备份的位置、清单、摘要与文件数。退出维护后只读锁会被释放，
    /// 这些字符串继续用于显示证据；从不清空用户文件，也不参与任何安装门槛。
    /// </summary>
    private string? _internalInstallRetainedBackupDirectory;

    private string? _internalInstallRetainedBackupManifest;

    private string? _internalInstallRetainedBackupManifestHash;

    private int _internalInstallRetainedBackupFileCount;

    /// <summary>把当前真实备份对象的位置与摘要复制成显示证据；不保留任何只读句柄。</summary>
    private void RetainInternalInstallBackupEvidence()
    {
        var set = IsInternalInstallMode ? _internalInstallRecoverySource ?? _internalInstallBackup : _internalInstallBackup;
        if (set is null)
        {
            return;
        }

        _internalInstallRetainedBackupDirectory = set.DirectoryPath;
        _internalInstallRetainedBackupManifest = set.ManifestPath;
        _internalInstallRetainedBackupManifestHash = set.ManifestSha256;
        _internalInstallRetainedBackupFileCount = set.Files.Count;
    }

    /// <summary>新一次真实备份开始前清掉上一份显示证据，避免旧目录配在新失败状态旁边。</summary>
    private void ClearInternalInstallRetainedBackupEvidence()
    {
        _internalInstallRetainedBackupDirectory = null;
        _internalInstallRetainedBackupManifest = null;
        _internalInstallRetainedBackupManifestHash = null;
        _internalInstallRetainedBackupFileCount = 0;
    }

    /// <summary>
    /// 只在真实安卓返回已核对通过后调用：保留备份证据并把第 2 步状态改成
    /// 「备份仍在电脑上、维护连接已结束」，绝不声称安卓数据已恢复或安装已完成。
    /// </summary>
    private void RenderInternalInstallBackupAfterVerifiedExit()
    {
        RetainInternalInstallBackupEvidence();

        if (!_ready || _internalInstallRetainedBackupDirectory is null)
        {
            return;
        }

        SetInternalInstallBackupStatus(
            M(
                "Dynamic.InternalInstall.Exit.BackupRetained",
                _internalInstallRetainedBackupDirectory,
                _internalInstallRetainedBackupFileCount,
                _internalInstallRetainedBackupManifestHash ?? UnknownValue));
        SetInternalInstallBackupVerified(M("Dynamic.InternalInstall.Exit.BackupRetainedNote"));
    }

    /// <summary>
    /// 关闭窗口时释放本流程拥有的备份只读锁与暂存工具链。调用方必须已确认没有进行中的操作、
    /// 也没有仍然有效的 9008 会话；这里不删除备份文件，也不处置 runner 或端点发现对象。
    /// </summary>
    private void DisposeInternalInstallResources()
    {
        // 先释放本流程自己生成的方案对象与解包目录，再释放备份只读锁与暂存工具链；
        // 所有文件都保留，这里从不删除备份、方案输出或用户原始包。
        ReleaseInternalInstallArtifacts();
        ReleaseInternalInstallPackage();
        ReleaseInternalInstallBackupObject();

        var tools = _internalInstallEdlTools;
        _internalInstallEdlTools = null;
        _internalInstallEdlClient = null;
        _internalInstallEdlEntry = null;
        _internalInstallEdlEntryAttempted = false;

        if (tools is null)
        {
            return;
        }

        try
        {
            // 只删除工具链自己的 GUID 暂存目录；父目录与备份数据保持原样。
            tools.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
