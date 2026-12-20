using System.Collections.ObjectModel;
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

namespace FinTally.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private readonly SystemOverviewService _overviewService;

    [ObservableProperty] private long _supplierCount;
    [ObservableProperty] private long _materialCount;
    [ObservableProperty] private long _activePriceRuleCount;
    [ObservableProperty] private long _voucherCount;
    [ObservableProperty] private long _purchaseItemCount;
    [ObservableProperty] private long _calculatedItemCount;
    [ObservableProperty] private long _pendingOrExceptionItemCount;
    [ObservableProperty] private string _totalGrossAmountDisplay = "0.0000";
    [ObservableProperty] private string _totalNetAmountDisplay = "0.0000";
    [ObservableProperty] private string _totalTaxAmountDisplay = "0.0000";
    [ObservableProperty] private string _latestBatchDisplay = "暂无导入记录";
    [ObservableProperty] private string _latestBackupDisplay = "尚未创建备份";
    [ObservableProperty] private string _statusMessage = "数据库引擎就绪（SQLite WAL / 定点 4 位精度模式）";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    public DashboardViewModel(SystemOverviewService overviewService)
    {
        _overviewService = overviewService;
        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        TaskSafeRunner.FireAndForget(RefreshAsync(), "恢复后刷新看板", msg => StatusMessage = msg);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            DashboardSummary summary = await _overviewService.GetSummaryAsync();
            SupplierCount = summary.SupplierCount;
            MaterialCount = summary.MaterialCount;
            ActivePriceRuleCount = summary.ActivePriceRuleCount;
            VoucherCount = summary.VoucherCount;
            PurchaseItemCount = summary.PurchaseItemCount;
            CalculatedItemCount = summary.CalculatedItemCount;
            PendingOrExceptionItemCount = summary.PendingOrExceptionItemCount;
            TotalGrossAmountDisplay = FinanceMath.FormatAmount4(summary.TotalGrossAmount);
            TotalNetAmountDisplay = FinanceMath.FormatAmount4(summary.TotalNetAmount);
            TotalTaxAmountDisplay = FinanceMath.FormatAmount4(summary.TotalTaxAmount);
            LatestBatchDisplay = string.IsNullOrEmpty(summary.LatestBatchNo)
                ? "暂无导入记录"
                : $"{summary.LatestBatchNo}（{summary.LatestBatchTime}）";
            LatestBackupDisplay = summary.LatestBackup is null
                ? "尚未创建备份"
                : $"{summary.LatestBackup.FileName}（{summary.LatestBackup.CreatedAtLocal:yyyy-MM-dd HH:mm:ss}）";
            StatusMessage = $"已于 {DateTime.Now:HH:mm:ss} 刷新本地账套统计";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateBackupNowAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            BackupInfo info = await _overviewService.CreateManualBackupAsync("DashboardQuickBackup");
            LatestBackupDisplay = $"{info.FileName}（{info.CreatedAtLocal:yyyy-MM-dd HH:mm:ss}）";
            StatusMessage = $"在线热备份成功：{info.FileName}（已通过 SQLite 完整性校验）";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class SettingsBackupViewModel : ObservableObject, IRecipient<TraySettingsChangedMessage>
{
    private readonly SystemOverviewService _overviewService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly DatabaseOptions _databaseOptions;
    private readonly TrayPersistenceOptions _trayOptions;
    private readonly IWindowsAutoStartService _autoStartService;

    [ObservableProperty] private string _databasePath;
    [ObservableProperty] private string _backupDirectory;
    [ObservableProperty] private bool _autoBackupBeforeImport = true;
    [ObservableProperty] private string _maxRetentionCountText;
    [ObservableProperty] private string _defaultToleranceText = "0.0000";
    [ObservableProperty] private bool _minimizeToTrayOnClose = true;
    [ObservableProperty] private bool _minimizeToTrayOnMinimize;
    [ObservableProperty] private bool _autoStartWithWindows;
    [ObservableProperty] private BackupInfo? _selectedBackup;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool IsAutoStartSupported => _autoStartService.IsSupported;

    public ObservableCollection<BackupInfo> Backups { get; } = [];
    public ObservableCollection<Domain.Entities.AuditLog> AuditLogs { get; } = [];

    public SettingsBackupViewModel(
        SystemOverviewService overviewService,
        IAuditLogRepository auditLogRepository,
        ISettingsRepository settingsRepository,
        DatabaseOptions databaseOptions,
        TrayPersistenceOptions trayOptions,
        IWindowsAutoStartService autoStartService)
    {
        _overviewService = overviewService;
        _auditLogRepository = auditLogRepository;
        _settingsRepository = settingsRepository;
        _databaseOptions = databaseOptions;
        _trayOptions = trayOptions;
        _autoStartService = autoStartService;
        _databasePath = databaseOptions.DatabasePath;
        _backupDirectory = databaseOptions.BackupDirectory;
        _maxRetentionCountText = databaseOptions.MaxBackupRetentionCount.ToString();
        _minimizeToTrayOnClose = trayOptions.MinimizeToTrayOnClose;
        _minimizeToTrayOnMinimize = trayOptions.MinimizeToTrayOnMinimize;
        _autoStartWithWindows = autoStartService.IsSupported && autoStartService.IsEnabled();

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(TraySettingsChangedMessage message)
    {
        AutoStartWithWindows = _autoStartService.IsSupported && _autoStartService.IsEnabled();
    }

    [RelayCommand]
    public async Task RefreshAsync()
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
            DefaultToleranceText = FinanceMath.FormatAmount4(FinanceMath.FromScaled4(tolScaled));
        }

        _trayOptions.LoadFromSettings(settings);
        MinimizeToTrayOnClose = _trayOptions.MinimizeToTrayOnClose;
        MinimizeToTrayOnMinimize = _trayOptions.MinimizeToTrayOnMinimize;
        AutoStartWithWindows = _autoStartService.IsSupported && _autoStartService.IsEnabled();

        Backups.Clear();
        foreach (BackupInfo backup in _overviewService.ListBackups())
        {
            Backups.Add(backup);
        }

        AuditLogs.Clear();
        foreach (Domain.Entities.AuditLog log in await _auditLogRepository.GetRecentAsync(80))
        {
            AuditLogs.Add(log);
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

        if (!decimal.TryParse(DefaultToleranceText.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal tol) || tol < 0m || tol > 10m)
        {
            System.Windows.MessageBox.Show("默认对账容差需为 0 ~ 10 元之间的非负数值。", "参数校验", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        try
        {
            await _settingsRepository.SetAsync(AppSettingKeys.AutoBackupBeforeImport, AutoBackupBeforeImport ? "true" : "false");
            await _settingsRepository.SetAsync(AppSettingKeys.MaxBackupRetention, retention.ToString());
            await _settingsRepository.SetAsync(AppSettingKeys.ToleranceAmountScaled4, FinanceMath.ToScaled4(tol).ToString());
            await _settingsRepository.SetAsync(AppSettingKeys.MinimizeToTrayOnClose, MinimizeToTrayOnClose ? "true" : "false");
            await _settingsRepository.SetAsync(AppSettingKeys.MinimizeToTrayOnMinimize, MinimizeToTrayOnMinimize ? "true" : "false");

            _databaseOptions.MaxBackupRetentionCount = retention;
            _trayOptions.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
            _trayOptions.MinimizeToTrayOnMinimize = MinimizeToTrayOnMinimize;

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
                $"更新系统参数：导入前自动备份={AutoBackupBeforeImport}，热备份留存={retention}份，默认对账容差=±{FinanceMath.FormatAmount4(tol)}元，关闭驻留托盘={MinimizeToTrayOnClose}，最小化隐藏托盘={MinimizeToTrayOnMinimize}，开机自启动={autoStartSummary}");

            StatusMessage = "系统参数与任务栏托盘持久化配置已保存生效。";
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
            StatusMessage = $"热备份创建成功：{info.FileName}";
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenBackupFolder()
    {
        if (Directory.Exists(_databaseOptions.BackupDirectory))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _databaseOptions.BackupDirectory,
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private async Task RestoreSelectedBackupAsync()
    {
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

            // P1-4：广播全局数据库恢复事件，强制清空并重置全部单例 ViewModel 残留状态！
            WeakReferenceMessenger.Default.Send(new DatabaseRestoredMessage(restoredFileName));
            await RefreshAsync();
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

public sealed record NavItem(string Key, string Title, string Subtitle, object ViewModel);

public sealed partial class MainWindowViewModel : ObservableObject, IRecipient<NavigateToAccountingBatchMessage>
{
    private readonly DashboardViewModel _dashboardVm;
    private readonly PurchaseManagementViewModel _purchaseVm;
    private readonly MaterialManagementViewModel _materialVm;
    private readonly AccountingCenterViewModel _accountingVm;
    private readonly ReconciliationWorkbenchViewModel _reconcileVm;
    private readonly SettingsBackupViewModel _settingsVm;

    public ObservableCollection<NavItem> NavigationItems { get; } = [];

    [ObservableProperty] private NavItem? _selectedNavItem;
    [ObservableProperty] private object? _currentViewModel;
    [ObservableProperty] private string _appVersionText = "FinTally v1.1.0 · 高精度本地财务系统";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasGlobalError))] private string _globalErrorBanner = string.Empty;

    public bool HasGlobalError => !string.IsNullOrWhiteSpace(GlobalErrorBanner);

    public bool IsAnyOperationBusy =>
        _dashboardVm.IsBusy
        || _purchaseVm.IsBusy
        || _materialVm.IsBusy
        || _accountingVm.IsBusy
        || _reconcileVm.IsBusy
        || _settingsVm.IsBusy;

    public void NavigateToModule(string moduleKey)
    {
        NavItem? target = NavigationItems.FirstOrDefault(
            n => string.Equals(n.Key, moduleKey, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
        {
            SelectedNavItem = target;
        }
    }

    [RelayCommand]
    private void DismissGlobalError() => GlobalErrorBanner = string.Empty;

    public MainWindowViewModel(
        DashboardViewModel dashboardVm,
        PurchaseManagementViewModel purchaseVm,
        MaterialManagementViewModel materialVm,
        AccountingCenterViewModel accountingVm,
        ReconciliationWorkbenchViewModel reconcileVm,
        SettingsBackupViewModel settingsVm)
    {
        _dashboardVm = dashboardVm;
        _purchaseVm = purchaseVm;
        _materialVm = materialVm;
        _accountingVm = accountingVm;
        _reconcileVm = reconcileVm;
        _settingsVm = settingsVm;

        NavigationItems.Add(new NavItem("dashboard", "概览看板", "账套统计与备份状态", _dashboardVm));
        NavigationItems.Add(new NavItem("purchase", "采购开单", "导入防重与格式A导出", _purchaseVm));
        NavigationItems.Add(new NavItem("material", "物料与价格", "区间定价与供应商别名", _materialVm));
        NavigationItems.Add(new NavItem("accounting", "财务核算", "公斤封顶与4位价税反算", _accountingVm));
        NavigationItems.Add(new NavItem("reconcile", "供应商对账", "格式A双视图差异核销", _reconcileVm));
        NavigationItems.Add(new NavItem("settings", "设置与备份", "参数配置、热备份与日志", _settingsVm));

        SelectedNavItem = NavigationItems[0];
        CurrentViewModel = NavigationItems[0].ViewModel;

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(NavigateToAccountingBatchMessage message)
    {
        NavItem? accNav = NavigationItems.FirstOrDefault(n => n.Key == "accounting");
        if (accNav is not null)
        {
            SelectedNavItem = accNav;
            TaskSafeRunner.FireAndForget(
                _accountingVm.LoadAndSelectBatchAsync(message.BatchId),
                "跳转财务核算中心",
                err => GlobalErrorBanner = err);
        }
    }

    partial void OnSelectedNavItemChanged(NavItem? value)
    {
        if (value is null) return;
        GlobalErrorBanner = string.Empty;
        CurrentViewModel = value.ViewModel;

        // P1-10：全部通过 TaskSafeRunner 安全捕获异常并写入日志，彻底消除裸 fire-and-forget 吞异常
        if (ReferenceEquals(value.ViewModel, _dashboardVm))
        {
            TaskSafeRunner.FireAndForget(_dashboardVm.RefreshAsync(), "加载概览看板", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _purchaseVm))
        {
            TaskSafeRunner.FireAndForget(_purchaseVm.LoadAllAsync(), "加载采购开单", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _materialVm))
        {
            TaskSafeRunner.FireAndForget(_materialVm.LoadAllAsync(), "加载物料价格库", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _accountingVm))
        {
            TaskSafeRunner.FireAndForget(_accountingVm.LoadAllAsync(), "加载财务核算中心", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _reconcileVm))
        {
            TaskSafeRunner.FireAndForget(_reconcileVm.LoadAllAsync(), "加载对账工作台", err => GlobalErrorBanner = err);
        }
        else if (ReferenceEquals(value.ViewModel, _settingsVm))
        {
            TaskSafeRunner.FireAndForget(_settingsVm.RefreshAsync(), "加载系统设置与备份", err => GlobalErrorBanner = err);
        }
    }

    public async Task InitializeAsync()
    {
        await _dashboardVm.RefreshAsync();
    }
}
