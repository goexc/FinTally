using FinTally.Domain.Enums;

namespace FinTally.Application.Models;

public static class AppSettingKeys
{
    public const string AutoBackupBeforeImport = "auto_backup_before_import";
    public const string MaxBackupRetention = "max_backup_retention";
    public const string ToleranceAmountScaled4 = "tolerance_amount_scaled4";
    public const string MinimizeToTrayOnClose = "tray_minimize_on_close";
    public const string MinimizeToTrayOnMinimize = "tray_minimize_on_minimize";
}

public sealed class DatabaseOptions
{
    public string DatabasePath { get; set; } = string.Empty;
    public string BackupDirectory { get; set; } = string.Empty;
    public int MaxBackupRetentionCount { get; set; } = 30;
}

public sealed class TrayPersistenceOptions
{
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MinimizeToTrayOnMinimize { get; set; } = false;

    public void LoadFromSettings(IReadOnlyDictionary<string, string> settings)
    {
        MinimizeToTrayOnClose = !settings.TryGetValue(AppSettingKeys.MinimizeToTrayOnClose, out string? onClose)
            || !string.Equals(onClose, "false", StringComparison.OrdinalIgnoreCase);

        MinimizeToTrayOnMinimize = settings.TryGetValue(AppSettingKeys.MinimizeToTrayOnMinimize, out string? onMinimize)
            && string.Equals(onMinimize, "true", StringComparison.OrdinalIgnoreCase);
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

public sealed record BackupInfo(
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTime CreatedAtLocal,
    string Reason);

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
    public string PricingModeDisplay => (AppliedPricingMode ?? ItemPricingMode) switch
    {
        PricingMode.WeightCappedKg => "按公斤",
        PricingMode.FixedUnitPrice => "按数量",
        _ => "随物料"
    };
}

public sealed record PurchaseTotalsSummary(
    long RowCount,
    decimal TotalQuantity,
    decimal TotalNetAmount,
    decimal TotalTaxAmount,
    decimal TotalGrossAmount);
