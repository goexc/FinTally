using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Tests;

public sealed class MaterialPriceTrendBuilderTests
{
    [Fact]
    public void StepTransitions_AndGaps_AreDetectedAccurately_WithoutBridgingGap()
    {
        var rules = new List<MaterialPriceTrendRuleInput>
        {
            new(1, 10, "盛祥机械", PricingMode.WeightCappedKg, 2.0m, 10.0m, 0.13m,
                new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), false, "Q1", "SPEC-A"),
            // 紧贴 Q1（4月1日调价 + 图重不变）
            new(2, 10, "盛祥机械", PricingMode.WeightCappedKg, 2.0m, 11.0m, 0.13m,
                new DateOnly(2026, 4, 1), new DateOnly(2026, 5, 31), false, "Q2涨价", "SPEC-A"),
            // 与 Q2 之间存在 6月1日~6月30日 共 30 天断档，且 7月1日改为按件固定
            new(3, 10, "盛祥机械", PricingMode.FixedUnitPrice, 0m, 23.5m, 0.13m,
                new DateOnly(2026, 7, 1), new DateOnly(2026, 9, 30), false, "改按件", "SPEC-A")
        };

        MaterialPriceTrendModel model = MaterialPriceTrendBuilder.Build(
            rules,
            [],
            new MaterialPriceTrendBuildOptions(
                Metric: PriceTrendMetric.UnitGrossPrice,
                ReferenceToday: new DateOnly(2026, 8, 15)));

        SupplierPriceTrendSeries series = Assert.Single(model.Series);
        Assert.Equal(3, series.ActiveSegments.Count);
        Assert.Equal(20.0m, series.ActiveSegments[0].PlotPrice);
        Assert.Equal(22.0m, series.ActiveSegments[1].PlotPrice);
        Assert.Equal(23.5m, series.ActiveSegments[2].PlotPrice);

        // 仅 3/31 -> 4/1 产生 1 次相邻阶跃，断档处绝不连线
        PriceTrendStepTransition transition = Assert.Single(series.StepTransitions);
        Assert.Equal(new DateOnly(2026, 4, 1), transition.TransitionDate);
        Assert.Equal(20.0m, transition.FromPrice);
        Assert.Equal(22.0m, transition.ToPrice);
        Assert.Equal(2.0m, transition.PriceDelta);
        Assert.Equal(10.00m, transition.ChangeRatioPercent);
        Assert.False(transition.DrawingWeightChanged);
        Assert.False(transition.PricingModeChanged);

        // 6月整月断档 30 天
        PriceTrendGap gap = Assert.Single(series.Gaps);
        Assert.Equal(new DateOnly(2026, 6, 1), gap.GapFrom);
        Assert.Equal(new DateOnly(2026, 6, 30), gap.GapTo);
        Assert.Equal(30, gap.GapDays);
        Assert.Equal(1, model.Summary.GapCount);

        // 纯有限区间不强行拉伸到 ReferenceToday 之外
        Assert.Equal(new DateOnly(2026, 1, 1), model.DisplayFrom);
        Assert.Equal(new DateOnly(2026, 9, 30), model.DisplayTo);
    }

    [Fact]
    public void ThreeMetrics_UnitGross_UnitNet_RawKgGross_ComputeExactDecimalPrices_AndScatterRules()
    {
        // 供应商A：公斤封顶，图重 1.5kg，含税公斤价 14.0 元，税率 13% -> 单件含税 21.00，单件未税 Round6(21/1.13)=18.584071
        // 供应商B：按件固定，含税单价 20.5 元，税率 3% -> 单件含税 20.50（含税更便宜），单件未税 Round6(20.5/1.03)=19.902913（未税更贵！）
        var rules = new List<MaterialPriceTrendRuleInput>
        {
            new(1, 1, "A厂(13%)", PricingMode.WeightCappedKg, 1.5m, 14.0m, 0.13m,
                new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), false, null, "S1"),
            new(2, 2, "B厂(3%)", PricingMode.FixedUnitPrice, 0m, 20.5m, 0.03m,
                new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), false, null, "S1")
        };

        var settlements = new List<MaterialPriceTrendSettlementInput>
        {
            // A厂送货偏轻（1.4kg < 1.5kg）：实算单件含税 1.4*14 = 19.60
            new(101, 1, "A厂(13%)", "CG-001", new DateOnly(2026, 3, 10), "2026-03", "2026-03",
                1, PriceMatchSource.RefDocMonth, PricingMode.WeightCappedKg,
                10m, 1.4m, 1.5m, 1.4m, -0.1m, false, 14.0m, 19.6m, 0.13m, 196.0000m, false),
            // A厂送货超重（1.65kg > 1.5kg）：封顶单件含税 1.5*14 = 21.00
            new(102, 1, "A厂(13%)", "CG-002", new DateOnly(2026, 4, 10), "2026-04", "2026-04",
                1, PriceMatchSource.RefDocMonth, PricingMode.WeightCappedKg,
                10m, 1.65m, 1.5m, 1.5m, 0m, true, 14.0m, 21.0m, 0.13m, 210.0000m, true),
            // B厂按件固定
            new(103, 2, "B厂(3%)", "CG-003", new DateOnly(2026, 4, 15), "2026-04", "2026-04",
                2, PriceMatchSource.RefDocMonth, PricingMode.FixedUnitPrice,
                5m, null, 0m, 0m, null, false, 20.5m, 20.5m, 0.03m, 102.5000m, false)
        };

        DateOnly today = new(2026, 6, 1);

        // 1. 单件基准含税价：B厂(20.5) < A厂(21.0)，且包含 3 笔散点
        MaterialPriceTrendModel grossModel = MaterialPriceTrendBuilder.Build(
            rules, settlements, new MaterialPriceTrendBuildOptions(PriceTrendMetric.UnitGrossPrice, ReferenceToday: today));

        Assert.Equal("B厂(3%)", grossModel.Summary.CurrentLowestSupplierName);
        Assert.Equal(20.5m, grossModel.Summary.CurrentLowestPrice);
        Assert.True(grossModel.Summary.IsCurrentPriceAsOfToday);
        Assert.Equal(3, grossModel.Summary.SettlementPointCount);
        Assert.Equal(1, grossModel.Summary.UnderweightSettlementCount);
        Assert.Equal(1, grossModel.Summary.OverweightCappedSettlementCount);
        Assert.Null(grossModel.Summary.ScatterHiddenReason);

        SupplierPriceTrendSeries aGrossSeries = grossModel.Series.Single(s => s.SupplierId == 1);
        PriceTrendSettlementPoint underPt = aGrossSeries.SettlementPoints.Single(p => p.PurchaseItemId == 101);
        Assert.Equal(SettlementDeviationKind.UnderweightDiscount, underPt.DeviationKind);
        Assert.Equal(19.6m, underPt.PlotPrice);
        Assert.Equal(-1.4m, underPt.DeltaFromBaseline);

        PriceTrendSettlementPoint overPt = aGrossSeries.SettlementPoints.Single(p => p.PurchaseItemId == 102);
        Assert.Equal(SettlementDeviationKind.OverweightCapped, overPt.DeviationKind);
        Assert.Equal(21.0m, overPt.PlotPrice);
        Assert.Equal(0m, overPt.DeltaFromBaseline);

        // 2. 单件基准未税价：A厂(18.584071) < B厂(19.902913)，最低价供应商反转！
        MaterialPriceTrendModel netModel = MaterialPriceTrendBuilder.Build(
            rules, settlements, new MaterialPriceTrendBuildOptions(PriceTrendMetric.UnitNetPrice, ReferenceToday: today));

        Assert.Equal("A厂(13%)", netModel.Summary.CurrentLowestSupplierName);
        Assert.Equal(FinanceMath.RoundMetric(21.0m / 1.13m), netModel.Summary.CurrentLowestPrice);
        SupplierPriceTrendSeries aNetSeries = netModel.Series.Single(s => s.SupplierId == 1);
        PriceTrendSettlementPoint underNetPt = aNetSeries.SettlementPoints.Single(p => p.PurchaseItemId == 101);
        Assert.Equal(FinanceMath.RoundMetric(19.6m / 1.13m), underNetPt.PlotPrice);

        // 3. 原始公斤含税价：仅展示 A厂 14.0 元/kg，省略 B厂按件规则并隐藏结算散点
        MaterialPriceTrendModel kgModel = MaterialPriceTrendBuilder.Build(
            rules, settlements, new MaterialPriceTrendBuildOptions(PriceTrendMetric.RawKgGrossPrice, ReferenceToday: today));

        SupplierPriceTrendSeries kgSeries = Assert.Single(kgModel.Series);
        Assert.Equal(1, kgSeries.SupplierId);
        Assert.Equal(14.0m, Assert.Single(kgSeries.ActiveSegments).PlotPrice);
        Assert.Empty(kgSeries.SettlementPoints);
        Assert.Equal(0, kgModel.Summary.SettlementPointCount);
        Assert.Equal(1, kgModel.Summary.ExcludedFixedModeRuleCount);
        Assert.NotNull(kgModel.Summary.MetricAdvisoryNote);
        Assert.NotNull(kgModel.Summary.ScatterHiddenReason);
    }

    [Fact]
    public void OpenEndedDate9999_IsClampedToDisplayWindow_AndPendingPriceNeverPlotsAtZero()
    {
        var rules = new List<MaterialPriceTrendRuleInput>
        {
            new(1, 10, "长协供应商", PricingMode.FixedUnitPrice, 0m, 18.5m, 0.13m,
                new DateOnly(2026, 2, 1), new DateOnly(9999, 12, 31), false, "长期有效", "SPEC-OPEN"),
            new(2, 20, "待批供应商", PricingMode.FixedUnitPrice, 0m, null, 0.13m,
                new DateOnly(2026, 3, 1), new DateOnly(2026, 12, 31), false, "审核中", "SPEC-OPEN")
        };

        DateOnly today = new(2026, 10, 1);
        MaterialPriceTrendModel model = MaterialPriceTrendBuilder.Build(
            rules, [], new MaterialPriceTrendBuildOptions(ReferenceToday: today));

        // 绝不能把 X 轴拉到 9999 年
        Assert.True(model.DisplayTo < new DateOnly(2030, 1, 1));
        Assert.Equal(new DateOnly(2026, 12, 31), model.DisplayTo);

        SupplierPriceTrendSeries openSeries = model.Series.Single(s => s.SupplierId == 10);
        PriceTrendSegment openSeg = Assert.Single(openSeries.ActiveSegments);
        Assert.True(openSeg.IsOpenEnded);
        Assert.True(openSeg.ExtendsBeyondWindow);
        Assert.Equal(model.DisplayTo, openSeg.ClampedTo);

        // 待批价格必须隔离至 PendingBands，不可污染 MinPrice 为 0
        SupplierPriceTrendSeries pendingSeries = model.Series.Single(s => s.SupplierId == 20);
        Assert.Empty(pendingSeries.ActiveSegments);
        Assert.Single(pendingSeries.PendingBands);
        Assert.Equal(18.5m, model.MinPrice);
        Assert.Equal(18.5m, model.MaxPrice);
        Assert.Equal(1, model.Summary.PendingRuleCount);
    }

    [Fact]
    public void VoidedRules_AreHiddenByDefault_AndOverlayedWithoutAffectingActiveTransitions()
    {
        var rules = new List<MaterialPriceTrendRuleInput>
        {
            new(1, 10, "盛祥机械", PricingMode.FixedUnitPrice, 0m, 10.0m, 0.13m,
                new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), false, null, "S-V"),
            new(2, 10, "盛祥机械", PricingMode.FixedUnitPrice, 0m, 99.0m, 0.13m,
                new DateOnly(2026, 3, 1), new DateOnly(2026, 4, 30), true, "录错作废", "S-V")
        };

        MaterialPriceTrendModel withoutVoided = MaterialPriceTrendBuilder.Build(
            rules, [], new MaterialPriceTrendBuildOptions(IncludeVoided: false));
        Assert.Empty(Assert.Single(withoutVoided.Series).VoidedSegments);
        Assert.Equal(10.0m, withoutVoided.MaxPrice);

        MaterialPriceTrendModel withVoided = MaterialPriceTrendBuilder.Build(
            rules, [], new MaterialPriceTrendBuildOptions(IncludeVoided: true));
        SupplierPriceTrendSeries s = Assert.Single(withVoided.Series);
        Assert.Single(s.ActiveSegments);
        Assert.Single(s.VoidedSegments);
        Assert.Equal(99.0m, withVoided.MaxPrice);
        // 统计历史最高有效报价仍基于有效规则，不被作废价 99 元污染
        Assert.Equal(10.0m, withVoided.Summary.HistoricalMaxPrice);
    }

    [Fact]
    public void DrawingWeightChange_AtStepBoundary_SetsDrawingWeightChangedFlag()
    {
        var rules = new List<MaterialPriceTrendRuleInput>
        {
            new(1, 10, "盛祥机械", PricingMode.WeightCappedKg, 1.0m, 12.0m, 0.13m,
                new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), false, "旧图重", "S-W"),
            new(2, 10, "盛祥机械", PricingMode.WeightCappedKg, 1.2m, 12.0m, 0.13m,
                new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30), false, "改图增重", "S-W")
        };

        MaterialPriceTrendModel model = MaterialPriceTrendBuilder.Build(rules, []);
        PriceTrendStepTransition tr = Assert.Single(Assert.Single(model.Series).StepTransitions);

        Assert.True(tr.DrawingWeightChanged);
        Assert.False(tr.PricingModeChanged);
        Assert.Equal(12.0m, tr.FromPrice);
        Assert.Equal(14.4m, tr.ToPrice);
        Assert.Contains("图重变更", model.Summary.LatestChangeSummary);
    }
}
