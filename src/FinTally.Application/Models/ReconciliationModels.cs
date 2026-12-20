using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;

namespace FinTally.Application.Models;

public sealed record SupplierFileInspection(
    string FilePath,
    string FileName,
    int VoucherCount,
    int TotalItemCount,
    string? DetectedSupplierRawName,
    long? MatchedSupplierId,
    string? MatchedSupplierCanonicalName,
    DateOnly? MinDocDate,
    DateOnly? MaxDocDate,
    IReadOnlyList<string> Warnings);

public sealed record ReconciliationRunRequest(
    long SupplierId,
    DateOnly DateFrom,
    DateOnly DateTo,
    string SupplierFilePath,
    decimal ToleranceAmount = 0m,
    bool FilterByRefYearMonth = false);

public sealed record ReconciliationRunOutcome(
    ReconciliationSession Session,
    string SupplierName,
    ReconciliationResult Result,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, string> VoucherInvoiceMap);

public sealed record ReconciliationSessionSummaryView(
    long SessionId,
    string SessionNo,
    long SupplierId,
    string SupplierName,
    DateOnly DateFrom,
    DateOnly DateTo,
    string SupplierFileName,
    decimal ToleranceAmount,
    int InternalCount,
    int SupplierCount,
    int MatchedCount,
    int ToleranceMatchedCount,
    int DiscrepancyCount,
    decimal InternalGrossTotal,
    decimal SupplierGrossTotal,
    decimal DiffGrossTotal,
    ReconciliationSessionStatus Status,
    string CreatedAt)
{
    public string StatusDisplay => Status.ToDisplayText();
}

public sealed record ReconciliationItemHistoryView(
    long ItemId,
    long SessionId,
    ReconcileMatchType MatchType,
    ReconcileMatchStatus MatchStatus,
    long? PurchaseItemId,
    int? SupplierRowNo,
    string DocNo,
    string RefDocNo,
    string MaterialName,
    string Spec,
    decimal? InternalQty,
    decimal? SupplierQty,
    decimal? InternalWeight,
    decimal? SupplierWeight,
    decimal? InternalGross,
    decimal? SupplierGross,
    decimal? DiffGross,
    string DiffSummary,
    string? ResolutionNote)
{
    public string MatchStatusDisplay => MatchStatus.ToDisplayText();
}
