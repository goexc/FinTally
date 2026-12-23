using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using FinTally.Domain.ValueObjects;
using Microsoft.Win32;

namespace FinTally.App.ViewModels;

public sealed partial class SettingsBackupViewModel
    : ObservableObject, IRecipient<TraySettingsChangedMessage>, IRecipient<DatabaseRestoredMessage>
{
    private readonly SystemOverviewService _overviewService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly DatabaseOptions _databaseOptions;
    private readonly TrayPersistenceOptions _trayOptions;
    private readonly ExportBehaviorOptions _exportOptions;
    private readonly IExportedFileOpener _fileOpener;
    private readonly IWindowsAutoStartService _autoStartService;
    private readonly IStorageLocationService _storageLocationService;
    private readonly IApplicationLifecycleService _lifecycleService;

    [ObservableProperty] private string _dataRootDirectory;
    [ObservableProperty] private string _storageModeBadge;
    [ObservableProperty] private bool _isOnSystemDrive;
    [ObservableProperty] private bool _showSystemDriveWarning;
    [ObservableProperty] private string _systemDriveHintText;
    [ObservableProperty] private bool _canSwitchDataRoot;
    [ObservableProperty] private string _bootstrapNotice;
    [ObservableProperty] private bool _hasBootstrapNotice;
    [ObservableProperty] private string _databasePath;
    [ObservableProperty] private string _backupDirectory;
    [ObservableProperty] private string _mirrorBackupDirectory;
    [ObservableProperty] private bool _protectBackupFilesReadOnly = true;
    [ObservableProperty] private bool _autoBackupBeforeImport = true;
    [ObservableProperty] private string _maxRetentionCountText;
    [ObservableProperty] private string _defaultToleranceText = "0.00";
    [ObservableProperty] private bool _minimizeToTrayOnClose = true;
    [ObservableProperty] private bool _autoOpenExportedFile = true;
    [ObservableProperty] private bool _autoStartWithWindows;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PinBackupButtonText))] private BackupInfo? _selectedBackup;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsAutoStartSupported => _autoStartService.IsSupported;
    public string PinBackupButtonText => SelectedBackup?.IsPinned == true ? "解除备份锁定" : "锁定重要备份";

    public ObservableCollection<BackupInfo> Backups { get; } = [];
    public ObservableCollection<Domain.Entities.AuditLog> AuditLogs { get; } = [];

    public SettingsBackupViewModel(
        SystemOverviewService overviewService,
        IAuditLogRepository auditLogRepository,
        ISettingsRepository settingsRepository,
        DatabaseOptions databaseOptions,
        TrayPersistenceOptions trayOptions,
        ExportBehaviorOptions exportOptions,
        IExportedFileOpener fileOpener,
        IWindowsAutoStartService autoStartService,
        IStorageLocationService storageLocationService,
        IApplicationLifecycleService lifecycleService)
    {
        _overviewService = overviewService;
        _auditLogRepository = auditLogRepository;
        _settingsRepository = settingsRepository;
        _databaseOptions = databaseOptions;
        _trayOptions = trayOptions;
        _exportOptions = exportOptions;
        _fileOpener = fileOpener;
        _autoStartService = autoStartService;
        _storageLocationService = storageLocationService;
        _lifecycleService = lifecycleService;

        StorageLocationInfo loc = storageLocationService.CurrentLocation;
        _dataRootDirectory = loc.DataRootDirectory;
        _isOnSystemDrive = loc.IsOnSystemDrive;
        _canSwitchDataRoot = loc.Mode != StorageLocationMode.PortableDirectory;
        _storageModeBadge = loc.IsOnSystemDrive
            ? $"系统盘 · {loc.ModeDisplay}"
            : $"非系统盘 · {loc.ModeDisplay}";
        _showSystemDriveWarning = loc.IsOnSystemDrive && loc.Mode != StorageLocationMode.PortableDirectory;
        _systemDriveHintText = !string.IsNullOrWhiteSpace(loc.RecommendedNonSystemRoot)
            ? $"当前数据位于系统盘，建议点击「迁移账套目录」迁至 {loc.RecommendedNonSystemRoot}，重装系统后可通过「挂载已有账套」一键找回。"
            : "当前电脑未检测到独立非系统分区，强烈建议配置下方「外部镜像备份目录」（移动硬盘/网盘同步目录）。";
        _bootstrapNotice = loc.BootstrapNotice ?? string.Empty;
        _hasBootstrapNotice = !string.IsNullOrWhiteSpace(loc.BootstrapNotice);

        _databasePath = databaseOptions.DatabasePath;
        _backupDirectory = databaseOptions.BackupDirectory;
        _mirrorBackupDirectory = databaseOptions.MirrorBackupDirectory ?? string.Empty;
        _protectBackupFilesReadOnly = databaseOptions.ProtectBackupFilesReadOnly;
        _maxRetentionCountText = databaseOptions.MaxBackupRetentionCount.ToString();
        _minimizeToTrayOnClose = trayOptions.MinimizeToTrayOnClose;
        _autoOpenExportedFile = exportOptions.AutoOpenExportedFile;
        _autoStartWithWindows = autoStartService.IsSupported && autoStartService.IsEnabled();

        WeakReferenceMessenger.Default.Register<TraySettingsChangedMessage>(this);
        WeakReferenceMessenger.Default.Register<DatabaseRestoredMessage>(this);
    }

    public void Receive(TraySettingsChangedMessage message)
    {
        AutoStartWithWindows = _autoStartService.IsSupported && _autoStartService.IsEnabled();
    }

    private bool _isRefreshingSettings;

    public void Receive(DatabaseRestoredMessage message)
    {
        SelectedBackup = null;
        TaskSafeRunner.FireAndForget(RefreshAsync(), "恢复后刷新系统设置与备份", msg => StatusMessage = msg);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_isRefreshingSettings)
        {
            return;
        }

        _isRefreshingSettings = true;
        try
        {
        IReadOnlyDictionary<string, string> settings = await _settingsRepository.GetAllAsync();
        AutoBackupBeforeImport = !settings.TryGetValue(AppSettingKeys.AutoBackupBeforeImport, out string? ab)
            || !string.Equals(ab, "false", StringComparison.OrdinalIgnoreCase);

        if (settings.TryGetValue(AppSettingKeys.MaxBackupRetention, out string? retStr) && int.TryParse(retStr, out int retVal) && retVal >= 1)
        {
            _databaseOptions.MaxBackupRetentionCount = retVal;
            MaxRetentionCountText = retVal.ToString();
        }

        if (settings.TryGetValue(AppSettingKeys.ToleranceAmountScaled4, out string? tolStr) && long.TryParse(tolStr, out long tolScaled))
        {
            DefaultToleranceText = FinanceMath.FormatAmount2(FinanceMath.FromScaled4(tolScaled));
        }

        string savedMirror = settings.TryGetValue(AppSettingKeys.MirrorBackupDirectory, out string? mirrorVal)
            ? mirrorVal.Trim()
            : string.Empty;
        _databaseOptions.MirrorBackupDirectory = string.IsNullOrWhiteSpace(savedMirror) ? null : savedMirror;
        MirrorBackupDirectory = savedMirror;

        bool protectReadOnly = !settings.TryGetValue(AppSettingKeys.ProtectBackupFilesReadOnly, out string? roStr)
            || !string.Equals(roStr, "false", StringComparison.OrdinalIgnoreCase);
        _databaseOptions.ProtectBackupFilesReadOnly = protectReadOnly;
        ProtectBackupFilesReadOnly = protectReadOnly;

        _trayOptions.LoadFromSettings(settings);
        _exportOptions.LoadFromSettings(settings);
        MinimizeToTrayOnClose = _trayOptions.MinimizeToTrayOnClose;
        AutoOpenExportedFile = _exportOptions.AutoOpenExportedFile;
        AutoStartWithWindows = _autoStartService.IsSupported && _autoStartService.IsEnabled();

        string? prevSelectedFile = SelectedBackup?.FileName;
        Backups.Clear();
        foreach (BackupInfo backup in _overviewService.ListBackups())
        {
            Backups.Add(backup);
        }

        if (!string.IsNullOrWhiteSpace(prevSelectedFile))
        {
            SelectedBackup = Backups.FirstOrDefault(b => string.Equals(b.FileName, prevSelectedFile, StringComparison.OrdinalIgnoreCase));
        }

        AuditLogs.Clear();
        foreach (Domain.Entities.AuditLog log in await _auditLogRepository.GetRecentAsync(80))
        {
            AuditLogs.Add(log);
        }
        }
        finally
        {
            _isRefreshingSettings = false;
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!int.TryParse(MaxRetentionCountText.Trim(), out int retention) || retention is < 1 or > 500)
        {
            System.Windows.MessageBox.Show("热备份保留份数需为 1 ~ 500 之间的整数。", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        if (!decimal.TryParse(DefaultToleranceText.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out decimal tol) || tol < 0m || tol > 10m)
        {
            System.Windows.MessageBox.Show("默认对账容差需为 0 ~ 10 元之间的非负数值（请使用小数点而非逗号）。", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        string normalizedMirror = MirrorBackupDirectory.Trim();
        if (!string.IsNullOrWhiteSpace(normalizedMirror))
        {
            if (!Path.IsPathRooted(normalizedMirror))
            {
                System.Windows.MessageBox.Show("外部镜像备份目录必须是完整的绝对路径（例如 E:\\FinTallyBackup 或云盘同步文件夹）。", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            try
            {
                normalizedMirror = Path.GetFullPath(normalizedMirror)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"外部镜像备份目录路径无效：{ex.Message}", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (IsPathSameOrNested(normalizedMirror, BackupDirectory)
                || IsPathSameOrNested(normalizedMirror, Path.GetDirectoryName(DatabasePath) ?? DataRootDirectory))
            {
                System.Windows.MessageBox.Show("外部镜像备份目录必须独立于本地数据/备份目录，不能相同或互相嵌套。", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }
        }

        IsBusy = true;
        try
        {
            await _settingsRepository.SetAsync(AppSettingKeys.AutoBackupBeforeImport, AutoBackupBeforeImport ? "true" : "false");
            await _settingsRepository.SetAsync(AppSettingKeys.MaxBackupRetention, retention.ToString());
            await _settingsRepository.SetAsync(AppSettingKeys.ToleranceAmountScaled4, FinanceMath.ToScaled4(tol).ToString());
            await _settingsRepository.SetAsync(AppSettingKeys.MinimizeToTrayOnClose, MinimizeToTrayOnClose ? "true" : "false");
            await _settingsRepository.SetAsync(AppSettingKeys.MinimizeToTrayOnMinimize, "false");
            await _settingsRepository.SetAsync(AppSettingKeys.AutoOpenExportedFile, AutoOpenExportedFile ? "true" : "false");
            await _settingsRepository.SetAsync(AppSettingKeys.MirrorBackupDirectory, normalizedMirror);
            await _settingsRepository.SetAsync(AppSettingKeys.ProtectBackupFilesReadOnly, ProtectBackupFilesReadOnly ? "true" : "false");

            _databaseOptions.MaxBackupRetentionCount = retention;
            _databaseOptions.MirrorBackupDirectory = string.IsNullOrWhiteSpace(normalizedMirror) ? null : normalizedMirror;
            _databaseOptions.ProtectBackupFilesReadOnly = ProtectBackupFilesReadOnly;
            MirrorBackupDirectory = normalizedMirror;

            _storageLocationService.EnsureSafetyNoticeFiles(DataRootDirectory, _databaseOptions.MirrorBackupDirectory);

            _trayOptions.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
            _trayOptions.MinimizeToTrayOnMinimize = false;
            _exportOptions.AutoOpenExportedFile = AutoOpenExportedFile;

            string autoStartSummary = "不支持当前模式";
            if (_autoStartService.IsSupported || !AutoStartWithWindows)
            {
                try
                {
                    _autoStartService.SetEnabled(AutoStartWithWindows);
                    autoStartSummary = AutoStartWithWindows ? "已开启" : "已关闭";
                }
                catch (Exception ex)
                {
                    AutoStartWithWindows = _autoStartService.IsEnabled();
                    System.Windows.MessageBox.Show(
                        $"系统参数已保存，但更新开机自启动注册表项失败：{ex.Message}",
                        "开机自启动提示",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                    autoStartSummary = "更新失败";
                }
            }

            await _auditLogRepository.AppendAsync(
                "SETTINGS_UPDATE",
                "app_settings",
                $"更新系统参数：导入前自动备份={(AutoBackupBeforeImport ? "开启" : "关闭")}，热备份留存={retention}份，备份只读保护={(ProtectBackupFilesReadOnly ? "开启" : "关闭")}，外部镜像目录={(string.IsNullOrWhiteSpace(normalizedMirror) ? "未配置" : normalizedMirror)}，默认对账容差=±{FinanceMath.FormatAmount2(tol)}元，导出自动打开={(AutoOpenExportedFile ? "开启" : "关闭")}，关闭隐藏至托盘={(MinimizeToTrayOnClose ? "开启" : "关闭")}，开机自启动={autoStartSummary}");

            StatusMessage = "系统参数、镜像备份与安全保护策略已保存生效。";
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            BackupInfo info = await _overviewService.CreateManualBackupAsync("ManualBackup");
            StatusMessage = info.MirroredSuccessfully
                ? $"热备份创建成功：{info.FileName}（已自动同步至镜像目录）"
                : !string.IsNullOrWhiteSpace(info.MirrorWarning)
                    ? $"本地热备份创建成功：{info.FileName}（镜像同步提醒：{info.MirrorWarning}）"
                    : $"热备份创建成功：{info.FileName}";
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TogglePinSelectedBackupAsync()
    {
        if (IsBusy) return;

        if (SelectedBackup is null)
        {
            System.Windows.MessageBox.Show("请先在左侧备份列表中选择一份热备份。", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        IsBusy = true;
        try
        {
            bool targetPinned = !SelectedBackup.IsPinned;
            string fileName = SelectedBackup.FileName;
            await _overviewService.SetBackupPinnedAsync(fileName, targetPinned);
            StatusMessage = targetPinned
                ? $"已锁定重要备份「{fileName}」，该快照将永久豁免自动轮转清理。"
                : $"已解除备份「{fileName}」的锁定状态。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"更新备份锁定状态失败：{ex.Message}", "操作失败", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportBackupSnapshotAsync()
    {
        if (IsBusy) return;

        var dialog = new SaveFileDialog
        {
            Title = "导出完整校验的 FinTally 账套快照",
            Filter = "FinTally SQLite 账套快照 (*.db)|*.db",
            DefaultExt = ".db",
            FileName = $"fintally_export_{DateTime.Now:yyyyMMdd_HHmmss}.db"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        try
        {
            BackupInfo exported = await _overviewService.ExportBackupSnapshotAsync(dialog.FileName);
            ExportedFileActionResult action = await _fileOpener.HandleExportedFileAsync(exported.FilePath, allowAutoOpen: false);
            StatusMessage = $"已导出校验通过的独立账套快照：{Path.GetFileName(exported.FilePath)}{action.StatusSuffix}";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"导出账套快照失败：{ex.Message}", "导出异常", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BrowseMirrorDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择外部镜像备份目录（推荐移动硬盘、非系统盘或网盘同步目录）",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(MirrorBackupDirectory) && Directory.Exists(MirrorBackupDirectory))
        {
            dialog.InitialDirectory = MirrorBackupDirectory;
        }

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            MirrorBackupDirectory = dialog.FolderName;
            StatusMessage = "已选择新的外部镜像备份目录，请点击「保存系统设置」使其生效。";
        }
    }

    [RelayCommand]
    private void ClearMirrorDirectory()
    {
        MirrorBackupDirectory = string.Empty;
        StatusMessage = "已清空外部镜像目录输入框，请点击「保存系统设置」确认关闭镜像同步。";
    }

    [RelayCommand]
    private async Task SyncMirrorBackupsNowAsync()
    {
        if (IsBusy) return;

        string targetMirror = MirrorBackupDirectory.Trim();
        if (string.IsNullOrWhiteSpace(targetMirror))
        {
            System.Windows.MessageBox.Show("请先选择或填写「外部镜像备份目录」并保存设置。", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        if (!string.Equals(targetMirror, _databaseOptions.MirrorBackupDirectory ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            await SaveSettingsAsync();
            if (string.IsNullOrWhiteSpace(_databaseOptions.MirrorBackupDirectory))
            {
                return;
            }
        }

        IsBusy = true;
        try
        {
            MirrorSyncResult result = await _overviewService.SyncBackupsToMirrorAsync();
            StatusMessage = result.FailedCount == 0
                ? $"镜像同步完成：新同步 {result.CopiedCount} 份，已存在跳过 {result.SkippedExistingCount} 份。"
                : $"镜像同步部分失败：新同步 {result.CopiedCount} 份，失败 {result.FailedCount} 份（{string.Join("；", result.Warnings.Take(2))}）。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"同步至外部镜像目录失败：{ex.Message}", "同步失败", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task MigrateDataRootAsync()
    {
        if (IsBusy) return;
        if (!CanSwitchDataRoot)
        {
            System.Windows.MessageBox.Show(
                "当前正处于便携模式（应用目录存在 portable.mode 标记文件），如需改用自定义数据目录请先移除或编辑该标记文件。",
                "便携模式说明",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "选择新的账套数据根目录（建议在非系统盘新建或选择独立文件夹，如 D:\\FinTallyData）",
            Multiselect = false
        };

        string? recommended = _storageLocationService.CurrentLocation.RecommendedNonSystemRoot;
        if (!string.IsNullOrWhiteSpace(recommended))
        {
            string? recRoot = Path.GetPathRoot(recommended);
            if (!string.IsNullOrWhiteSpace(recRoot) && Directory.Exists(recRoot))
            {
                dialog.InitialDirectory = Directory.Exists(recommended) ? recommended : recRoot;
            }
        }

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        string selectedDir = dialog.FolderName.Trim();
        string? root = Path.GetPathRoot(selectedDir);
        if (!string.IsNullOrWhiteSpace(root)
            && string.Equals(
                selectedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            selectedDir = Path.Combine(root, "FinTallyData");
        }

        IsBusy = true;
        try
        {
            TargetDirectoryInspectionResult inspection = await _storageLocationService.InspectTargetDirectoryAsync(selectedDir);
            if (!inspection.IsValid)
            {
                System.Windows.MessageBox.Show(inspection.Message, "目标目录校验未通过", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (inspection.HasExistingDatabase)
            {
                string tip = inspection.ExistingDatabaseValid
                    ? $"目标目录「{inspection.NormalizedDataRoot}」已存在有效的 FinTally 历史账套。\n\n为防覆盖历史数据，已阻止迁移覆盖；如果您希望直接恢复使用该历史账套，请点击「挂载已有账套」。"
                    : $"目标目录「{inspection.NormalizedDataRoot}」已存在 data\\fintally.db 文件（未通过校验），请选择空白目录进行迁移。";
                System.Windows.MessageBox.Show(tip, "发现已有账套文件", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            string systemDriveNote = inspection.IsOnSystemDrive
                ? "\n注意：所选目录仍位于系统盘，防重装系统效果有限，建议优先选择非系统盘。\n"
                : string.Empty;

            System.Windows.MessageBoxResult confirm = System.Windows.MessageBox.Show(
                $"确认将当前财务账套与历史热备份安全迁移至以下目录吗？\n\n源目录：{DataRootDirectory}\n目标目录：{inspection.NormalizedDataRoot}{systemDriveNote}\n安全说明：\n1. 系统将通过 SQLite 在线一致性快照（VACUUM INTO）+ 完整性校验完成迁移；\n2. 原目录中的所有文件将完整保留作为兜底副本，绝不删除；\n3. 迁移完成后需重启 FinTally 切换到新目录。",
                "确认迁移账套数据目录",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);

            if (confirm != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            DataRootSwitchResult result = await _storageLocationService.SwitchOrMigrateDataRootAsync(
                inspection.NormalizedDataRoot,
                DataRootSwitchMode.MigrateCurrentLedger);

            await _auditLogRepository.AppendAsync(
                "STORAGE_MIGRATE",
                result.TargetDataRoot,
                result.Summary);

            StatusMessage = result.Summary;

            System.Windows.MessageBoxResult restartChoice = System.Windows.MessageBox.Show(
                $"{result.Summary}\n\n是否立即自动重启 FinTally 以切换到新数据目录？",
                "迁移完成",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (restartChoice == System.Windows.MessageBoxResult.Yes)
            {
                _lifecycleService.RequestRestart();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"迁移账套目录失败：{ex.Message}", "迁移异常", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AttachExistingDataRootAsync()
    {
        if (IsBusy) return;
        if (!CanSwitchDataRoot)
        {
            System.Windows.MessageBox.Show(
                "当前正处于便携模式（应用目录存在 portable.mode 标记文件），如需挂载其他目录请先移除或编辑该标记文件。",
                "便携模式说明",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "选择重装系统前保留的 FinTally 账套根目录（内含 data\\fintally.db）",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        IsBusy = true;
        try
        {
            TargetDirectoryInspectionResult inspection = await _storageLocationService.InspectTargetDirectoryAsync(dialog.FolderName);
            if (!inspection.IsValid)
            {
                System.Windows.MessageBox.Show(inspection.Message, "目标目录校验未通过", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (!inspection.HasExistingDatabase)
            {
                System.Windows.MessageBox.Show(
                    $"目录「{inspection.NormalizedDataRoot}」中未找到 data\\fintally.db 账套文件。\n\n请选择包含历史账套的目录，或点击「迁移账套目录」将当前账套迁移过去。",
                    "未发现已有账套",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (!inspection.ExistingDatabaseValid)
            {
                System.Windows.MessageBox.Show(
                    $"目录「{inspection.NormalizedDataRoot}」中的 data\\fintally.db 未通过 SQLite 完整性或 FinTally 账套结构校验，已拒绝挂载。",
                    "账套校验失败",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
                return;
            }

            System.Windows.MessageBoxResult confirm = System.Windows.MessageBox.Show(
                $"已校验通过目标目录的历史账套：\n{inspection.NormalizedDataRoot}\n\n确认切换并挂载该历史账套吗？（当前目录数据不会被删除，切换后需重启 FinTally 生效）",
                "确认挂载已有账套",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);

            if (confirm != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            DataRootSwitchResult result = await _storageLocationService.SwitchOrMigrateDataRootAsync(
                inspection.NormalizedDataRoot,
                DataRootSwitchMode.AttachExistingLedger);

            await _auditLogRepository.AppendAsync(
                "STORAGE_ATTACH",
                result.TargetDataRoot,
                result.Summary);

            StatusMessage = result.Summary;

            System.Windows.MessageBoxResult restartChoice = System.Windows.MessageBox.Show(
                $"{result.Summary}\n\n是否立即自动重启 FinTally 加载该历史账套？",
                "已绑定历史账套",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (restartChoice == System.Windows.MessageBoxResult.Yes)
            {
                _lifecycleService.RequestRestart();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"挂载已有账套失败：{ex.Message}", "挂载异常", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenDataRootFolder() => OpenFolderInExplorer(DataRootDirectory, "账套数据目录");

    [RelayCommand]
    private void OpenBackupFolder() => OpenFolderInExplorer(_databaseOptions.BackupDirectory, "本地热备份目录");

    [RelayCommand]
    private void OpenMirrorFolder()
    {
        string dir = string.IsNullOrWhiteSpace(MirrorBackupDirectory)
            ? (_databaseOptions.MirrorBackupDirectory ?? string.Empty)
            : MirrorBackupDirectory.Trim();
        OpenFolderInExplorer(dir, "外部镜像备份目录");
    }

    private static void OpenFolderInExplorer(string directoryPath, string label)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            System.Windows.MessageBox.Show($"{label}尚未配置或当前不存在：{directoryPath}", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = directoryPath,
            UseShellExecute = true
        });
    }

    private static bool IsPathSameOrNested(string pathA, string pathB)
    {
        try
        {
            string normA = Path.GetFullPath(pathA).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string normB = Path.GetFullPath(pathB).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return normA.StartsWith(normB, StringComparison.OrdinalIgnoreCase)
                || normB.StartsWith(normA, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [RelayCommand]
    private async Task RestoreSelectedBackupAsync()
    {
        if (IsBusy) return;
        QueryAnyOperationBusyMessage busyQuery = WeakReferenceMessenger.Default.Send(new QueryAnyOperationBusyMessage());
        if (busyQuery.HasReceivedResponse && busyQuery.Response)
        {
            System.Windows.MessageBox.Show("当前仍有其他模块正在执行导入、核算、对账或备份任务，请等待任务完成后再恢复数据库。", "操作受阻", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        if (SelectedBackup is null)
        {
            System.Windows.MessageBox.Show("请先在左侧备份列表中选择一份历史热备份。", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        System.Windows.MessageBoxResult confirm = System.Windows.MessageBox.Show(
            $"确定要从备份「{SelectedBackup.FileName}」恢复本地数据库吗？\n\n系统会在恢复前自动对当前库创建保护性快照，校验目标备份完整性，并重置所有界面缓存状态。",
            "确认恢复数据库",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning);

        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            string restoredFileName = SelectedBackup.FileName;
            await _overviewService.RestoreBackupAsync(SelectedBackup.FilePath);
            StatusMessage = $"数据库已成功恢复至备份：{restoredFileName}（已重置各模块内存缓存）";

            // P1-4：广播全局数据库恢复事件（自身 Receive 已触发刷新，且 RefreshAsync 具备防重入锁）
            WeakReferenceMessenger.Default.Send(new DatabaseRestoredMessage(restoredFileName));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"恢复失败：{ex.Message}", "恢复异常", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

