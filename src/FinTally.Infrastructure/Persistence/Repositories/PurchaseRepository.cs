using System.Globalization;
using System.Text;
using Dapper;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using Microsoft.Data.Sqlite;

namespace FinTally.Infrastructure.Persistence.Repositories;

public sealed partial class PurchaseRepository : IPurchaseRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public PurchaseRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    private sealed class ReconcileSourceRow
    {
        public long PurchaseItemId { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string BusinessKey { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public long? DrawingWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public string? ComputedUnitPriceExact { get; set; }
        public long? AppliedTaxRateScaled6 { get; set; }
        public long? NetAmountScaled4 { get; set; }
        public long? TaxAmountScaled4 { get; set; }
        public long? GrossAmountScaled4 { get; set; }
    }

    private sealed class CalcCandidateRow
    {
        public long ItemId { get; set; }
        public long VoucherId { get; set; }
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string? ItemPricingMode { get; set; }
        public string CalcStatus { get; set; } = "PENDING";
        public int IsLocked { get; set; }
        public string? CurrentMatchSource { get; set; }
    }

    private sealed class ExistingSnapshotRow
    {
        public long ItemId { get; set; }
        public string BusinessKey { get; set; } = string.Empty;
        public string ContentFingerprint { get; set; } = string.Empty;
        public int IsLocked { get; set; }
        public string BatchNo { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string? DocDate { get; set; }
        public string? SupplierName { get; set; }
    }

    private sealed class DetailQueryRow
    {
        public long PurchaseItemId { get; set; }
        public long VoucherId { get; set; }
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string? DocType { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string? InvoiceNo { get; set; }
        public string? WarehouseName { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public string Spec { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public string? ItemPricingMode { get; set; }
        public string? Remark { get; set; }
        public string RefDocNo { get; set; } = string.Empty;
        public string? RefYearMonth { get; set; }
        public string CalcStatus { get; set; } = "PENDING";
        public string ReconcileStatus { get; set; } = "UNRECONCILED";
        public int IsLocked { get; set; }
        public string? AppliedPricingMode { get; set; }
        public long? AppliedDrawingWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public int IsOverweightCapped { get; set; }
        public long? AppliedUnitPriceScaled6 { get; set; }
        public string? ComputedUnitPriceExact { get; set; }
        public long? AppliedTaxRateScaled6 { get; set; }
        public long? NetAmountScaled4 { get; set; }
        public long? TaxAmountScaled4 { get; set; }
        public long? GrossAmountScaled4 { get; set; }

        public PurchaseDetailView ToDto() => new(
            PurchaseItemId,
            VoucherId,
            DocNo,
            SqliteEnumMapper.FromDbDate(DocDate),
            DocType,
            SupplierName,
            InvoiceNo,
            WarehouseName,
            MaterialName,
            Spec,
            Unit,
            FinanceMath.FromScaled6(QuantityScaled6),
            FinanceMath.FromScaled6Nullable(DeliveryWeightScaled6),
            RefDocNo,
            RefYearMonth,
            SqliteEnumMapper.ToCalcStatus(CalcStatus),
            SqliteEnumMapper.ToReconcileStatus(ReconcileStatus),
            IsLocked != 0,
            FinanceMath.FromScaled6Nullable(AppliedDrawingWeightScaled6),
            FinanceMath.FromScaled6Nullable(UnitWeightDeviationScaled6),
            IsOverweightCapped != 0,
            FinanceMath.FromScaled6Nullable(AppliedUnitPriceScaled6),
            ComputedUnitPriceExact,
            FinanceMath.FromScaled6Nullable(AppliedTaxRateScaled6),
            FinanceMath.FromScaled4Nullable(NetAmountScaled4),
            FinanceMath.FromScaled4Nullable(TaxAmountScaled4),
            FinanceMath.FromScaled4Nullable(GrossAmountScaled4),
            Remark,
            string.IsNullOrWhiteSpace(ItemPricingMode) ? null : SqliteEnumMapper.ToPricingMode(ItemPricingMode),
            string.IsNullOrWhiteSpace(AppliedPricingMode) ? null : SqliteEnumMapper.ToPricingMode(AppliedPricingMode));
    }

    private sealed class TotalsRow
    {
        public long RowCount { get; set; }
        public long TotalQtyScaled6 { get; set; }
        public long TotalNetScaled4 { get; set; }
        public long TotalTaxScaled4 { get; set; }
        public long TotalGrossScaled4 { get; set; }
    }

    private sealed class DashboardRow
    {
        public long SupplierCount { get; set; }
        public long MaterialCount { get; set; }
        public long ActivePriceRuleCount { get; set; }
        public long VoucherCount { get; set; }
        public long PurchaseItemCount { get; set; }
        public long CalculatedItemCount { get; set; }
        public long PendingOrExceptionItemCount { get; set; }
        public long TotalGrossScaled4 { get; set; }
        public long TotalNetScaled4 { get; set; }
        public long TotalTaxScaled4 { get; set; }
        public string? LatestBatchNo { get; set; }
        public string? LatestBatchTime { get; set; }
    }

    private sealed class MaterialSettlementRow
    {
        public long PurchaseItemId { get; set; }
        public long SupplierId { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string DocNo { get; set; } = string.Empty;
        public string DocDate { get; set; } = string.Empty;
        public string RefDocNo { get; set; } = string.Empty;
        public string? RefYearMonth { get; set; }
        public long PriceRuleId { get; set; }
        public string PriceMatchSource { get; set; } = "REF_DOC_MONTH";
        public string AppliedPricingMode { get; set; } = "WEIGHT_CAPPED_KG";
        public long QuantityScaled6 { get; set; }
        public long? DeliveryWeightScaled6 { get; set; }
        public long AppliedDrawingWeightScaled6 { get; set; }
        public long BillableUnitWeightScaled6 { get; set; }
        public long? UnitWeightDeviationScaled6 { get; set; }
        public int IsOverweightCapped { get; set; }
        public long AppliedUnitPriceScaled6 { get; set; }
        public string ComputedUnitPriceExact { get; set; } = string.Empty;
        public long AppliedTaxRateScaled6 { get; set; }
        public long GrossAmountScaled4 { get; set; }
        public int IsLocked { get; set; }

        public MaterialSettlementHistoryItem ToDto()
        {
            PricingMode mode = SqliteEnumMapper.ToPricingMode(AppliedPricingMode);
            decimal billableWeight = FinanceMath.FromScaled6(BillableUnitWeightScaled6);
            decimal appliedUnitPrice = FinanceMath.FromScaled6(AppliedUnitPriceScaled6);
            decimal computedUnitPrice = decimal.TryParse(
                ComputedUnitPriceExact,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal parsed)
                ? parsed
                : (mode == PricingMode.WeightCappedKg
                    ? FinanceMath.RoundMetric(billableWeight * appliedUnitPrice)
                    : FinanceMath.RoundMetric(appliedUnitPrice));

            string exactText = string.IsNullOrWhiteSpace(ComputedUnitPriceExact)
                ? FinanceMath.FormatMetric(computedUnitPrice)
                : ComputedUnitPriceExact;

            return new MaterialSettlementHistoryItem(
                PurchaseItemId: PurchaseItemId,
                SupplierId: SupplierId,
                SupplierName: SupplierName,
                DocNo: DocNo,
                DocDate: SqliteEnumMapper.FromDbDate(DocDate),
                RefDocNo: RefDocNo,
                RefYearMonth: RefYearMonth,
                PriceRuleId: PriceRuleId,
                PriceMatchSource: SqliteEnumMapper.ToPriceMatchSource(PriceMatchSource),
                AppliedPricingMode: mode,
                Quantity: FinanceMath.FromScaled6(QuantityScaled6),
                DeliveryWeight: FinanceMath.FromScaled6Nullable(DeliveryWeightScaled6),
                AppliedDrawingWeight: FinanceMath.FromScaled6(AppliedDrawingWeightScaled6),
                BillableUnitWeight: billableWeight,
                UnitWeightDeviation: FinanceMath.FromScaled6Nullable(UnitWeightDeviationScaled6),
                IsOverweightCapped: IsOverweightCapped != 0,
                AppliedUnitPrice: appliedUnitPrice,
                ComputedUnitPrice: computedUnitPrice,
                ComputedUnitPriceExact: exactText,
                AppliedTaxRate: FinanceMath.FromScaled6(AppliedTaxRateScaled6),
                GrossAmount: FinanceMath.FromScaled4(GrossAmountScaled4),
                IsLocked: IsLocked != 0);
        }
    }
}
