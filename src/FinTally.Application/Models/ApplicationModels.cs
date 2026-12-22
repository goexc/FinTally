using FinTally.Domain.Enums;

namespace FinTally.Application.Models;

public static class AppSettingKeys
{
    public const string AutoBackupBeforeImport = "auto_backup_before_import";
    public const string MaxBackupRetention = "max_backup_retention";
    public const string ToleranceAmountScaled4 = "tolerance_amount_scaled4";
    public const string MinimizeToTrayOnClose = "tray_minimize_on_close";
    public const string MinimizeToTrayOnMinimize = "tray_minimize_on_minimize";
    public const string MirrorBackupDirectory = "mirror_backup_directory";
    public const string ProtectBackupFilesReadOnly = "protect_backup_files_readonly";
    public const string AutoOpenExportedFile = "auto_open_exported_file";
}

public sealed class DatabaseOptions
{
    public string DatabasePath { get; set; } = string.Empty;
    public string BackupDirectory { get; set; } = string.Empty;
    public int MaxBackupRetentionCount { get; set; } = 30;
    public string? MirrorBackupDirectory { get; set; }
    public bool ProtectBackupFilesReadOnly { get; set; } = true;
}

public enum StorageLocationMode
{
    DefaultLocalAppData = 0,
    CustomDirectory = 1,
    PortableDirectory = 2
}

public enum DataRootSwitchMode
{
    MigrateCurrentLedger = 0,
    AttachExistingLedger = 1
}

public sealed record StorageLocationInfo(
    string DataRootDirectory,
    string DatabasePath,
    string BackupDirectory,
    string LogDirectory,
    StorageLocationMode Mode,
    bool IsOnSystemDrive,
    string? RecommendedNonSystemRoot,
    bool RecommendedRootHasExistingDatabase,
    string BootstrapConfigFilePath,
    string? BootstrapNotice = null,
    bool ConfiguredCustomRootUnavailable = false,
    string? UnavailableConfiguredRoot = null)
{
    public string ModeDisplay => Mode switch
    {
        StorageLocationMode.PortableDirectory => "便携模式（portable.mode）",
        StorageLocationMode.CustomDirectory => "自定义数据目录",
        _ => "默认用户目录（LocalAppData）"
    };
}

public sealed record TargetDirectoryInspectionResult(
    bool IsValid,
    string NormalizedDataRoot,
    bool HasExistingDatabase,
    bool ExistingDatabaseValid,
    bool IsOnSystemDrive,
    string Message);

public sealed record DataRootSwitchResult(
    string TargetDataRoot,
    string TargetDatabasePath,
    DataRootSwitchMode SwitchMode,
    int CopiedBackupCount,
    bool RestartRequired,
    string Summary);

public sealed record MirrorSyncResult(
    string MirrorDirectory,
    int CopiedCount,
    int SkippedExistingCount,
    int FailedCount,
    IReadOnlyList<string> Warnings);

public sealed class TrayPersistenceOptions
{
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MinimizeToTrayOnMinimize { get; set; } = false;

    public void LoadFromSettings(IReadOnlyDictionary<string, string> settings)
    {
        MinimizeToTrayOnClose = !settings.TryGetValue(AppSettingKeys.MinimizeToTrayOnClose, out string? onClose)
            || !string.Equals(onClose, "false", StringComparison.OrdinalIgnoreCase);

        // 最小化窗口始终保留任务栏图标，不隐藏至系统托盘（兼容忽略历史库中的旧 true 配置）
        MinimizeToTrayOnMinimize = false;
    }

    public static bool ShouldStartInTray(IEnumerable<string>? args)
    {
        if (args is null) return false;
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "/tray", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "/minimized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed class ExportBehaviorOptions
{
    public bool AutoOpenExportedFile { get; set; } = true;

    public void LoadFromSettings(IReadOnlyDictionary<string, string> settings)
    {
        AutoOpenExportedFile = !settings.TryGetValue(AppSettingKeys.AutoOpenExportedFile, out string? raw)
            || !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record BackupInfo(
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTime CreatedAtLocal,
    string Reason,
    bool IsPinned = false,
    bool IsReadOnly = false,
    bool MirroredSuccessfully = false,
    string? MirrorFilePath = null,
    string? MirrorWarning = null)
{
    public string ProtectionDisplay => (IsPinned, IsReadOnly) switch
    {
        (true, true) => "★ 已锁定 · 只读",
        (true, false) => "★ 已锁定",
        (false, true) => "只读保护",
        _ => "常规"
    };
}

public sealed record DashboardSummary(
    long SupplierCount,
    long MaterialCount,
    long ActivePriceRuleCount,
    long VoucherCount,
    long PurchaseItemCount,
    long CalculatedItemCount,
    long PendingOrExceptionItemCount,
    decimal TotalGrossAmount,
    decimal TotalNetAmount,
    decimal TotalTaxAmount,
    string? LatestBatchNo,
    string? LatestBatchTime,
    BackupInfo? LatestBackup);

public sealed record SupplierWithAliases(
    long SupplierId,
    string? SupplierCode,
    string CanonicalName,
    bool IsActive,
    IReadOnlyList<string> Aliases);

public sealed record PurchaseQueryFilter(
    long? SupplierId = null,
    DateOnly? DocDateFrom = null,
    DateOnly? DocDateTo = null,
    long? ImportBatchId = null,
    CalcStatus? CalcStatus = null,
    ReconcileStatus? ReconcileStatus = null,
    string? Keyword = null,
    int Limit = 500,
    int Offset = 0,
    string? RefYearMonthFrom = null,
    string? RefYearMonthTo = null);

public sealed record PurchaseDetailView(
    long PurchaseItemId,
    long VoucherId,
    string DocNo,
    DateOnly DocDate,
    string? DocType,
    string SupplierName,
    string? InvoiceNo,
    string? WarehouseName,
    string MaterialName,
    string Spec,
    string Unit,
    decimal Quantity,
    decimal? DeliveryWeight,
    string RefDocNo,
    string? RefYearMonth,
    CalcStatus CalcStatus,
    ReconcileStatus ReconcileStatus,
    bool IsLocked,
    decimal? AppliedDrawingWeight,
    decimal? UnitWeightDeviation,
    bool IsOverweightCapped,
    decimal? AppliedUnitPrice,
    string? ComputedUnitPriceExact,
    decimal? AppliedTaxRate,
    decimal? NetAmount,
    decimal? TaxAmount,
    decimal? GrossAmount,
    string? Remark = null,
    PricingMode? ItemPricingMode = null,
    PricingMode? AppliedPricingMode = null)
{
    public string PricingModeDisplay => (AppliedPricingMode ?? ItemPricingMode)?.ToShortDisplayText() ?? "随物料";

    public string CalcStatusDisplay => CalcStatus.ToDisplayText();
}

public sealed record PurchaseTotalsSummary(
    long RowCount,
    decimal TotalQuantity,
    decimal TotalNetAmount,
    decimal TotalTaxAmount,
    decimal TotalGrossAmount);

public sealed record SystemDataStatistics(
    long SupplierCount,
    long SupplierAliasCount,
    long MaterialCount,
    long PriceRuleCount,
    long ImportBatchCount,
    long VoucherCount,
    long PurchaseItemCount,
    long LockedPurchaseItemCount,
    long CalculationCount,
    long ReconciliationSessionCount,
    long ReconciliationItemCount,
    long AuditLogCount)
{
    public long TotalBusinessRecords =>
        SupplierCount
        + SupplierAliasCount
        + MaterialCount
        + PriceRuleCount
        + ImportBatchCount
        + VoucherCount
        + PurchaseItemCount
        + CalculationCount
        + ReconciliationSessionCount
        + ReconciliationItemCount
        + AuditLogCount;
}

public sealed record ClearAllDataResult(
    SystemDataStatistics ClearedStatistics,
    BackupInfo SafetyBackup,
    DateTime ClearedAtLocal);
