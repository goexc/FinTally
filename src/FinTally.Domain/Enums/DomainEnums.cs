namespace FinTally.Domain.Enums;

public enum BatchType
{
    Purchase,
    Material
}

public enum BatchStatus
{
    Active,
    Reverted
}

public enum PricingMode
{
    /// <summary>主模式：公斤封顶计价（计价单重 = min(送货重量, 图纸重量)）。</summary>
    WeightCappedKg,

    /// <summary>兼容预留：按件固定含税单价。</summary>
    FixedUnitPrice
}

public enum CalcStatus
{
    Pending,
    Calculated,
    MissingMaterial,
    MissingPrice,
    MissingWeight,
    NoValidPrice,
    ConflictPrice
}

public enum PriceMatchSource
{
    /// <summary>从明细引用单号提取的年度-月份 (YYYY-MM)。</summary>
    RefDocMonth,

    /// <summary>回退至单据头日期 (YYYY-MM-DD)。</summary>
    DocDate,

    /// <summary>人工指定价格版本。</summary>
    Manual
}

public enum ReconcileStatus
{
    Unreconciled,
    Matched,
    MatchedTolerance,
    Discrepancy
}

public enum ReconcileMatchType
{
    ExactKey,
    FallbackKey,
    Unmatched
}

public enum ReconcileMatchStatus
{
    Matched,
    MatchedTolerance,
    QtyDiff,
    WeightDiff,
    DeviationDiff,
    PriceOrAmountDiff,
    SupplierOnly,
    InternalOnly,
    DuplicateInFile
}

public enum ImportRowBucket
{
    New,
    Duplicate,
    Conflict,
    Invalid
}

public enum ConflictDecision
{
    SkipKeepExisting,
    OverwriteAndRecalculate
}

public enum ReconciliationSessionStatus
{
    Draft,
    Confirmed
}
