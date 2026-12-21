using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;

namespace FinTally.Application.Services;

/// <summary>
/// 物料价格走势编排服务：一次加载单物料全供应商价格规则与历史结算快照，支持内存毫秒级切换口径与时间窗。
/// </summary>
public sealed class MaterialPriceTrendService
{
    private readonly IMaterialRepository _materialRepository;
    private readonly IPurchaseRepository _purchaseRepository;

    public MaterialPriceTrendService(
        IMaterialRepository materialRepository,
        IPurchaseRepository purchaseRepository)
    {
        _materialRepository = materialRepository;
        _purchaseRepository = purchaseRepository;
    }

    public Task<IReadOnlyList<MaterialCatalogItem>> ListMaterialCatalogAsync(CancellationToken ct = default) =>
        _materialRepository.ListMaterialCatalogAsync(ct);

    public async Task<MaterialPriceTrendDataset?> LoadDatasetAsync(long materialId, CancellationToken ct = default)
    {
        MaterialCatalogItem? material = await _materialRepository.GetMaterialCatalogItemAsync(materialId, ct);
        if (material is null)
        {
            return null;
        }

        IReadOnlyList<MaterialPriceRuleView> rules =
            await _materialRepository.QueryPriceRuleViewsByMaterialAsync(materialId, includeVoided: true, ct: ct);

        IReadOnlyList<MaterialSettlementHistoryItem> settlements =
            await _purchaseRepository.QuerySettlementHistoryByMaterialAsync(materialId, ct);

        return new MaterialPriceTrendDataset(material, rules, settlements);
    }

    public MaterialPriceTrendModel BuildTrend(
        MaterialPriceTrendDataset dataset,
        MaterialPriceTrendBuildOptions? options = null)
    {
        var ruleInputs = new List<MaterialPriceTrendRuleInput>(dataset.Rules.Count);
        foreach (MaterialPriceRuleView r in dataset.Rules)
        {
            ruleInputs.Add(new MaterialPriceTrendRuleInput(
                RuleId: r.RuleId,
                SupplierId: r.SupplierId,
                SupplierName: r.SupplierName,
                PricingMode: r.PricingMode,
                DrawingWeight: r.DrawingWeight,
                UnitPrice: r.UnitPrice,
                TaxRate: r.TaxRate,
                EffectiveFrom: r.EffectiveFrom,
                EffectiveTo: r.EffectiveTo,
                IsVoided: r.IsVoided,
                PriceRemark: r.PriceRemark,
                RawSpecText: r.RawSpecText));
        }

        var settlementInputs = new List<MaterialPriceTrendSettlementInput>(dataset.Settlements.Count);
        foreach (MaterialSettlementHistoryItem s in dataset.Settlements)
        {
            settlementInputs.Add(new MaterialPriceTrendSettlementInput(
                PurchaseItemId: s.PurchaseItemId,
                SupplierId: s.SupplierId,
                SupplierName: s.SupplierName,
                DocNo: s.DocNo,
                DocDate: s.DocDate,
                RefDocNo: s.RefDocNo,
                RefYearMonth: s.RefYearMonth,
                PriceRuleId: s.PriceRuleId,
                PriceMatchSource: s.PriceMatchSource,
                AppliedPricingMode: s.AppliedPricingMode,
                Quantity: s.Quantity,
                DeliveryWeight: s.DeliveryWeight,
                AppliedDrawingWeight: s.AppliedDrawingWeight,
                BillableUnitWeight: s.BillableUnitWeight,
                UnitWeightDeviation: s.UnitWeightDeviation,
                IsOverweightCapped: s.IsOverweightCapped,
                AppliedUnitPrice: s.AppliedUnitPrice,
                ComputedUnitPrice: s.ComputedUnitPrice,
                AppliedTaxRate: s.AppliedTaxRate,
                GrossAmount: s.GrossAmount,
                IsLocked: s.IsLocked));
        }

        return MaterialPriceTrendBuilder.Build(ruleInputs, settlementInputs, options);
    }
}
