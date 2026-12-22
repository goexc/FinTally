using FinTally.Domain.Engines;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Tests;

public sealed class MatchingDedupReconcileTests
{
    [Fact]
    public void RefDocMonthExtractor_ExtractsYearMonthFromVoucherReferences()
    {
        Assert.True(RefDocMonthExtractor.TryExtract("PV-2026-04-00161", out YearMonth ym1));
        Assert.Equal(new YearMonth(2026, 4), ym1);
        Assert.Equal(new DateOnly(2026, 4, 1), ym1.StartDate);
        Assert.Equal(new DateOnly(2026, 4, 30), ym1.EndDate);

        // 闰年 2 月边界
        Assert.True(RefDocMonthExtractor.TryExtract("PV-2024-02-00010", out YearMonth ym2));
        Assert.Equal(new DateOnly(2024, 2, 29), ym2.EndDate);

        Assert.True(RefDocMonthExtractor.TryExtract("RK-2025/12-998", out YearMonth ym3));
        Assert.Equal("2025-12", ym3.ToIsoString());

        Assert.False(RefDocMonthExtractor.TryExtract("INVALID-DOC-NO", out _));
    }

    [Fact]
    public void PriceRuleMatcher_MatchesRefDocMonth_DetectsConflictAndVoidedRules()
    {
        var rules = new List<MaterialPriceRule>
        {
            new()
            {
                Id = 1,
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 3.64m,
                UnitPrice = 10.00m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 6, 30),
                IsVoided = false
            },
            new()
            {
                Id = 2,
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 3.64m,
                UnitPrice = 11.00m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 7, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                IsVoided = false
            },
            new()
            {
                Id = 3,
                PricingMode = PricingMode.WeightCappedKg,
                DrawingWeight = 9.99m,
                UnitPrice = 99.00m,
                TaxRate = 0.13m,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EffectiveTo = new DateOnly(2026, 12, 31),
                IsVoided = true // 作废规则不应命中
            }
        };

        // 估价冲回开单日期在 12 月，但引用单号为 2026-04，应命中上半年价格 10.00 元！
        PriceMatchResult m1 = PriceRuleMatcher.Match(
            rules,
            refDocNo: "PV-2026-04-00161",
            docDate: new DateOnly(2026, 12, 18),
            deliveryWeight: 3.50m);

        Assert.Equal(CalcStatus.Calculated, m1.Status);
        Assert.Equal(1L, m1.MatchedRule!.Id);
        Assert.Equal(PriceMatchSource.RefDocMonth, m1.MatchSource);
        Assert.Equal("2026-04", m1.MatchKey);
        Assert.False(m1.IsPartialMonthCoverage);

        // 缺送货重量 -> MissingWeight
        PriceMatchResult mNoWeight = PriceRuleMatcher.Match(
            rules,
            refDocNo: "PV-2026-08-00626",
            docDate: new DateOnly(2026, 12, 18),
            deliveryWeight: null);
        Assert.Equal(CalcStatus.MissingWeight, mNoWeight.Status);
        Assert.Equal(2L, mNoWeight.MatchedRule!.Id);

        // 月中调价导致同一月份重叠两条 -> ConflictPrice
        var midMonthRules = new List<MaterialPriceRule>
        {
            new() { Id = 10, DrawingWeight = 1m, UnitPrice = 10m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 3, 1), EffectiveTo = new DateOnly(2026, 3, 15) },
            new() { Id = 11, DrawingWeight = 1m, UnitPrice = 12m, TaxRate = 0.13m, EffectiveFrom = new DateOnly(2026, 3, 16), EffectiveTo = new DateOnly(2026, 12, 31) }
        };
        PriceMatchResult mConflict = PriceRuleMatcher.Match(midMonthRules, "PV-2026-03-00001", new DateOnly(2026, 12, 18), 1m);
        Assert.Equal(CalcStatus.ConflictPrice, mConflict.Status);
    }

    [Fact]
    public void DateRangeOverlapChecker_DetectsOverlapsAndGapsCorrectly()
    {
        var entries = new[]
        {
            new PriceRangeEntry("行2", "S1|A", "盛祥机械", "A", new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), false),
            new PriceRangeEntry("行3", "S1|A", "盛祥机械", "A", new DateOnly(2026, 6, 30), new DateOnly(2026, 12, 31), false), // 重叠 1 天
            new PriceRangeEntry("行4", "S1|B", "盛祥机械", "B", new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), false),
            new PriceRangeEntry("行5", "S1|B", "盛祥机械", "B", new DateOnly(2026, 5, 1), new DateOnly(2026, 12, 31), false), // 4月断档
            new PriceRangeEntry("行6", "S1|B", "盛祥机械", "B", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), true)   // 作废忽略
        };

        DateRangeCheckReport report = DateRangeOverlapChecker.Check(entries);

        Assert.True(report.HasConflicts);
        Assert.Single(report.Conflicts);
        Assert.Equal(new DateOnly(2026, 6, 30), report.Conflicts[0].OverlapFrom);
        Assert.Single(report.GapWarnings);
        Assert.Equal(new DateOnly(2026, 4, 1), report.GapWarnings[0].GapFrom);
        Assert.Equal(new DateOnly(2026, 4, 30), report.GapWarnings[0].GapTo);
    }

    [Fact]
    public void TextNormalizer_UnifiesMixedParentheses_AndDistinguishesRevisionSuffix()
    {
        // 真实附件 1 第 14 行出现「胶板（WX)」混用全半角括号
        Assert.Equal(
            TextNormalizer.NormalizeKeySegment("胶板（WX)"),
            TextNormalizer.NormalizeKeySegment("胶板(WX)"));

        // 真实附件 2 第 29/30 行：GMV1401220051 与 GMV1401220051a 为不同图纸版本
        Assert.NotEqual(
            TextNormalizer.NormalizeKeySegment("GMV1401220051"),
            TextNormalizer.NormalizeKeySegment("GMV1401220051a"));
    }

    [Fact]
    public void DeduplicationAnalyzer_ClassifiesAllFourBuckets()
    {
        var existing = new Dictionary<string, ExistingPurchaseSnapshot>(StringComparer.Ordinal)
        {
            ["PK1|PV1|A|S1"] = new ExistingPurchaseSnapshot(1, "PK1|PV1|A|S1", "fp_same", false, "B001", 100m, 2.5m),
            ["PK1|PV2|A|S2"] = new ExistingPurchaseSnapshot(2, "PK1|PV2|A|S2", "fp_old", true, "B001", 200m, 3.0m)
        };

        var incoming = new[]
        {
            new IncomingPurchaseCandidate(7, "PK1", "PV1", "A", "S1", "PK1|PV1|A|S1", "fp_same", null), // Duplicate
            new IncomingPurchaseCandidate(8, "PK1", "PV2", "A", "S2", "PK1|PV2|A|S2", "fp_new", null),  // Conflict (locked)
            new IncomingPurchaseCandidate(9, "PK1", "PV3", "A", "S3", "PK1|PV3|A|S3", "fp_3", null),    // New
            new IncomingPurchaseCandidate(10, "PK1", "PV3", "A", "S3", "PK1|PV3|A|S3", "fp_3", null)    // In-file duplicate -> Invalid
        };

        DeduplicationReport report = DeduplicationAnalyzer.Analyze(incoming, existing);

        Assert.Equal(1, report.NewCount);
        Assert.Equal(1, report.DuplicateCount);
        Assert.Equal(1, report.ConflictCount);
        Assert.Equal(1, report.InvalidCount);
        Assert.True(report.HasBlockingErrors);
    }

    [Fact]
    public void ReconciliationEngine_DetectsExactMatch_Tolerance_Diffs_AndSpecSummary()
    {
        var internalRows = new[]
        {
            new ReconcileInternalRow(1, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-001", "齿轮", "S001",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-001", "齿轮", "S001"),
                100m, 2.5m, 2.5m, 0m, 25m, 2212.3894m, 287.6106m, 2500.0000m, 0.13m),
            new ReconcileInternalRow(2, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-002", "支架", "S002",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-002", "支架", "S002"),
                50m, 1.8m, 2.0m, -0.2m, 18m, 796.4602m, 103.5398m, 900.0000m, 0.13m),
            new ReconcileInternalRow(3, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-003", "漏报件", "S003",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-003", "漏报件", "S003"),
                10m, 1.0m, 1.0m, 0m, 10m, 88.4956m, 11.5044m, 100.0000m, 0.13m)
        };

        var supplierRows = new[]
        {
            // S001：尾差 +0.0050 元
            new ReconcileSupplierRow(5, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-001", "齿轮", "S001",
                100m, 2.5m, 2.5m, 0m, 25m, 2212.3938m, 287.6112m, 2500.0050m, 0.13m),
            // S002：数量不符（55 vs 50）
            new ReconcileSupplierRow(6, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-002", "支架", "S002",
                55m, 1.8m, 2.0m, -0.2m, 18m, 876.1062m, 113.8938m, 990.0000m, 0.13m),
            // S004：供应商多出
            new ReconcileSupplierRow(7, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-004", "多出件", "S004",
                20m, 1.0m, 1.0m, 0m, 10m, 176.9912m, 23.0088m, 200.0000m, 0.13m)
        };

        // 1. 零容差模式下：S001 应标为金额不符
        ReconciliationResult strictResult = ReconciliationEngine.Reconcile(internalRows, supplierRows, toleranceAmount: 0m);
        Assert.Equal(0, strictResult.MatchedCount);
        Assert.Equal(0, strictResult.ToleranceMatchedCount);
        Assert.Equal(4, strictResult.DiscrepancyCount);

        // 2. 开启 ±0.01 元容差模式：S001 应标为 MatchedTolerance，S002 数量不符，S003 我方多出，S004 供应商多出
        ReconciliationResult tolResult = ReconciliationEngine.Reconcile(internalRows, supplierRows, toleranceAmount: 0.01m);
        Assert.Equal(0, tolResult.MatchedCount);
        Assert.Equal(1, tolResult.ToleranceMatchedCount);
        Assert.Equal(3, tolResult.DiscrepancyCount);
        Assert.Contains(tolResult.Lines, l => l.Spec == "S001" && l.MatchStatus == ReconcileMatchStatus.MatchedTolerance);
        Assert.Contains(tolResult.Lines, l => l.Spec == "S002" && l.MatchStatus == ReconcileMatchStatus.QtyDiff);
        Assert.Contains(tolResult.Lines, l => l.Spec == "S003" && l.MatchStatus == ReconcileMatchStatus.InternalOnly);
        Assert.Contains(tolResult.Lines, l => l.Spec == "S004" && l.MatchStatus == ReconcileMatchStatus.SupplierOnly);

        // 汇总视图校验
        Assert.Equal(4, tolResult.SpecSummaries.Count);
        Assert.Equal(3500.0000m, tolResult.InternalGrossTotal);
        Assert.Equal(3690.0050m, tolResult.SupplierGrossTotal);
        Assert.Equal(190.0050m, tolResult.DiffGrossTotal);
    }

    [Fact]
    public void ReconciliationEngine_P0_4_DoesNotSkipNetAndTaxValidationWhenGrossWithinTolerance()
    {
        var internalRows = new[]
        {
            new ReconcileInternalRow(1, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-001", "齿轮", "S001",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-001", "齿轮", "S001"),
                100m, 2.5m, 2.5m, 0m, 25m, 2212.3894m, 287.6106m, 2500.0000m, 0.13m),
            new ReconcileInternalRow(2, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-002", "支架", "S002",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-002", "支架", "S002"),
                100m, 2.5m, 2.5m, 0m, 25m, 2212.3894m, 287.6106m, 2500.0000m, 0.13m)
        };

        var supplierRows = new[]
        {
            // S001：价税合计仅差 +0.0050（在 0.01 容差内），但税率错按 6% 算，非税和税额相差 146 元！必须标为金额不符且在差异说明标注税率不符！
            new ReconcileSupplierRow(5, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-001", "齿轮", "S001",
                100m, 2.5m, 2.5m, 0m, 25m, 2358.4953m, 141.5097m, 2500.0050m, 0.06m),
            // S002：价税合计完全一致，但非税/税额互有 ±0.0050 尾差 -> 必须标为 MatchedTolerance（不可标为完全一致）
            new ReconcileSupplierRow(6, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-002", "支架", "S002",
                100m, 2.5m, 2.5m, 0m, 25m, 2212.3944m, 287.6056m, 2500.0000m, 0.13m)
        };

        ReconciliationResult res = ReconciliationEngine.Reconcile(internalRows, supplierRows, toleranceAmount: 0.01m);

        ReconcileLineResult s1Line = Assert.Single(res.Lines, l => l.Spec == "S001");
        Assert.Equal(ReconcileMatchStatus.PriceOrAmountDiff, s1Line.MatchStatus);
        Assert.Contains("税率不符(我方 13% vs 供应商 6%)", s1Line.DiffSummary);
        Assert.Contains(res.Lines, l => l.Spec == "S002" && l.MatchStatus == ReconcileMatchStatus.MatchedTolerance);
    }

    [Fact]
    public void PurchaseRemarkWeightParser_ParsesWeightFormat_EmptyAsQuantity_AndWarnsOnOtherFormats()
    {
        // 1. 标准「1.2Kg/件」及大小写、全半角、空格变体 -> 按公斤计价并提取精确单重
        RemarkPricingParseResult r1 = PurchaseRemarkWeightParser.Parse("1.2Kg/件", "件");
        Assert.Equal(RemarkPricingKind.WeightPerUnit, r1.Kind);
        Assert.Equal(PricingMode.WeightCappedKg, r1.InferredPricingMode);
        Assert.Equal(1.2m, r1.ExtractedWeightKg);
        Assert.Null(r1.WarningMessage);

        RemarkPricingParseResult r2 = PurchaseRemarkWeightParser.Parse("１．２５ ｋｇ ／ 个", "个");
        Assert.Equal(RemarkPricingKind.WeightPerUnit, r2.Kind);
        Assert.Equal(PricingMode.WeightCappedKg, r2.InferredPricingMode);
        Assert.Equal(1.25m, r2.ExtractedWeightKg);
        Assert.Null(r2.WarningMessage);

        // 单位不一致时仍识别为公斤计价但给出温和提示
        RemarkPricingParseResult rMismatch = PurchaseRemarkWeightParser.Parse("1.2Kg/个", "件");
        Assert.Equal(RemarkPricingKind.WeightPerUnit, rMismatch.Kind);
        Assert.Equal(1.2m, rMismatch.ExtractedWeightKg);
        Assert.NotNull(rMismatch.WarningMessage);

        // 2. 空备注 -> 按数量计价且无提示
        RemarkPricingParseResult rEmpty = PurchaseRemarkWeightParser.Parse("   ", "米");
        Assert.Equal(RemarkPricingKind.Empty, rEmpty.Kind);
        Assert.Equal(PricingMode.FixedUnitPrice, rEmpty.InferredPricingMode);
        Assert.Null(rEmpty.ExtractedWeightKg);
        Assert.Null(rEmpty.WarningMessage);

        // 3. 其他格式内容（如附件 1 第 32 行「硅胶胶条」、「1.2kg」、「0Kg/件」、「约1.2Kg/件」）-> 标记 UnrecognizedFormat 并输出提示
        foreach (string bad in new[] { "硅胶胶条", "1.2kg", "1.2Kg件", "0Kg/件", "-1.2Kg/件", "约1.2Kg/件", "1.2g/件" })
        {
            RemarkPricingParseResult res = PurchaseRemarkWeightParser.Parse(bad, "件");
            Assert.Equal(RemarkPricingKind.UnrecognizedFormat, res.Kind);
            Assert.Equal(PricingMode.FixedUnitPrice, res.InferredPricingMode);
            Assert.Null(res.ExtractedWeightKg);
            Assert.False(string.IsNullOrWhiteSpace(res.WarningMessage));
        }
    }
}
