using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Application.Models;

// ==================== 采购开单 Excel 解析与预检模型 ====================

public sealed record ParsedPurchaseItemRow(
    int SourceRowNo,
    int LineOrder,
    string? WarehouseName,
    string MaterialName,
    string Spec,
    string Unit,
    decimal Quantity,
    decimal? DeliveryWeight,
    string RefDocNo,
    string? RefYearMonth,
    string? Remark,
    string? ValidationError,
    PricingMode? InferredPricingMode = null,
    RemarkPricingKind RemarkPricingKind = RemarkPricingKind.Empty,
    string? RemarkWarning = null);

public sealed record ParsedPurchaseVoucherBlock(
    int HeaderStartRow,
    string DocNo,
    DateOnly? DocDate,
    string? DocType,
    string SupplierRawName,
    string? SettlementUnit,
    string? InvoiceNo,
    string? AuditStatus,
    string? Maker,
    string? Auditor,
    string? Summary,
    decimal? DeclaredTotalQuantity,
    IReadOnlyList<ParsedPurchaseItemRow> Items,
    IReadOnlyList<string> Warnings);

public sealed record ParsedPurchaseWorkbook(
    string FilePath,
    string FileName,
    string FileSha256,
    IReadOnlyList<ParsedPurchaseVoucherBlock> Vouchers,
    IReadOnlyList<string> FileWarnings);

public sealed record PurchasePreviewItem(
    int SourceRowNo,
    string DocNo,
    DateOnly DocDate,
    string SupplierRawName,
    string SupplierResolvedName,
    string? WarehouseName,
    string MaterialName,
    string Spec,
    string Unit,
    decimal Quantity,
    decimal? DeliveryWeight,
    string RefDocNo,
    string? RefYearMonth,
    string? Remark,
    string BusinessKey,
    string ContentFingerprint,
    ImportRowBucket Bucket,
    ExistingPurchaseSnapshot? ExistingSnapshot,
    string Reason,
    ParsedPurchaseVoucherBlock SourceVoucher,
    int LineOrder,
    PricingMode? InferredPricingMode = null,
    RemarkPricingKind RemarkPricingKind = RemarkPricingKind.Empty,
    string? RemarkWarning = null);

public sealed record PurchaseImportPreview(
    string FilePath,
    string FileName,
    string FileSha256,
    bool IsExactFileDuplicate,
    string? DuplicateBatchNo,
    string? DuplicateImportedAt,
    int VoucherCount,
    IReadOnlyList<PurchasePreviewItem> Items,
    IReadOnlyList<string> Warnings)
{
    public int NewCount => Items.Count(i => i.Bucket == ImportRowBucket.New);
    public int DuplicateCount => Items.Count(i => i.Bucket == ImportRowBucket.Duplicate);
    public int ConflictCount => Items.Count(i => i.Bucket == ImportRowBucket.Conflict);
    public int InvalidCount => Items.Count(i => i.Bucket == ImportRowBucket.Invalid);
    public int RemarkWarningCount => Items.Count(i => !string.IsNullOrWhiteSpace(i.RemarkWarning));
    public bool CanCommit => !IsExactFileDuplicate && InvalidCount == 0 && (NewCount > 0 || ConflictCount > 0);
}

public sealed record PurchaseImportCommitResult(
    long BatchId,
    string BatchNo,
    int VoucherCount,
    int InsertedRows,
    int UpdatedRows,
    int SkippedRows,
    string? BackupFileName);

// ==================== 物料价格表 Excel 解析与预检模型 ====================

public sealed record ParsedMaterialPriceRow(
    int SourceRowNo,
    string? SourceSeqNo,
    DateOnly? IssueDate,
    string SupplierRawName,
    string MaterialName,
    string RawSpecText,
    string NormalizedSpecCode,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal? UnitPrice,
    decimal? TaxRate,
    DateOnly? EffectiveFrom,
    DateOnly? EffectiveTo,
    string? PriceRemark,
    string? SupplierAgreed,
    string? AgreedAt,
    string? ConfirmRemark,
    bool IsVoided,
    string? ValidationError,
    string? AdvisoryWarning)
{
    public string PricingModeDisplay => PricingMode.ToDisplayText();
}

public sealed record ParsedMaterialWorkbook(
    string FilePath,
    string FileName,
    string FileSha256,
    bool HasTaxRateColumn,
    bool HasPricingModeColumn,
    IReadOnlyList<ParsedMaterialPriceRow> Rows,
    IReadOnlyList<string> FileWarnings);

public sealed record UnresolvedSupplierItem(
    string RawAliasName,
    int RowCount,
    long? SuggestedSupplierId,
    string? SuggestedSupplierName);

public sealed record SupplierResolutionChoice(
    string RawAliasName,
    long? BindToExistingSupplierId,
    string? NewCanonicalName);

public sealed record MaterialImportPreview(
    string FilePath,
    string FileName,
    string FileSha256,
    bool IsExactFileDuplicate,
    string? DuplicateBatchNo,
    string? DuplicateImportedAt,
    IReadOnlyList<ParsedMaterialPriceRow> Rows,
    IReadOnlyList<UnresolvedSupplierItem> UnresolvedSuppliers,
    DateRangeCheckReport RangeCheckReport,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<int, long>? PendingPriceUpdatesByRowNo = null)
{
    public int TotalCount => Rows.Count;
    public int VoidedCount => Rows.Count(r => r.IsVoided);
    public int InvalidCount => Rows.Count(r => !r.IsVoided && !string.IsNullOrWhiteSpace(r.ValidationError));
    public int PendingPriceCount => Rows.Count(r => !r.IsVoided && string.IsNullOrWhiteSpace(r.ValidationError) && !r.UnitPrice.HasValue);
    public int PendingPriceUpdateCount => PendingPriceUpdatesByRowNo?.Count ?? 0;
    public int ValidActiveCount => Rows.Count(r => !r.IsVoided && string.IsNullOrWhiteSpace(r.ValidationError));
    public bool CanCommit => !IsExactFileDuplicate && InvalidCount == 0 && !RangeCheckReport.HasConflicts && (ValidActiveCount > 0 || VoidedCount > 0);
}

public sealed record MaterialImportCommitResult(
    long BatchId,
    string BatchNo,
    int InsertedRules,
    int VoidedRecorded,
    int PendingPriceCount,
    string? BackupFileName,
    int UpdatedPendingRules = 0);

public sealed record MaterialPriceRuleUpdateRequest(
    long RuleId,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal? UnitPrice,
    decimal TaxRate,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    string? PriceRemark);

public sealed record MaterialPriceRuleView(
    long RuleId,
    string? SourceSeqNo,
    string? IssueDate,
    long SupplierId,
    string SupplierName,
    long MaterialId,
    string SpecCode,
    string RawSpecText,
    string MaterialName,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal? UnitPrice,
    decimal TaxRate,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    string? PriceRemark,
    string? SupplierAgreed,
    string? AgreedAt,
    string? ConfirmRemark,
    bool IsVoided)
{
    public string PricingModeDisplay => PricingMode.ToDisplayText();
}

// ==================== 标准采购开单（原格式 A）导出与读取模型 ====================

public sealed record FormatAVoucherBlock(
    string DocNo,
    DateOnly DocDate,
    string? DocType,
    string SupplierName,
    string? InvoiceNo,
    decimal? DeclaredGrossTotal,
    IReadOnlyList<FormatAItemRow> Items);

public sealed record FormatAItemRow(
    int SourceRowNo,
    string? WarehouseName,
    string MaterialName,
    string Spec,
    string Unit,
    decimal Quantity,
    decimal? TaxInclusiveUnitPrice,
    decimal? NetAmount,
    decimal? TaxRate,
    decimal? TaxAmount,
    decimal? GrossAmount,
    string RefDocNo,
    decimal? DeliveryWeight,
    decimal? DrawingWeight,
    decimal? PricePerKg,
    decimal? UnitWeightDeviation);

public sealed record ParsedFormatAWorkbook(
    string FilePath,
    string FileName,
    string FileSha256,
    IReadOnlyList<FormatAVoucherBlock> Vouchers,
    IReadOnlyList<string> Warnings);
