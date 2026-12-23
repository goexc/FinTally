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
    ConflictPrice,
    PricingModeMismatch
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

public enum PriceTrendMetric
{
    /// <summary>单件基准含税价（元/件）：按件取原单价，按重取 图纸重量 × 含税公斤价。</summary>
    UnitGrossPrice,

    /// <summary>单件基准未税价（元/件）：单件基准含税价 / (1 + 税率)。</summary>
    UnitNetPrice,

    /// <summary>原始公斤含税价（元/kg）：仅展示按重量计价规则的含税公斤价。</summary>
    RawKgGrossPrice
}

public enum SettlementDeviationKind
{
    /// <summary>按基准单价或按件固定单价结算，与封顶基准一致。</summary>
    ExactBaseline,

    /// <summary>送货重量超过图纸重量，已按图纸重量封顶计价。</summary>
    OverweightCapped,

    /// <summary>送货重量低于图纸重量，实际结算单件价低于封顶基准价。</summary>
    UnderweightDiscount
}
