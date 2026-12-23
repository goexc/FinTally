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

public sealed partial class DashboardViewModel : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private readonly SystemOverviewService _overviewService;
    private readonly IStorageLocationService _storageLocationService;

    [ObservableProperty] private long _supplierCount;
    [ObservableProperty] private long _materialCount;
    [ObservableProperty] private long _activePriceRuleCount;
    [ObservableProperty] private long _voucherCount;
    [ObservableProperty] private long _purchaseItemCount;
    [ObservableProperty] private long _calculatedItemCount;
    [ObservableProperty] private long _pendingOrExceptionItemCount;
    [ObservableProperty] private string _totalGrossAmountDisplay = "0.00";
    [ObservableProperty] private string _totalNetAmountDisplay = "0.00";
    [ObservableProperty] private string _totalTaxAmountDisplay = "0.00";
    [ObservableProperty] private string _latestBatchDisplay = "暂无导入记录";
    [ObservableProperty] private string _latestBackupDisplay = "尚未创建备份";
    [ObservableProperty] private string _dataRootDisplay = string.Empty;
    [ObservableProperty] private bool _showSystemDriveWarning;
    [ObservableProperty] private string _systemDriveWarningText = string.Empty;
    [ObservableProperty] private string _statusMessage = "数据库引擎就绪（SQLite WAL / 定点 2 位精度模式）";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool ShowQuickBackupButton => AppEditionPolicy.ShowDashboardQuickBackup;
    public bool ShowStorageSettingsNavigation => AppEditionPolicy.IsModuleEnabled("settings");

    public DashboardViewModel(
        SystemOverviewService overviewService,
        IStorageLocationService storageLocationService)
    {
        _overviewService = overviewService;
        _storageLocationService = storageLocationService;

        StorageLocationInfo loc = storageLocationService.CurrentLocation;
        string driveTag = loc.IsOnSystemDrive ? "系统盘" : "非系统盘 · 独立存放";
        _dataRootDisplay = $"{loc.DataRootDirectory}（{driveTag} · {loc.ModeDisplay}）";
        _showSystemDriveWarning = AppEditionPolicy.IsModuleEnabled("settings")
            && loc.IsOnSystemDrive
            && loc.Mode != StorageLocationMode.PortableDirectory;
        _systemDriveWarningText = !_showSystemDriveWarning
            ? string.Empty
            : !string.IsNullOrWhiteSpace(loc.RecommendedNonSystemRoot)
                ? $"当前账套存放于系统盘，重装系统可能导致数据丢失。建议前往「设置与备份」一键迁移至 {loc.RecommendedNonSystemRoot} 并配置外部镜像备份。"
                : "当前账套存放于系统盘，建议前往「设置与备份」配置移动硬盘/网盘同步镜像备份目录以防重装系统丢数据。";

        WeakReferenceMessenger.Default.Register(this);
    }

    [RelayCommand]
    private void GoToStorageSettings()
    {
        if (!AppEditionPolicy.IsModuleEnabled("settings"))
        {
            return;
        }

        WeakReferenceMessenger.Default.Send(new NavigateToModuleMessage("settings"));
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
            TotalGrossAmountDisplay = FinanceMath.FormatAmount2(summary.TotalGrossAmount);
            TotalNetAmountDisplay = FinanceMath.FormatAmount2(summary.TotalNetAmount);
            TotalTaxAmountDisplay = FinanceMath.FormatAmount2(summary.TotalTaxAmount);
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
        if (!AppEditionPolicy.ShowDashboardQuickBackup || IsBusy) return;
        IsBusy = true;
        try
        {
            BackupInfo info = await _overviewService.CreateManualBackupAsync("DashboardQuickBackup");
            LatestBackupDisplay = $"{info.FileName}（{info.CreatedAtLocal:yyyy-MM-dd HH:mm:ss}）";
            StatusMessage = info.MirroredSuccessfully
                ? $"在线热备份成功：{info.FileName}（已校验并同步至镜像备份目录）"
                : !string.IsNullOrWhiteSpace(info.MirrorWarning)
                    ? $"本地热备份成功：{info.FileName}（镜像同步提醒：{info.MirrorWarning}）"
                    : $"在线热备份成功：{info.FileName}（已通过 SQLite 完整性校验）";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

