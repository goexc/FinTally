using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Engines;

public sealed record MaterialPriceTrendRuleInput(
    long RuleId,
    long SupplierId,
    string SupplierName,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal? UnitPrice,
    decimal TaxRate,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    bool IsVoided,
    string? PriceRemark,
    string? RawSpecText);

public sealed record MaterialPriceTrendSettlementInput(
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
    decimal AppliedTaxRate,
    decimal GrossAmount,
    bool IsLocked);

public sealed record MaterialPriceTrendBuildOptions(
    PriceTrendMetric Metric = PriceTrendMetric.UnitGrossPrice,
    bool IncludeVoided = false,
    bool IncludeSettlementScatter = true,
    DateOnly? WindowFrom = null,
    DateOnly? WindowTo = null,
    DateOnly? ReferenceToday = null);

public sealed record PriceTrendSegment(
    long RuleId,
    long SupplierId,
    string SupplierName,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal RawUnitPrice,
    decimal TaxRate,
    decimal BaselineUnitGrossPrice,
    decimal BaselineUnitNetPrice,
    decimal PlotPrice,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    DateOnly ClampedFrom,
    DateOnly ClampedTo,
    bool IsOpenEnded,
    bool ExtendsBeforeWindow,
    bool ExtendsBeyondWindow,
    bool IsVoided,
    string? PriceRemark,
    string? RawSpecText)
{
    public string PricingModeDisplay => PricingMode.ToDisplayText();
    public string PricingModeShort => PricingMode.ToShortDisplayText();
}

public sealed record PriceTrendStepTransition(
    long SupplierId,
    string SupplierName,
    long FromRuleId,
    long ToRuleId,
    DateOnly TransitionDate,
    decimal FromPrice,
    decimal ToPrice,
    decimal PriceDelta,
    decimal? ChangeRatioPercent,
    bool DrawingWeightChanged,
    bool PricingModeChanged);

public sealed record PriceTrendGap(
    long SupplierId,
    string SupplierName,
    DateOnly GapFrom,
    DateOnly GapTo,
    DateOnly ClampedFrom,
    DateOnly ClampedTo,
    int GapDays);

public sealed record PriceTrendPendingBand(
    long RuleId,
    long SupplierId,
    string SupplierName,
    PricingMode PricingMode,
    decimal DrawingWeight,
    decimal TaxRate,
    DateOnly EffectiveFrom,
    DateOnly EffectiveTo,
    DateOnly ClampedFrom,
    DateOnly ClampedTo,
    bool IsOpenEnded,
    string? PriceRemark);

public sealed record PriceTrendSettlementPoint(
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
    decimal UnitGrossPrice,
    decimal UnitNetPrice,
    decimal PlotPrice,
    decimal BaselinePlotPrice,
    decimal DeltaFromBaseline,
    decimal AppliedTaxRate,
    decimal GrossAmount,
    bool IsLocked,
    SettlementDeviationKind DeviationKind)
{
    public string DeviationKindDisplay => DeviationKind.ToDisplayText();
    public string PricingModeShort => AppliedPricingMode.ToShortDisplayText();
}

public sealed record SupplierPriceTrendSeries(
    long SupplierId,
    string SupplierName,
    int ColorIndex,
    IReadOnlyList<PriceTrendSegment> ActiveSegments,
    IReadOnlyList<PriceTrendSegment> VoidedSegments,
    IReadOnlyList<PriceTrendStepTransition> StepTransitions,
    IReadOnlyList<PriceTrendGap> Gaps,
    IReadOnlyList<PriceTrendPendingBand> PendingBands,
    IReadOnlyList<PriceTrendSettlementPoint> SettlementPoints)
{
    public bool HasAnyVisualData =>
        ActiveSegments.Count > 0
        || VoidedSegments.Count > 0
        || PendingBands.Count > 0
        || SettlementPoints.Count > 0;
}

public sealed record MaterialPriceTrendSummary(
    int ActiveSupplierCount,
    string? CurrentLowestSupplierName,
    decimal? CurrentLowestPrice,
    bool IsCurrentPriceAsOfToday,
    decimal? HistoricalMinPrice,
    string? HistoricalMinSupplierName,
    DateOnly? HistoricalMinDate,
    decimal? HistoricalMaxPrice,
    string? HistoricalMaxSupplierName,
    DateOnly? HistoricalMaxDate,
    string LatestChangeSummary,
    int GapCount,
    int PendingRuleCount,
    int SettlementPointCount,
    int UnderweightSettlementCount,
    int OverweightCappedSettlementCount,
    int ExcludedFixedModeRuleCount,
    string? MetricAdvisoryNote,
    string? ScatterHiddenReason);

public sealed record MaterialPriceTrendModel(
    PriceTrendMetric Metric,
    string UnitLabel,
    DateOnly DisplayFrom,
    DateOnly DisplayTo,
    DateOnly DataMinDate,
    DateOnly DataMaxDate,
    decimal MinPrice,
    decimal MaxPrice,
    bool HasPlottedPriceData,
    IReadOnlyList<SupplierPriceTrendSeries> Series,
    MaterialPriceTrendSummary Summary);

/// <summary>
/// 物料多维度价格走势纯领域构建引擎（全链路 128 位 decimal，零二进制浮点）：
/// 1. 将闭区间价格规则构建为「阶梯水平线段 + 调价垂直阶跃 + 断档留白」结构；
/// 2. 支持单件基准含税价、单件基准未税价、原始公斤含税价三种口径切换；
/// 3. 对 9999-12-31 开放式长期有效区间执行可视时间窗截断并保留长期有效标记；
/// 4. 隔离待批空价规则为底部提示带（绝不绘制为 0），支持可选叠加已作废规则与实际结算单件价散点。
/// </summary>
public static class MaterialPriceTrendBuilder
{
    public static readonly DateOnly OpenEndedThreshold = new(9000, 1, 1);
    private const int DefaultOpenEndedTailDays = 90;
    private const int SingleDayPaddingDays = 15;

    public static bool IsOpenEndedDate(DateOnly date) => date >= OpenEndedThreshold;

    public static MaterialPriceTrendModel Build(
        IReadOnlyList<MaterialPriceTrendRuleInput> rules,
        IReadOnlyList<MaterialPriceTrendSettlementInput> settlements,
        MaterialPriceTrendBuildOptions? options = null)
    {
        options ??= new MaterialPriceTrendBuildOptions();
        DateOnly today = options.ReferenceToday ?? DateOnly.FromDateTime(DateTime.Today);

        bool canShowScatter = options.IncludeSettlementScatter
            && options.Metric != PriceTrendMetric.RawKgGrossPrice;

        string? scatterHiddenReason = null;
        if (options.IncludeSettlementScatter && options.Metric == PriceTrendMetric.RawKgGrossPrice)
        {
            scatterHiddenReason = "原始公斤含税价口径下，实际核算应用的公斤价与规则阶梯线一致，已自动隐藏结算散点；切换至「单件基准含税价」或「单件基准未税价」可查看实际结算单件价散点。";
        }

        int excludedFixedCount = 0;
        var relevantRules = new List<MaterialPriceTrendRuleInput>(rules.Count);
        foreach (MaterialPriceTrendRuleInput rule in rules)
        {
            if (rule.EffectiveFrom > rule.EffectiveTo)
            {
                continue;
            }

            if (rule.IsVoided && !options.IncludeVoided)
            {
                continue;
            }

            if (options.Metric == PriceTrendMetric.RawKgGrossPrice
                && rule.PricingMode != PricingMode.WeightCappedKg)
            {
                if (!rule.IsVoided)
                {
                    excludedFixedCount++;
                }

                continue;
            }

            relevantRules.Add(rule);
        }

        string? metricAdvisory = null;
        if (options.Metric == PriceTrendMetric.RawKgGrossPrice && excludedFixedCount > 0)
        {
            metricAdvisory = $"当前口径仅展示按重量（公斤封顶）规则，已省略 {excludedFixedCount} 条按数量固定规则。";
        }

        IReadOnlyList<MaterialPriceTrendSettlementInput> activeSettlements = canShowScatter
            ? settlements
            : [];

        // 计算全局数据边界与自动显示时间窗
        (DateOnly dataMin, DateOnly dataMax, DateOnly autoFrom, DateOnly autoTo) =
            ComputeDateBounds(relevantRules, activeSettlements, today);

        DateOnly displayFrom = options.WindowFrom ?? autoFrom;
        DateOnly displayTo = options.WindowTo ?? autoTo;
        if (displayFrom > displayTo)
        {
            (displayFrom, displayTo) = (displayTo, displayFrom);
        }

        if (displayFrom == displayTo)
        {
            displayFrom = SafeAddDays(displayFrom, -SingleDayPaddingDays);
            displayTo = SafeAddDays(displayTo, SingleDayPaddingDays);
        }

        // 收集所有涉及的供应商（保持确定性按名称排序）
        var supplierNames = new Dictionary<long, string>();
        foreach (MaterialPriceTrendRuleInput r in relevantRules)
        {
            supplierNames.TryAdd(r.SupplierId, r.SupplierName);
        }

        foreach (MaterialPriceTrendSettlementInput s in activeSettlements)
        {
            supplierNames.TryAdd(s.SupplierId, s.SupplierName);
        }

        List<KeyValuePair<long, string>> orderedSuppliers = supplierNames
            .OrderBy(kv => kv.Value, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key)
            .ToList();

        var rulesBySupplier = relevantRules
            .GroupBy(r => r.SupplierId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var settlementsBySupplier = activeSettlements
            .GroupBy(s => s.SupplierId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var allSeries = new List<SupplierPriceTrendSeries>(orderedSuppliers.Count);
        var allVisibleActiveSegments = new List<PriceTrendSegment>();
        var allActiveRulesWithPlotPrice = new List<(MaterialPriceTrendRuleInput Rule, decimal PlotPrice)>();
        var allVisibleTransitions = new List<PriceTrendStepTransition>();

        decimal? minPrice = null;
        decimal? maxPrice = null;
        int totalGapCount = 0;
        int totalPendingCount = 0;
        int totalSettlementCount = 0;
        int underweightCount = 0;
        int overweightCount = 0;

        for (int idx = 0; idx < orderedSuppliers.Count; idx++)
        {
            long supId = orderedSuppliers[idx].Key;
            string supName = orderedSuppliers[idx].Value;

            List<MaterialPriceTrendRuleInput> supRules = rulesBySupplier.TryGetValue(supId, out List<MaterialPriceTrendRuleInput>? rl)
                ? rl
                : [];

            var activePricedRules = new List<(MaterialPriceTrendRuleInput Rule, decimal BaseGross, decimal BaseNet, decimal PlotPrice)>();
            var activeSegments = new List<PriceTrendSegment>();
            var voidedSegments = new List<PriceTrendSegment>();
            var pendingBands = new List<PriceTrendPendingBand>();
            var transitions = new List<PriceTrendStepTransition>();
            var gaps = new List<PriceTrendGap>();

            foreach (MaterialPriceTrendRuleInput r in supRules)
            {
                if (!r.UnitPrice.HasValue)
                {
                    if (!r.IsVoided)
                    {
                        if (TryClampInterval(r.EffectiveFrom, r.EffectiveTo, displayFrom, displayTo, out DateOnly pFrom, out DateOnly pTo))
                        {
                            totalPendingCount++;
                            pendingBands.Add(new PriceTrendPendingBand(
                                RuleId: r.RuleId,
                                SupplierId: r.SupplierId,
                                SupplierName: r.SupplierName,
                                PricingMode: r.PricingMode,
                                DrawingWeight: r.DrawingWeight,
                                TaxRate: r.TaxRate,
                                EffectiveFrom: r.EffectiveFrom,
                                EffectiveTo: r.EffectiveTo,
                                ClampedFrom: pFrom,
                                ClampedTo: pTo,
                                IsOpenEnded: IsOpenEndedDate(r.EffectiveTo),
                                PriceRemark: r.PriceRemark));
                        }
                    }

                    continue;
                }

                (decimal baseGross, decimal baseNet, decimal? plotPrice) = ComputeRulePrices(r, options.Metric);
                if (!plotPrice.HasValue)
                {
                    continue;
                }

                if (r.IsVoided)
                {
                    if (TryClampInterval(r.EffectiveFrom, r.EffectiveTo, displayFrom, displayTo, out DateOnly vFrom, out DateOnly vTo))
                    {
                        bool openEnded = IsOpenEndedDate(r.EffectiveTo);
                        var seg = new PriceTrendSegment(
                            RuleId: r.RuleId,
                            SupplierId: r.SupplierId,
                            SupplierName: r.SupplierName,
                            PricingMode: r.PricingMode,
                            DrawingWeight: r.DrawingWeight,
                            RawUnitPrice: r.UnitPrice.Value,
                            TaxRate: r.TaxRate,
                            BaselineUnitGrossPrice: baseGross,
                            BaselineUnitNetPrice: baseNet,
                            PlotPrice: plotPrice.Value,
                            EffectiveFrom: r.EffectiveFrom,
                            EffectiveTo: r.EffectiveTo,
                            ClampedFrom: vFrom,
                            ClampedTo: vTo,
                            IsOpenEnded: openEnded,
                            ExtendsBeforeWindow: r.EffectiveFrom < displayFrom,
                            ExtendsBeyondWindow: openEnded || r.EffectiveTo > displayTo,
                            IsVoided: true,
                            PriceRemark: r.PriceRemark,
                            RawSpecText: r.RawSpecText);

                        voidedSegments.Add(seg);
                        UpdateMinMax(plotPrice.Value, ref minPrice, ref maxPrice);
                    }
                }
                else
                {
                    activePricedRules.Add((r, baseGross, baseNet, plotPrice.Value));
                    allActiveRulesWithPlotPrice.Add((r, plotPrice.Value));
                }
            }

            activePricedRules.Sort((a, b) =>
            {
                int cmp = a.Rule.EffectiveFrom.CompareTo(b.Rule.EffectiveFrom);
                return cmp != 0 ? cmp : a.Rule.EffectiveTo.CompareTo(b.Rule.EffectiveTo);
            });

            voidedSegments.Sort((a, b) => a.EffectiveFrom.CompareTo(b.EffectiveFrom));
            pendingBands.Sort((a, b) => a.EffectiveFrom.CompareTo(b.EffectiveFrom));

            DateOnly? maxEffectiveTo = null;
            for (int i = 0; i < activePricedRules.Count; i++)
            {
                var curr = activePricedRules[i];
                bool openEnded = IsOpenEndedDate(curr.Rule.EffectiveTo);

                if (TryClampInterval(curr.Rule.EffectiveFrom, curr.Rule.EffectiveTo, displayFrom, displayTo, out DateOnly cFrom, out DateOnly cTo))
                {
                    var seg = new PriceTrendSegment(
                        RuleId: curr.Rule.RuleId,
                        SupplierId: curr.Rule.SupplierId,
                        SupplierName: curr.Rule.SupplierName,
                        PricingMode: curr.Rule.PricingMode,
                        DrawingWeight: curr.Rule.DrawingWeight,
                        RawUnitPrice: curr.Rule.UnitPrice!.Value,
                        TaxRate: curr.Rule.TaxRate,
                        BaselineUnitGrossPrice: curr.BaseGross,
                        BaselineUnitNetPrice: curr.BaseNet,
                        PlotPrice: curr.PlotPrice,
                        EffectiveFrom: curr.Rule.EffectiveFrom,
                        EffectiveTo: curr.Rule.EffectiveTo,
                        ClampedFrom: cFrom,
                        ClampedTo: cTo,
                        IsOpenEnded: openEnded,
                        ExtendsBeforeWindow: curr.Rule.EffectiveFrom < displayFrom,
                        ExtendsBeyondWindow: openEnded || curr.Rule.EffectiveTo > displayTo,
                        IsVoided: false,
                        PriceRemark: curr.Rule.PriceRemark,
                        RawSpecText: curr.Rule.RawSpecText);

                    activeSegments.Add(seg);
                    allVisibleActiveSegments.Add(seg);
                    UpdateMinMax(curr.PlotPrice, ref minPrice, ref maxPrice);
                }

                if (i == 0)
                {
                    maxEffectiveTo = curr.Rule.EffectiveTo;
                    continue;
                }

                var prev = activePricedRules[i - 1];
                DateOnly prevFarEnd = maxEffectiveTo ?? prev.Rule.EffectiveTo;
                if (curr.Rule.EffectiveTo > prevFarEnd)
                {
                    maxEffectiveTo = curr.Rule.EffectiveTo;
                }

                if (IsOpenEndedDate(prevFarEnd))
                {
                    continue;
                }

                DateOnly expectedNext = prevFarEnd.AddDays(1);
                if (expectedNext == curr.Rule.EffectiveFrom)
                {
                    // 相邻区间紧贴：记录垂直阶跃
                    decimal delta = FinanceMath.RoundMetric(curr.PlotPrice - prev.PlotPrice);
                    decimal? pct = prev.PlotPrice > 0m
                        ? Math.Round(delta / prev.PlotPrice * 100m, 2, MidpointRounding.AwayFromZero)
                        : null;
                    bool drawWChanged = prev.Rule.PricingMode == PricingMode.WeightCappedKg
                        && curr.Rule.PricingMode == PricingMode.WeightCappedKg
                        && prev.Rule.DrawingWeight != curr.Rule.DrawingWeight;
                    bool modeChanged = prev.Rule.PricingMode != curr.Rule.PricingMode;

                    if (curr.Rule.EffectiveFrom >= displayFrom && curr.Rule.EffectiveFrom <= displayTo)
                    {
                        var trans = new PriceTrendStepTransition(
                            SupplierId: supId,
                            SupplierName: supName,
                            FromRuleId: prev.Rule.RuleId,
                            ToRuleId: curr.Rule.RuleId,
                            TransitionDate: curr.Rule.EffectiveFrom,
                            FromPrice: prev.PlotPrice,
                            ToPrice: curr.PlotPrice,
                            PriceDelta: delta,
                            ChangeRatioPercent: pct,
                            DrawingWeightChanged: drawWChanged,
                            PricingModeChanged: modeChanged);

                        transitions.Add(trans);
                        allVisibleTransitions.Add(trans);
                    }
                }
                else if (expectedNext < curr.Rule.EffectiveFrom)
                {
                    // 价格断档（Gap）：不连线，记录断档区间
                    DateOnly gapFrom = expectedNext;
                    DateOnly gapTo = curr.Rule.EffectiveFrom.AddDays(-1);
                    if (TryClampInterval(gapFrom, gapTo, displayFrom, displayTo, out DateOnly cgFrom, out DateOnly cgTo))
                    {
                        int gapDays = gapTo.DayNumber - gapFrom.DayNumber + 1;
                        gaps.Add(new PriceTrendGap(supId, supName, gapFrom, gapTo, cgFrom, cgTo, gapDays));
                        totalGapCount++;
                    }
                }
            }

            // 构建历史实际采购结算单件价散点
            var scatterPoints = new List<PriceTrendSettlementPoint>();
            if (canShowScatter && settlementsBySupplier.TryGetValue(supId, out List<MaterialPriceTrendSettlementInput>? supSettlements))
            {
                foreach (MaterialPriceTrendSettlementInput s in supSettlements)
                {
                    if (s.DocDate < displayFrom || s.DocDate > displayTo)
                    {
                        continue;
                    }

                    decimal unitGross = FinanceMath.RoundMetric(s.ComputedUnitPrice);
                    decimal unitNet = s.AppliedTaxRate == 0m
                        ? unitGross
                        : FinanceMath.RoundMetric(unitGross / (1m + s.AppliedTaxRate));
                    decimal plotPrice = options.Metric == PriceTrendMetric.UnitGrossPrice
                        ? unitGross
                        : unitNet;

                    decimal baselineGross = s.AppliedPricingMode == PricingMode.WeightCappedKg
                        ? FinanceMath.RoundMetric(FinanceMath.RoundMetric(s.AppliedDrawingWeight) * FinanceMath.RoundMetric(s.AppliedUnitPrice))
                        : FinanceMath.RoundMetric(s.AppliedUnitPrice);
                    decimal baselineNet = s.AppliedTaxRate == 0m
                        ? baselineGross
                        : FinanceMath.RoundMetric(baselineGross / (1m + s.AppliedTaxRate));
                    decimal baselinePlot = options.Metric == PriceTrendMetric.UnitGrossPrice
                        ? baselineGross
                        : baselineNet;

                    SettlementDeviationKind devKind;
                    if (s.AppliedPricingMode == PricingMode.WeightCappedKg && s.IsOverweightCapped)
                    {
                        devKind = SettlementDeviationKind.OverweightCapped;
                        overweightCount++;
                    }
                    else if (s.AppliedPricingMode == PricingMode.WeightCappedKg
                             && s.UnitWeightDeviation.HasValue
                             && s.UnitWeightDeviation.Value < 0m)
                    {
                        devKind = SettlementDeviationKind.UnderweightDiscount;
                        underweightCount++;
                    }
                    else
                    {
                        devKind = SettlementDeviationKind.ExactBaseline;
                    }

                    scatterPoints.Add(new PriceTrendSettlementPoint(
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
                        UnitGrossPrice: unitGross,
                        UnitNetPrice: unitNet,
                        PlotPrice: plotPrice,
                        BaselinePlotPrice: baselinePlot,
                        DeltaFromBaseline: FinanceMath.RoundMetric(plotPrice - baselinePlot),
                        AppliedTaxRate: s.AppliedTaxRate,
                        GrossAmount: s.GrossAmount,
                        IsLocked: s.IsLocked,
                        DeviationKind: devKind));

                    totalSettlementCount++;
                    UpdateMinMax(plotPrice, ref minPrice, ref maxPrice);
                }

                scatterPoints.Sort((a, b) => a.DocDate.CompareTo(b.DocDate));
            }

            allSeries.Add(new SupplierPriceTrendSeries(
                SupplierId: supId,
                SupplierName: supName,
                ColorIndex: idx,
                ActiveSegments: activeSegments,
                VoidedSegments: voidedSegments,
                StepTransitions: transitions,
                Gaps: gaps,
                PendingBands: pendingBands,
                SettlementPoints: scatterPoints));
        }

        MaterialPriceTrendSummary summary = BuildSummary(
            allSeries,
            allVisibleActiveSegments,
            allActiveRulesWithPlotPrice,
            allVisibleTransitions,
            today,
            totalGapCount,
            totalPendingCount,
            totalSettlementCount,
            underweightCount,
            overweightCount,
            excludedFixedCount,
            metricAdvisory,
            scatterHiddenReason);

        bool hasPlottedPriceData = minPrice.HasValue && maxPrice.HasValue;

        return new MaterialPriceTrendModel(
            Metric: options.Metric,
            UnitLabel: options.Metric.ToUnitLabel(),
            DisplayFrom: displayFrom,
            DisplayTo: displayTo,
            DataMinDate: dataMin,
            DataMaxDate: dataMax,
            MinPrice: minPrice ?? 0m,
            MaxPrice: maxPrice ?? 0m,
            HasPlottedPriceData: hasPlottedPriceData,
            Series: allSeries,
            Summary: summary);
    }

    private static (decimal BaseGross, decimal BaseNet, decimal? PlotPrice) ComputeRulePrices(
        MaterialPriceTrendRuleInput rule,
        PriceTrendMetric metric)
    {
        decimal rawPrice = FinanceMath.RoundMetric(rule.UnitPrice!.Value);
        decimal baseGross = rule.PricingMode == PricingMode.WeightCappedKg
            ? FinanceMath.RoundMetric(FinanceMath.RoundMetric(rule.DrawingWeight) * rawPrice)
            : rawPrice;

        decimal baseNet = rule.TaxRate == 0m
            ? baseGross
            : FinanceMath.RoundMetric(baseGross / (1m + rule.TaxRate));

        decimal? plotPrice = metric switch
        {
            PriceTrendMetric.UnitGrossPrice => baseGross,
            PriceTrendMetric.UnitNetPrice => baseNet,
            PriceTrendMetric.RawKgGrossPrice => rule.PricingMode == PricingMode.WeightCappedKg ? rawPrice : null,
            _ => baseGross
        };

        return (baseGross, baseNet, plotPrice);
    }

    private static (DateOnly DataMin, DateOnly DataMax, DateOnly AutoFrom, DateOnly AutoTo) ComputeDateBounds(
        IReadOnlyList<MaterialPriceTrendRuleInput> rules,
        IReadOnlyList<MaterialPriceTrendSettlementInput> settlements,
        DateOnly today)
    {
        DateOnly? minDate = null;
        DateOnly? maxFiniteDate = null;
        DateOnly? latestOpenEndedStart = null;
        bool hasOpenEnded = false;

        foreach (MaterialPriceTrendRuleInput r in rules)
        {
            if (!minDate.HasValue || r.EffectiveFrom < minDate.Value)
            {
                minDate = r.EffectiveFrom;
            }

            if (IsOpenEndedDate(r.EffectiveTo))
            {
                hasOpenEnded = true;
                if (!latestOpenEndedStart.HasValue || r.EffectiveFrom > latestOpenEndedStart.Value)
                {
                    latestOpenEndedStart = r.EffectiveFrom;
                }

                if (!maxFiniteDate.HasValue || r.EffectiveFrom > maxFiniteDate.Value)
                {
                    maxFiniteDate = r.EffectiveFrom;
                }
            }
            else if (!maxFiniteDate.HasValue || r.EffectiveTo > maxFiniteDate.Value)
            {
                maxFiniteDate = r.EffectiveTo;
            }
        }

        foreach (MaterialPriceTrendSettlementInput s in settlements)
        {
            if (!minDate.HasValue || s.DocDate < minDate.Value)
            {
                minDate = s.DocDate;
            }

            if (!maxFiniteDate.HasValue || s.DocDate > maxFiniteDate.Value)
            {
                maxFiniteDate = s.DocDate;
            }
        }

        if (!minDate.HasValue)
        {
            DateOnly fallbackFrom = today.DayNumber > 183 ? today.AddMonths(-6) : DateOnly.MinValue;
            return (fallbackFrom, today, fallbackFrom, today);
        }

        DateOnly dataMin = minDate.Value;
        DateOnly autoTo = maxFiniteDate ?? dataMin;

        if (hasOpenEnded)
        {
            if (today > autoTo)
            {
                autoTo = today;
            }

            if (latestOpenEndedStart.HasValue)
            {
                DateOnly minTailEnd = SafeAddDays(latestOpenEndedStart.Value, DefaultOpenEndedTailDays);
                if (minTailEnd > autoTo)
                {
                    autoTo = minTailEnd;
                }
            }
        }

        DateOnly dataMax = autoTo;
        DateOnly autoFrom = dataMin;
        if (autoFrom == autoTo)
        {
            autoFrom = SafeAddDays(autoFrom, -SingleDayPaddingDays);
            autoTo = SafeAddDays(autoTo, SingleDayPaddingDays);
        }

        return (dataMin, dataMax, autoFrom, autoTo);
    }

    private static MaterialPriceTrendSummary BuildSummary(
        IReadOnlyList<SupplierPriceTrendSeries> series,
        IReadOnlyList<PriceTrendSegment> visibleActiveSegments,
        IReadOnlyList<(MaterialPriceTrendRuleInput Rule, decimal PlotPrice)> allActiveRules,
        IReadOnlyList<PriceTrendStepTransition> visibleTransitions,
        DateOnly today,
        int gapCount,
        int pendingCount,
        int settlementCount,
        int underweightCount,
        int overweightCount,
        int excludedFixedCount,
        string? metricAdvisory,
        string? scatterHiddenReason)
    {
        int activeSupplierCount = series.Count(s => s.ActiveSegments.Count > 0);

        // 当前最低价：优先查找今天有效的规则，其次回退各供应商最新有效规则
        string? currentLowestSupplier = null;
        decimal? currentLowestPrice = null;
        bool isAsOfToday = false;

        List<(MaterialPriceTrendRuleInput Rule, decimal PlotPrice)> effectiveToday = allActiveRules
            .Where(x => x.Rule.EffectiveFrom <= today && x.Rule.EffectiveTo >= today)
            .OrderBy(x => x.PlotPrice)
            .ThenBy(x => x.Rule.SupplierName, StringComparer.Ordinal)
            .ToList();

        if (effectiveToday.Count > 0)
        {
            currentLowestSupplier = effectiveToday[0].Rule.SupplierName;
            currentLowestPrice = effectiveToday[0].PlotPrice;
            isAsOfToday = true;
        }
        else if (allActiveRules.Count > 0)
        {
            var latestPerSupplier = allActiveRules
                .GroupBy(x => x.Rule.SupplierId)
                .Select(g => g
                    .OrderByDescending(x => x.Rule.EffectiveTo)
                    .ThenByDescending(x => x.Rule.EffectiveFrom)
                    .First())
                .OrderBy(x => x.PlotPrice)
                .ThenBy(x => x.Rule.SupplierName, StringComparer.Ordinal)
                .First();

            currentLowestSupplier = latestPerSupplier.Rule.SupplierName;
            currentLowestPrice = latestPerSupplier.PlotPrice;
            isAsOfToday = false;
        }

        // 区间最低/最高价（基于当前可视窗口内的有效线段）
        decimal? histMin = null;
        string? histMinSup = null;
        DateOnly? histMinDate = null;
        decimal? histMax = null;
        string? histMaxSup = null;
        DateOnly? histMaxDate = null;

        foreach (PriceTrendSegment seg in visibleActiveSegments)
        {
            if (!histMin.HasValue || seg.PlotPrice < histMin.Value)
            {
                histMin = seg.PlotPrice;
                histMinSup = seg.SupplierName;
                histMinDate = seg.EffectiveFrom;
            }

            if (!histMax.HasValue || seg.PlotPrice > histMax.Value)
            {
                histMax = seg.PlotPrice;
                histMaxSup = seg.SupplierName;
                histMaxDate = seg.EffectiveFrom;
            }
        }

        // 最近一次调价摘要
        string latestChangeSummary = "窗口内无调价记录";
        PriceTrendStepTransition? latestChange = visibleTransitions
            .OrderByDescending(t => t.TransitionDate)
            .ThenByDescending(t => Math.Abs(t.PriceDelta))
            .FirstOrDefault(t => t.PriceDelta != 0m)
            ?? visibleTransitions.OrderByDescending(t => t.TransitionDate).FirstOrDefault();

        if (latestChange is not null)
        {
            string sign = latestChange.PriceDelta > 0m ? "+" : string.Empty;
            string pctText = latestChange.ChangeRatioPercent.HasValue
                ? $" ({(latestChange.ChangeRatioPercent.Value > 0m ? "+" : string.Empty)}{latestChange.ChangeRatioPercent.Value:F2}%)"
                : string.Empty;
            string reasonTag = latestChange.PricingModeChanged
                ? " [切换计价方式]"
                : latestChange.DrawingWeightChanged
                    ? " [图重变更]"
                    : string.Empty;
            latestChangeSummary =
                $"{latestChange.SupplierName} {latestChange.TransitionDate:yyyy-MM-dd}：{sign}{FinanceMath.FormatMetric(latestChange.PriceDelta)}{pctText}{reasonTag}";
        }

        return new MaterialPriceTrendSummary(
            ActiveSupplierCount: activeSupplierCount,
            CurrentLowestSupplierName: currentLowestSupplier,
            CurrentLowestPrice: currentLowestPrice,
            IsCurrentPriceAsOfToday: isAsOfToday,
            HistoricalMinPrice: histMin,
            HistoricalMinSupplierName: histMinSup,
            HistoricalMinDate: histMinDate,
            HistoricalMaxPrice: histMax,
            HistoricalMaxSupplierName: histMaxSup,
            HistoricalMaxDate: histMaxDate,
            LatestChangeSummary: latestChangeSummary,
            GapCount: gapCount,
            PendingRuleCount: pendingCount,
            SettlementPointCount: settlementCount,
            UnderweightSettlementCount: underweightCount,
            OverweightCappedSettlementCount: overweightCount,
            ExcludedFixedModeRuleCount: excludedFixedCount,
            MetricAdvisoryNote: metricAdvisory,
            ScatterHiddenReason: scatterHiddenReason);
    }

    private static bool TryClampInterval(
        DateOnly from,
        DateOnly to,
        DateOnly windowFrom,
        DateOnly windowTo,
        out DateOnly clampedFrom,
        out DateOnly clampedTo)
    {
        clampedFrom = from < windowFrom ? windowFrom : from;
        clampedTo = to > windowTo ? windowTo : to;
        return clampedFrom <= clampedTo;
    }

    private static void UpdateMinMax(decimal value, ref decimal? min, ref decimal? max)
    {
        if (!min.HasValue || value < min.Value) min = value;
        if (!max.HasValue || value > max.Value) max = value;
    }

    private static DateOnly SafeAddDays(DateOnly date, int days)
    {
        int targetDayNumber = date.DayNumber + days;
        int minDayNumber = DateOnly.MinValue.DayNumber;
        int maxDayNumber = DateOnly.MaxValue.DayNumber;
        if (targetDayNumber < minDayNumber) return DateOnly.MinValue;
        if (targetDayNumber > maxDayNumber) return DateOnly.MaxValue;
        return DateOnly.FromDayNumber(targetDayNumber);
    }
}
