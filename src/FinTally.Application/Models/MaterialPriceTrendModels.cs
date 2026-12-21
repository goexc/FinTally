using FinTally.Domain.Enums;

namespace FinTally.Application.Models;

public sealed record MaterialCatalogItem(
    long MaterialId,
    string SpecCode,
    string MaterialName,
    string Unit,
    int ActiveRuleCount,
    int SupplierCount)
{
    public string DisplayText => string.IsNullOrWhiteSpace(MaterialName)
        ? $"{SpecCode}（{SupplierCount}家 / {ActiveRuleCount}条）"
        : $"{SpecCode} · {MaterialName}（{SupplierCount}家 / {ActiveRuleCount}条）";
}

public sealed record MaterialSettlementHistoryItem(
    long PurchaseItemId,
    long SupplierId,
    string SupplierName,
    string DocNo,
    DateOnly DocDate,
    string RefDocNo,
    string? RefYearMonth,
    long PriceRuleId,
    PriceMatchSource PriceMatchSource,
    PricingMode AppliedPricingMode,
    decimal Quantity,
    decimal? DeliveryWeight,
    decimal AppliedDrawingWeight,
    decimal BillableUnitWeight,
    decimal? UnitWeightDeviation,
    bool IsOverweightCapped,
    decimal AppliedUnitPrice,
    decimal ComputedUnitPrice,
    string ComputedUnitPriceExact,
    decimal AppliedTaxRate,
    decimal GrossAmount,
    bool IsLocked)
{
    public string PricingModeDisplay => AppliedPricingMode.ToShortDisplayText();
    public string MatchSourceDisplay => PriceMatchSource.ToDisplayText();
}

public sealed record MaterialPriceTrendDataset(
    MaterialCatalogItem Material,
    IReadOnlyList<MaterialPriceRuleView> Rules,
    IReadOnlyList<MaterialSettlementHistoryItem> Settlements);
