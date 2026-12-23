using System.Globalization;
using FinTally.Domain.Enums;

namespace FinTally.Infrastructure.Persistence;

internal static class SqliteEnumMapper
{
    public static string ToDb(BatchType value) => value switch
    {
        BatchType.Purchase => "PURCHASE",
        BatchType.Material => "MATERIAL",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static BatchType ToBatchType(string value) => value switch
    {
        "PURCHASE" => BatchType.Purchase,
        "MATERIAL" => BatchType.Material,
        _ => throw new InvalidOperationException($"未知的 BatchType：{value}")
    };

    public static string ToDb(BatchStatus value) => value switch
    {
        BatchStatus.Active => "ACTIVE",
        BatchStatus.Reverted => "REVERTED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static BatchStatus ToBatchStatus(string value) => value switch
    {
        "ACTIVE" => BatchStatus.Active,
        "REVERTED" => BatchStatus.Reverted,
        _ => throw new InvalidOperationException($"未知的 BatchStatus：{value}")
    };

    public static string ToDb(PricingMode value) => value switch
    {
        PricingMode.WeightCappedKg => "WEIGHT_CAPPED_KG",
        PricingMode.FixedUnitPrice => "FIXED_UNIT_PRICE",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static PricingMode ToPricingMode(string value) => value switch
    {
        "WEIGHT_CAPPED_KG" => PricingMode.WeightCappedKg,
        "FIXED_UNIT_PRICE" => PricingMode.FixedUnitPrice,
        _ => throw new InvalidOperationException($"未知的 PricingMode：{value}")
    };

    public static string ToDb(CalcStatus value) => value switch
    {
        CalcStatus.Pending => "PENDING",
        CalcStatus.Calculated => "CALCULATED",
        CalcStatus.MissingMaterial => "MISSING_MATERIAL",
        CalcStatus.MissingPrice => "MISSING_PRICE",
        CalcStatus.MissingWeight => "MISSING_WEIGHT",
        CalcStatus.NoValidPrice => "NO_VALID_PRICE",
        CalcStatus.ConflictPrice => "CONFLICT_PRICE",
        CalcStatus.PricingModeMismatch => "PRICING_MODE_MISMATCH",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static CalcStatus ToCalcStatus(string value) => value switch
    {
        "PENDING" => CalcStatus.Pending,
        "CALCULATED" => CalcStatus.Calculated,
        "MISSING_MATERIAL" => CalcStatus.MissingMaterial,
        "MISSING_PRICE" => CalcStatus.MissingPrice,
        "MISSING_WEIGHT" => CalcStatus.MissingWeight,
        "NO_VALID_PRICE" => CalcStatus.NoValidPrice,
        "CONFLICT_PRICE" => CalcStatus.ConflictPrice,
        "PRICING_MODE_MISMATCH" => CalcStatus.PricingModeMismatch,
        _ => throw new InvalidOperationException($"未知的 CalcStatus：{value}")
    };

    public static string ToDb(PriceMatchSource value) => value switch
    {
        PriceMatchSource.RefDocMonth => "REF_DOC_MONTH",
        PriceMatchSource.DocDate => "DOC_DATE",
        PriceMatchSource.Manual => "MANUAL",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static PriceMatchSource ToPriceMatchSource(string value) => value switch
    {
        "REF_DOC_MONTH" => PriceMatchSource.RefDocMonth,
        "DOC_DATE" => PriceMatchSource.DocDate,
        "MANUAL" => PriceMatchSource.Manual,
        _ => throw new InvalidOperationException($"未知的 PriceMatchSource：{value}")
    };

    public static string ToDb(ReconcileStatus value) => value switch
    {
        ReconcileStatus.Unreconciled => "UNRECONCILED",
        ReconcileStatus.Matched => "MATCHED",
        ReconcileStatus.MatchedTolerance => "MATCHED_TOLERANCE",
        ReconcileStatus.Discrepancy => "DISCREPANCY",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static ReconcileStatus ToReconcileStatus(string value) => value switch
    {
        "UNRECONCILED" => ReconcileStatus.Unreconciled,
        "MATCHED" => ReconcileStatus.Matched,
        "MATCHED_TOLERANCE" => ReconcileStatus.MatchedTolerance,
        "DISCREPANCY" => ReconcileStatus.Discrepancy,
        _ => throw new InvalidOperationException($"未知的 ReconcileStatus：{value}")
    };

    public static string ToDb(ReconcileMatchType value) => value switch
    {
        ReconcileMatchType.ExactKey => "EXACT_KEY",
        ReconcileMatchType.FallbackKey => "FALLBACK_KEY",
        ReconcileMatchType.Unmatched => "UNMATCHED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static ReconcileMatchType ToReconcileMatchType(string value) => value switch
    {
        "EXACT_KEY" => ReconcileMatchType.ExactKey,
        "FALLBACK_KEY" => ReconcileMatchType.FallbackKey,
        "UNMATCHED" => ReconcileMatchType.Unmatched,
        _ => throw new InvalidOperationException($"未知的 ReconcileMatchType：{value}")
    };

    public static string ToDb(ReconcileMatchStatus value) => value switch
    {
        ReconcileMatchStatus.Matched => "MATCHED",
        ReconcileMatchStatus.MatchedTolerance => "MATCHED_TOLERANCE",
        ReconcileMatchStatus.QtyDiff => "QTY_DIFF",
        ReconcileMatchStatus.WeightDiff => "WEIGHT_DIFF",
        ReconcileMatchStatus.DeviationDiff => "DEVIATION_DIFF",
        ReconcileMatchStatus.PriceOrAmountDiff => "PRICE_OR_AMOUNT_DIFF",
        ReconcileMatchStatus.SupplierOnly => "SUPPLIER_ONLY",
        ReconcileMatchStatus.InternalOnly => "INTERNAL_ONLY",
        ReconcileMatchStatus.DuplicateInFile => "DUPLICATE_IN_FILE",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static ReconcileMatchStatus ToReconcileMatchStatus(string value) => value switch
    {
        "MATCHED" => ReconcileMatchStatus.Matched,
        "MATCHED_TOLERANCE" => ReconcileMatchStatus.MatchedTolerance,
        "QTY_DIFF" => ReconcileMatchStatus.QtyDiff,
        "WEIGHT_DIFF" => ReconcileMatchStatus.WeightDiff,
        "DEVIATION_DIFF" => ReconcileMatchStatus.DeviationDiff,
        "PRICE_OR_AMOUNT_DIFF" => ReconcileMatchStatus.PriceOrAmountDiff,
        "SUPPLIER_ONLY" => ReconcileMatchStatus.SupplierOnly,
        "INTERNAL_ONLY" => ReconcileMatchStatus.InternalOnly,
        "DUPLICATE_IN_FILE" => ReconcileMatchStatus.DuplicateInFile,
        _ => throw new InvalidOperationException($"未知的 ReconcileMatchStatus：{value}")
    };

    public static string ToDb(ReconciliationSessionStatus value) => value switch
    {
        ReconciliationSessionStatus.Draft => "DRAFT",
        ReconciliationSessionStatus.Confirmed => "CONFIRMED",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static ReconciliationSessionStatus ToReconciliationSessionStatus(string value) => value switch
    {
        "DRAFT" => ReconciliationSessionStatus.Draft,
        "CONFIRMED" => ReconciliationSessionStatus.Confirmed,
        _ => throw new InvalidOperationException($"未知的 ReconciliationSessionStatus：{value}")
    };

    public static string ToDbDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateOnly FromDbDate(string dateText) =>
        DateOnly.ParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string NowIso() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
