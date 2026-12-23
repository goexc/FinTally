using FinTally.Domain.Enums;

namespace FinTally.Application.Models;

public sealed record PurchaseCalculationCandidate(
    long ItemId,
    long VoucherId,
    long SupplierId,
    string SupplierName,
    string DocNo,
    DateOnly DocDate,
    string RefDocNo,
    string MaterialName,
    string Spec,
    decimal Quantity,
    decimal? DeliveryWeight,
    CalcStatus CurrentStatus,
    bool IsLocked,
    PricingMode? ItemPricingMode = null,
    PriceMatchSource? CurrentMatchSource = null);

public sealed record AccountingRunFilter(
    long? SupplierId = null,
    DateOnly? DocDateFrom = null,
    DateOnly? DocDateTo = null,
    long? ImportBatchId = null,
    bool IncludeAlreadyCalculated = false,
    string? RefYearMonthFrom = null,
    string? RefYearMonthTo = null,
    bool OverwriteManualResolutions = false);

public sealed record AccountingRunSummary(
    int TotalEvaluated,
    int CalculatedCount,
    int OverweightCappedCount,
    int MissingMaterialCount,
    int MissingPriceCount,
    int MissingWeightCount,
    int NoValidPriceCount,
    int ConflictPriceCount,
    int SkippedLockedCount,
    int PartialMonthWarningCount,
    long ElapsedMilliseconds,
    int PricingModeMismatchCount = 0);
