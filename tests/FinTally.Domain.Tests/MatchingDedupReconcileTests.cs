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
            new PriceRangeEntry("行2", "S1|A", "示例乙机械", "A", new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), false),
            new PriceRangeEntry("行3", "S1|A", "示例乙机械", "A", new DateOnly(2026, 6, 30), new DateOnly(2026, 12, 31), false), // 重叠 1 天
            new PriceRangeEntry("行4", "S1|B", "示例乙机械", "B", new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), false),
            new PriceRangeEntry("行5", "S1|B", "示例乙机械", "B", new DateOnly(2026, 5, 1), new DateOnly(2026, 12, 31), false), // 4月断档
            new PriceRangeEntry("行6", "S1|B", "示例乙机械", "B", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), true)   // 作废忽略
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
                100m, 2.5m, 2.5m, 0m, 25m, 2212.39m, 287.61m, 2500.00m, 0.13m),
            new ReconcileInternalRow(2, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-002", "支架", "S002",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-002", "支架", "S002"),
                50m, 1.8m, 2.0m, -0.2m, 18m, 796.46m, 103.54m, 900.00m, 0.13m),
            new ReconcileInternalRow(3, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-003", "漏报件", "S003",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-003", "漏报件", "S003"),
                10m, 1.0m, 1.0m, 0m, 10m, 88.50m, 11.50m, 100.00m, 0.13m)
        };

        var supplierRows = new[]
        {
            // S001：尾差 +0.01 元
            new ReconcileSupplierRow(5, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-001", "齿轮", "S001",
                100m, 2.5m, 2.5m, 0m, 25m, 2212.40m, 287.61m, 2500.01m, 0.13m),
            // S002：数量不符（55 vs 50）
            new ReconcileSupplierRow(6, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-002", "支架", "S002",
                55m, 1.8m, 2.0m, -0.2m, 18m, 876.11m, 113.89m, 990.00m, 0.13m),
            // S004：供应商多出
            new ReconcileSupplierRow(7, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-004", "多出件", "S004",
                20m, 1.0m, 1.0m, 0m, 10m, 176.99m, 23.01m, 200.00m, 0.13m)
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
        Assert.Equal(3500.00m, tolResult.InternalGrossTotal);
        Assert.Equal(3690.01m, tolResult.SupplierGrossTotal);
        Assert.Equal(190.01m, tolResult.DiffGrossTotal);
    }

    [Fact]
    public void ReconciliationEngine_P0_4_DoesNotSkipNetAndTaxValidationWhenGrossWithinTolerance()
    {
        var internalRows = new[]
        {
            new ReconcileInternalRow(1, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-001", "齿轮", "S001",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-001", "齿轮", "S001"),
                100m, 2.5m, 2.5m, 0m, 25m, 2212.39m, 287.61m, 2500.00m, 0.13m),
            new ReconcileInternalRow(2, "PK-1", new DateOnly(2026, 12, 3), "PV-2026-04-002", "支架", "S002",
                TextNormalizer.BuildPurchaseBusinessKey("PK-1", "PV-2026-04-002", "支架", "S002"),
                100m, 2.5m, 2.5m, 0m, 25m, 2212.39m, 287.61m, 2500.00m, 0.13m)
        };

        var supplierRows = new[]
        {
            // S001：价税合计仅差 +0.01（在 0.01 容差内），但税率错按 6% 算，非税和税额相差 146 元！必须标为金额不符且在差异说明标注税率不符！
            new ReconcileSupplierRow(5, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-001", "齿轮", "S001",
                100m, 2.5m, 2.5m, 0m, 25m, 2358.50m, 141.51m, 2500.01m, 0.06m),
            // S002：价税合计完全一致，但非税/税额互有 ±0.01 尾差 -> 必须标为 MatchedTolerance（不可标为完全一致）
            new ReconcileSupplierRow(6, "PK-1", new DateOnly(2026, 12, 3), "INV1", "PV-2026-04-002", "支架", "S002",
                100m, 2.5m, 2.5m, 0m, 25m, 2212.40m, 287.60m, 2500.00m, 0.13m)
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

    [Fact]
    public void PriceRuleMatcher_BlocksCalculation_WhenItemPricingModeMismatchesRule()
    {
        var kgRule = new MaterialPriceRule
        {
            Id = 1,
            PricingMode = PricingMode.WeightCappedKg,
            DrawingWeight = 1.50m,
            UnitPrice = 10.00m,
            TaxRate = 0.13m,
            EffectiveFrom = new DateOnly(2026, 1, 1),
            EffectiveTo = new DateOnly(2026, 12, 31)
        };

        PriceMatchResult mismatch1 = PriceRuleMatcher.Match([kgRule], "PV-2026-04-0001", new DateOnly(2026, 4, 1), null, PricingMode.FixedUnitPrice);
        Assert.Equal(CalcStatus.PricingModeMismatch, mismatch1.Status);
        Assert.Contains("计价模式不匹配", mismatch1.DiagnosticMessage);

        var fixedRule = new MaterialPriceRule
        {
            Id = 2,
            PricingMode = PricingMode.FixedUnitPrice,
            DrawingWeight = 0m,
            UnitPrice = 20.00m,
            TaxRate = 0.13m,
            EffectiveFrom = new DateOnly(2026, 1, 1),
            EffectiveTo = new DateOnly(2026, 12, 31)
        };

        PriceMatchResult mismatch2 = PriceRuleMatcher.Match([fixedRule], "PV-2026-04-0001", new DateOnly(2026, 4, 1), 1.2m, PricingMode.WeightCappedKg);
        Assert.Equal(CalcStatus.PricingModeMismatch, mismatch2.Status);
    }

    [Fact]
    public void ReconciliationEngine_RejectsMissingAmounts_AndSupportsSplitWarehouseBuckets()
    {
        var internalSingle = new ReconcileInternalRow(
            1, "PK-1", new DateOnly(2026, 4, 1), "PV-2026-04-01", "压板", "SP-1",
            "PK-1|PV-2026-04-01|压板|SP-1", 10m, 1.0m, 1.0m, 0m, 15.0m, 132.74m, 17.26m, 150.00m, 0.13m);
        var supplierBlankAmounts = new ReconcileSupplierRow(
            10, "PK-1", new DateOnly(2026, 4, 1), "INV-1", "PV-2026-04-01",
            "压板", "SP-1", 10m, 1.0m, 1.0m, 0m, null, null, null, null, 0.13m);

        ReconciliationResult missingRes = ReconciliationEngine.Reconcile([internalSingle], [supplierBlankAmounts], 0.01m);
        Assert.Equal(0, missingRes.MatchedCount);
        Assert.Equal(1, missingRes.DiscrepancyCount);
        Assert.Equal(ReconcileMatchStatus.PriceOrAmountDiff, missingRes.Lines[0].MatchStatus);

        // 合法拆仓（|SPLIT#...）与供应商无 BusinessKey 文件双向匹配
        var splitA = new ReconcileInternalRow(
            2, "PK-2", new DateOnly(2026, 4, 2), "PV-2026-04-02", "胶垫", "SP-2",
            "PK-2|PV-2026-04-02|胶垫|SP-2", 5m, 1.0m, 1.0m, 0m, 10m, 44.25m, 5.75m, 50.00m, 0.13m);
        var splitB = new ReconcileInternalRow(
            3, "PK-2", new DateOnly(2026, 4, 2), "PV-2026-04-02", "胶垫", "SP-2",
            "PK-2|PV-2026-04-02|胶垫|SP-2|SPLIT#2:WH2", 8m, 1.0m, 1.0m, 0m, 10m, 70.80m, 9.20m, 80.00m, 0.13m);
        var supSplitA = new ReconcileSupplierRow(
            1, "PK-2", new DateOnly(2026, 4, 2), "INV-2", "PV-2026-04-02",
            "胶垫", "SP-2", 5m, 1.0m, 1.0m, 0m, 10m, 44.25m, 5.75m, 50.00m, 0.13m);
        var supSplitB = new ReconcileSupplierRow(
            2, "PK-2", new DateOnly(2026, 4, 2), "INV-2", "PV-2026-04-02",
            "胶垫", "SP-2", 8m, 1.0m, 1.0m, 0m, 10m, 70.80m, 9.20m, 80.00m, 0.13m);

        ReconciliationResult splitRes = ReconciliationEngine.Reconcile([splitA, splitB], [supSplitA, supSplitB], 0m);
        Assert.Equal(2, splitRes.MatchedCount);
        Assert.Equal(0, splitRes.DiscrepancyCount);
    }

    [Fact]
    public void FinanceMath_TryParseTaxRate_RejectsAmbiguousOneAndComma()
    {
        Assert.False(FinanceMath.TryParseTaxRate("1", out _));
        Assert.False(FinanceMath.TryParseTaxRate("1,5", out _));
        Assert.True(FinanceMath.TryParseTaxRate("1%", out decimal r1));
        Assert.Equal(0.01m, r1);
        Assert.True(FinanceMath.TryParseTaxRate("0.01", out decimal r2));
        Assert.Equal(0.01m, r2);
        Assert.True(FinanceMath.TryParseTaxRate("13％", out decimal r3));
        Assert.Equal(0.13m, r3);
    }

    [Fact]
    public void ReconciliationEngine_CoversFallbackMatching_WeightDeviationDiff_AndDuplicateInFile()
    {
        var internalRow = new ReconcileInternalRow(
            10, "PK-10", new DateOnly(2026, 7, 5), "PV-2026-07-001", "底座", "DZ-10",
            "PK-10|PV-2026-07-001|底座|DZ-10", 4m, 2.0m, 2.0m, 0m, 20m, 70.80m, 9.20m, 80.00m, 0.13m);

        // 1. 供应商缺 DocNo 走 FallbackKey（带 [降级匹配需复核]），且重量不一致报 WeightDiff
        var supFallbackWeightDiff = new ReconcileSupplierRow(
            1, null, new DateOnly(2026, 7, 5), null, "PV-2026-07-001",
            "底座", "DZ-10", 4m, 1.8m, 2.0m, -0.2m, 20m, 70.80m, 9.20m, 80.00m, 0.13m);
        ReconciliationResult resFallback = ReconciliationEngine.Reconcile([internalRow], [supFallbackWeightDiff], 0m);
        Assert.Single(resFallback.Lines);
        Assert.Equal(ReconcileMatchType.FallbackKey, resFallback.Lines[0].MatchType);
        Assert.Equal(ReconcileMatchStatus.WeightDiff, resFallback.Lines[0].MatchStatus);
        Assert.Contains("[降级匹配需复核]", resFallback.Lines[0].DiffSummary);

        // 2. 供应商文件内重复单行报 DuplicateInFile
        var supExact1 = new ReconcileSupplierRow(
            2, "PK-10", new DateOnly(2026, 7, 5), null, "PV-2026-07-001",
            "底座", "DZ-10", 4m, 2.0m, 2.0m, 0m, 20m, 70.80m, 9.20m, 80.00m, 0.13m);
        var supExact2 = supExact1 with { SourceRowNo = 3 };
        ReconciliationResult resDup = ReconciliationEngine.Reconcile([internalRow], [supExact1, supExact2], 0m);
        Assert.Contains(resDup.Lines, l => l.MatchStatus == ReconcileMatchStatus.DuplicateInFile);

        // 3. 偏差重量不符报 DeviationDiff
        var supDevDiff = supExact1 with { UnitWeightDeviation = -0.1m };
        ReconciliationResult resDev = ReconciliationEngine.Reconcile([internalRow], [supDevDiff], 0m);
        Assert.Equal(ReconcileMatchStatus.DeviationDiff, resDev.Lines[0].MatchStatus);
    }
}
