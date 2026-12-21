using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.App.Views;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Application.Services;
using Serilog;

namespace FinTally.App.ViewModels;

/// <summary>
/// 系统管理模块 ViewModel：承载账套数据量体检与高危运维功能（当前提供受双层确认保护的「清空全部数据」）。
/// </summary>
public sealed partial class SystemManagementViewModel
    : ObservableObject, IRecipient<DatabaseRestoredMessage>
{
    private readonly SystemMaintenanceService _maintenanceService;
    private readonly IStorageLocationService _storageLocationService;
    private readonly DatabaseOptions _databaseOptions;
    private readonly IMaterialPriceTrendWindowManager _trendWindowManager;

    [ObservableProperty] private long _supplierCount;
    [ObservableProperty] private long _supplierAliasCount;
    [ObservableProperty] private long _materialCount;
    [ObservableProperty] private long _priceRuleCount;
    [ObservableProperty] private long _importBatchCount;
    [ObservableProperty] private long _voucherCount;
    [ObservableProperty] private long _purchaseItemCount;
    [ObservableProperty] private long _lockedPurchaseItemCount;
    [ObservableProperty] private long _calculationCount;
    [ObservableProperty] private long _reconciliationSessionCount;
    [ObservableProperty] private long _reconciliationItemCount;
    [ObservableProperty] private long _auditLogCount;
    [ObservableProperty] private long _totalBusinessRecords;
    [ObservableProperty] private string _databaseSizeDisplay = "-";
    [ObservableProperty] private string _dataRootDisplay;
    [ObservableProperty] private string _databasePathDisplay;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastClearResult))]
    private string _lastClearResultBanner = string.Empty;

    [ObservableProperty] private string _statusMessage = "就绪：可在此查看当前账套数据规模并执行系统级数据维护操作";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;

    public bool IsNotBusy => !IsBusy;
    public bool HasLastClearResult => !string.IsNullOrWhiteSpace(LastClearResultBanner);
    public string RequiredConfirmationPhraseDisplay => SystemMaintenanceService.RequiredClearAllConfirmationPhrase;

    public SystemManagementViewModel(
        SystemMaintenanceService maintenanceService,
        IStorageLocationService storageLocationService,
        DatabaseOptions databaseOptions,
        IMaterialPriceTrendWindowManager trendWindowManager)
    {
        _maintenanceService = maintenanceService;
        _storageLocationService = storageLocationService;
        _databaseOptions = databaseOptions;
        _trendWindowManager = trendWindowManager;

        StorageLocationInfo loc = storageLocationService.CurrentLocation;
        _dataRootDisplay = loc.DataRootDirectory;
        _databasePathDisplay = databaseOptions.DatabasePath;

        WeakReferenceMessenger.Default.Register(this);
    }

    public void Receive(DatabaseRestoredMessage message)
    {
        if (!message.IsFullDataCleared)
        {
            LastClearResultBanner = string.Empty;
        }

        TaskSafeRunner.FireAndForget(
            RefreshAsync(),
            message.IsFullDataCleared ? "清空后刷新系统管理统计" : "恢复后刷新系统管理统计",
            err => StatusMessage = err);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await RefreshStatisticsInternalAsync();
            StatusMessage = $"已于 {DateTime.Now:HH:mm:ss} 刷新当前账套数据统计（业务记录合计 {TotalBusinessRecords} 条）。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void GoToBackupSettings()
    {
        WeakReferenceMessenger.Default.Send(new NavigateToModuleMessage("settings"));
    }

    [RelayCommand]
    private async Task ClearAllDataAsync()
    {
        if (IsBusy) return;

        // 前置并发保护：若其他模块存在正在运行的导入、核算、对账或备份任务，阻止清空
        QueryAnyOperationBusyMessage busyQuery = WeakReferenceMessenger.Default.Send(new QueryAnyOperationBusyMessage());
        if (busyQuery.HasReceivedResponse && busyQuery.Response)
        {
            MessageBox.Show(
                "当前仍有其他模块正在执行数据导入、核算、对账或备份任务。\n\n请等待后台任务完成或取消后再执行「清空全部数据」。",
                "无法执行清空",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // 先加载最新统计，确保两次确认弹窗展示实时准确的数据规模
        SystemDataStatistics latestStats;
        IsBusy = true;
        try
        {
            latestStats = await RefreshStatisticsInternalAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "读取账套数据统计失败。");
            MessageBox.Show($"读取当前账套数据统计失败：{ex.Message}", "读取失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        // 第一步确认：风险提示与范围确认（默认焦点落在「否」防误敲回车）
        string lockedNotice = latestStats.LockedPurchaseItemCount > 0
            ? $"\n⚠ 特别注意：当前包含 {latestStats.LockedPurchaseItemCount} 行已核销锁定的财务记录，也将在本次操作中被一并清空！"
            : string.Empty;

        string firstConfirmMessage =
            "您正在执行高危操作【清空全部数据】，请仔细核对以下信息：\n\n"
            + $"• 采购开单：{latestStats.VoucherCount} 张 / 采购明细：{latestStats.PurchaseItemCount} 行（核算结果 {latestStats.CalculationCount} 条）\n"
            + $"• 物料主档：{latestStats.MaterialCount} 种 / 价格规则：{latestStats.PriceRuleCount} 条\n"
            + $"• 供应商：{latestStats.SupplierCount} 家（简称别名 {latestStats.SupplierAliasCount} 条）\n"
            + $"• 对账会话：{latestStats.ReconciliationSessionCount} 次（差异底稿 {latestStats.ReconciliationItemCount} 条）\n"
            + $"• 导入批次：{latestStats.ImportBatchCount} 批 / 历史审计日志：{latestStats.AuditLogCount} 条"
            + lockedNotice
            + "\n\n【说明】\n"
            + "1. 上述全部业务数据将被彻底清空，账套将恢复为空白状态；\n"
            + "2. 系统参数设置（容差、托盘、镜像目录等）与历史热备份文件将予以保留；\n"
            + "3. 系统会在执行清空前自动留存一份安全热备份快照。\n\n"
            + "是否确认继续进入第二步最终声明验证？";

        MessageBoxResult firstConfirm = MessageBox.Show(
            firstConfirmMessage,
            "高危操作确认（第 1 / 2 步）— 清空全部数据",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (firstConfirm != MessageBoxResult.Yes)
        {
            StatusMessage = "已取消清空全部数据操作（未执行任何数据变更）。";
            return;
        }

        // 第二步确认：强交互声明弹窗，必须逐字输入“我要清空系统的全部数据，一切责任由我本人承担”
        var confirmDialog = new ClearAllDataConfirmDialog(latestStats)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };

        if (confirmDialog.ShowDialog() != true)
        {
            StatusMessage = "已在第二步最终确认中取消清空全部数据操作（未执行任何数据变更）。";
            return;
        }

        // 执行清空前再次复查并发忙态（用户在弹窗停留期间可能通过其他途径触发操作）
        QueryAnyOperationBusyMessage recheckBusy = WeakReferenceMessenger.Default.Send(new QueryAnyOperationBusyMessage());
        if (recheckBusy.HasReceivedResponse && recheckBusy.Response)
        {
            MessageBox.Show(
                "检测到当前已有其他后台任务正在运行，已中止清空操作，请稍后重试。",
                "操作已中止",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        IsBusy = true;
        StatusMessage = "正在创建清空前安全热备份并清空系统全部业务数据，请勿关闭程序...";
        try
        {
            ClearAllDataResult result = await _maintenanceService.ClearAllDataAsync(confirmDialog.ConfirmedPhrase);

            // 关闭所有非模态价格走势子窗口，避免残留旧物料上下文
            _trendWindowManager.CloseAll();

            // 更新统计与结果提示
            await RefreshStatisticsInternalAsync();

            string mirrorHint = result.SafetyBackup.MirroredSuccessfully
                ? "（已同步至外部镜像备份目录）"
                : string.Empty;

            LastClearResultBanner =
                $"已于 {result.ClearedAtLocal:yyyy-MM-dd HH:mm:ss} 成功清空系统全部业务数据（原采购单 {result.ClearedStatistics.VoucherCount} 张 / 明细 {result.ClearedStatistics.PurchaseItemCount} 行、物料 {result.ClearedStatistics.MaterialCount} 种 / 规则 {result.ClearedStatistics.PriceRuleCount} 条、供应商 {result.ClearedStatistics.SupplierCount} 家、对账会话 {result.ClearedStatistics.ReconciliationSessionCount} 次）。清空前自动安全热备份：{result.SafetyBackup.FileName}{mirrorHint}。";

            StatusMessage = $"系统全部业务数据已清空完成，已同步重置所有模块缓存（清空前安全快照：{result.SafetyBackup.FileName}）。";

            Log.Warning(
                "用户已通过双层责任声明确认完成清空系统全部业务数据。清空前安全快照：{BackupFile}",
                result.SafetyBackup.FileName);

            // 广播全局状态重置，确保概览看板、采购开单、物料价格、财务核算、供应商对账及设置与备份立即清空缓存并重载
            WeakReferenceMessenger.Default.Send(
                new DatabaseRestoredMessage(result.SafetyBackup.FileName, IsFullDataCleared: true));

            MessageBox.Show(
                $"系统全部业务数据已成功清空，所有界面数据与缓存已同步重置。\n\n• 清空前自动安全快照：{result.SafetyBackup.FileName}{mirrorHint}\n• 系统参数设置与热备份文件均已保留，如需回滚可前往「设置与备份」恢复该快照。",
                "清空全部数据完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "执行清空全部数据失败。");
            StatusMessage = $"清空全部数据失败：{ex.Message}";
            MessageBox.Show(
                $"清空全部数据失败：{ex.Message}",
                "操作异常",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<SystemDataStatistics> RefreshStatisticsInternalAsync()
    {
        SystemDataStatistics stats = await _maintenanceService.GetDataStatisticsAsync();
        SupplierCount = stats.SupplierCount;
        SupplierAliasCount = stats.SupplierAliasCount;
        MaterialCount = stats.MaterialCount;
        PriceRuleCount = stats.PriceRuleCount;
        ImportBatchCount = stats.ImportBatchCount;
        VoucherCount = stats.VoucherCount;
        PurchaseItemCount = stats.PurchaseItemCount;
        LockedPurchaseItemCount = stats.LockedPurchaseItemCount;
        CalculationCount = stats.CalculationCount;
        ReconciliationSessionCount = stats.ReconciliationSessionCount;
        ReconciliationItemCount = stats.ReconciliationItemCount;
        AuditLogCount = stats.AuditLogCount;
        TotalBusinessRecords = stats.TotalBusinessRecords;
        DatabaseSizeDisplay = FormatFileSize(_databaseOptions.DatabasePath);
        return stats;
    }

    private static string FormatFileSize(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return "0 KB";
            }

            long bytes = new FileInfo(filePath).Length;
            if (bytes >= 1024L * 1024L)
            {
                decimal mb = Math.Round(bytes / 1_048_576m, 2, MidpointRounding.AwayFromZero);
                return $"{mb:F2} MB";
            }

            decimal kb = Math.Round(bytes / 1024m, 1, MidpointRounding.AwayFromZero);
            return $"{kb:F1} KB";
        }
        catch
        {
            return "-";
        }
    }
}
