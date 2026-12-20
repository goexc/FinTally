using FinTally.Domain.Enums;

namespace FinTally.Domain.Entities;

public sealed class ImportBatch
{
    public long Id { get; set; }
    public string BatchNo { get; set; } = string.Empty;
    public BatchType BatchType { get; set; }
    public string SourceFile { get; set; } = string.Empty;
    public string FileSha256 { get; set; } = string.Empty;
    public int VoucherCount { get; set; }
    public int TotalRows { get; set; }
    public int InsertedRows { get; set; }
    public int UpdatedRows { get; set; }
    public int SkippedRows { get; set; }
    public BatchStatus Status { get; set; } = BatchStatus.Active;
    public string ImportedAt { get; set; } = string.Empty;
    public string? Remark { get; set; }

    public string BatchTypeDisplay => BatchType.ToDisplayText();
    public string StatusDisplay => Status.ToDisplayText();
}

public sealed class Supplier
{
    public long Id { get; set; }
    public string? SupplierCode { get; set; }
    public string CanonicalName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class SupplierAlias
{
    public long Id { get; set; }
    public long SupplierId { get; set; }
    public string AliasName { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class Material
{
    public long Id { get; set; }
    public string SpecCode { get; set; } = string.Empty;
    public string MaterialName { get; set; } = string.Empty;
    public string Unit { get; set; } = "件";
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class MaterialPriceRule
{
    public long Id { get; set; }
    public string? SourceSeqNo { get; set; }
    public string? IssueDate { get; set; }
    public long SupplierId { get; set; }
    public long MaterialId { get; set; }
    public string RawSpecText { get; set; } = string.Empty;
    public PricingMode PricingMode { get; set; } = PricingMode.WeightCappedKg;
    public decimal DrawingWeight { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal TaxRate { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly EffectiveTo { get; set; }
    public string? PriceRemark { get; set; }
    public string? SupplierAgreed { get; set; }
    public string? AgreedAt { get; set; }
    public string? ConfirmRemark { get; set; }
    public bool IsVoided { get; set; }
    public long? ImportBatchId { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class PurchaseVoucher
{
    public long Id { get; set; }
    public string DocNo { get; set; } = string.Empty;
    public DateOnly DocDate { get; set; }
    public string? DocType { get; set; }
    public long SupplierId { get; set; }
    public string? SettlementUnit { get; set; }
    public string? InvoiceNo { get; set; }
    public string? AuditStatus { get; set; }
    public string? Maker { get; set; }
    public string? Auditor { get; set; }
    public string? Summary { get; set; }
    public long FirstBatchId { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class PurchaseItem
{
    public long Id { get; set; }
    public long VoucherId { get; set; }
    public long ImportBatchId { get; set; }
    public int LineOrder { get; set; }
    public int SourceRowNo { get; set; }
    public string? WarehouseName { get; set; }
    public string MaterialName { get; set; } = string.Empty;
    public string Spec { get; set; } = string.Empty;
    public string Unit { get; set; } = "件";
    public decimal Quantity { get; set; }
    public decimal? DeliveryWeight { get; set; }
    public PricingMode? PricingMode { get; set; }
    public string RefDocNo { get; set; } = string.Empty;
    public string? RefYearMonth { get; set; }
    public string? Remark { get; set; }
    public string BusinessKey { get; set; } = string.Empty;
    public string ContentFingerprint { get; set; } = string.Empty;
    public CalcStatus CalcStatus { get; set; } = CalcStatus.Pending;
    public ReconcileStatus ReconcileStatus { get; set; } = ReconcileStatus.Unreconciled;
    public bool IsLocked { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class PurchaseCalculation
{
    public long PurchaseItemId { get; set; }
    public long PriceRuleId { get; set; }
    public PriceMatchSource PriceMatchSource { get; set; }
    public string PriceMatchKey { get; set; } = string.Empty;
    public PricingMode AppliedPricingMode { get; set; }
    public decimal AppliedDrawingWeight { get; set; }
    public decimal BillableUnitWeight { get; set; }

    /// <summary>
    /// 单件偏差重量 = 送货重量 - 图纸重量（仅保留负值和 0；送货重量 >= 图纸重量时为 0；按件固定模式为 null）。
    /// 不记录总偏差重量。
    /// </summary>
    public decimal? UnitWeightDeviation { get; set; }

    public bool IsOverweightCapped { get; set; }
    public decimal AppliedUnitPrice { get; set; }
    public string ComputedUnitPriceExact { get; set; } = string.Empty;
    public decimal AppliedTaxRate { get; set; }
    public decimal NetAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrossAmount { get; set; }
    public string CalculatedAt { get; set; } = string.Empty;
}

public sealed class ReconciliationSession
{
    public long Id { get; set; }
    public string SessionNo { get; set; } = string.Empty;
    public long SupplierId { get; set; }
    public DateOnly DateFrom { get; set; }
    public DateOnly DateTo { get; set; }
    public string SupplierFileName { get; set; } = string.Empty;
    public string SupplierFileSha256 { get; set; } = string.Empty;
    public decimal ToleranceAmount { get; set; }
    public int InternalCount { get; set; }
    public int SupplierCount { get; set; }
    public int MatchedCount { get; set; }
    public int ToleranceMatchedCount { get; set; }
    public int DiscrepancyCount { get; set; }
    public decimal InternalGrossTotal { get; set; }
    public decimal SupplierGrossTotal { get; set; }
    public decimal DiffGrossTotal { get; set; }
    public ReconciliationSessionStatus Status { get; set; } = ReconciliationSessionStatus.Draft;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class ReconciliationItem
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public ReconcileMatchType MatchType { get; set; }
    public ReconcileMatchStatus MatchStatus { get; set; }
    public long? PurchaseItemId { get; set; }
    public int? SupplierRowNo { get; set; }
    public string? BusinessKey { get; set; }
    public string? DocNo { get; set; }
    public string? RefDocNo { get; set; }
    public string? MaterialName { get; set; }
    public string? Spec { get; set; }
    public decimal? InternalQty { get; set; }
    public decimal? SupplierQty { get; set; }
    public decimal? InternalWeight { get; set; }
    public decimal? SupplierWeight { get; set; }
    public decimal? InternalGross { get; set; }
    public decimal? SupplierGross { get; set; }
    public decimal? DiffGross { get; set; }
    public string? DiffSummary { get; set; }
    public string? DetailJson { get; set; }
    public string? ResolutionNote { get; set; }
}

public sealed class AuditLog
{
    public long Id { get; set; }
    public string ActionType { get; set; } = string.Empty;
    public string? TargetRef { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;

    public string ActionTypeDisplay => DomainDisplayLabels.FormatAuditActionType(ActionType);
}
