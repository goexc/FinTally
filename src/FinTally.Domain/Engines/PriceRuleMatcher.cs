using System.Globalization;
using FinTally.Domain.Entities;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Engines;

public sealed record PriceMatchResult(
    CalcStatus Status,
    MaterialPriceRule? MatchedRule,
    PriceMatchSource MatchSource,
    string MatchKey,
    bool IsPartialMonthCoverage,
    string? DiagnosticMessage,
    PricingMode? EffectivePricingMode = null);

/// <summary>
/// 物料价格区间匹配器：优先依据引用单号中的 YYYY-MM 匹配有效日期区间，缺失时回退至单据头日期。
/// 若采购明细行已由备注栏等规则确定计价方式（itemPricingMode），则优先以明细行计价方式为准。
/// </summary>
public static class PriceRuleMatcher
{
    public static PriceMatchResult Match(
        IReadOnlyList<MaterialPriceRule>? candidateRules,
        string? refDocNo,
        DateOnly docDate,
        decimal? deliveryWeight,
        PricingMode? itemPricingMode = null)
    {
        PriceMatchSource source;
        DateOnly windowStart;
        DateOnly windowEnd;
        string matchKey;

        if (RefDocMonthExtractor.TryExtract(refDocNo, out YearMonth ym))
        {
            source = PriceMatchSource.RefDocMonth;
            windowStart = ym.StartDate;
            windowEnd = ym.EndDate;
            matchKey = ym.ToIsoString();
        }
        else
        {
            source = PriceMatchSource.DocDate;
            windowStart = docDate;
            windowEnd = docDate;
            matchKey = docDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (candidateRules is null || candidateRules.Count == 0)
        {
            return new PriceMatchResult(
                CalcStatus.MissingMaterial,
                null,
                source,
                matchKey,
                false,
                "未找到对应供应商与规格型号的物料价格规则。");
        }

        var overlapping = new List<MaterialPriceRule>(2);
        foreach (MaterialPriceRule rule in candidateRules)
        {
            if (rule.IsVoided || rule.EffectiveFrom > rule.EffectiveTo)
            {
                continue;
            }

            if (rule.EffectiveFrom <= windowEnd && rule.EffectiveTo >= windowStart)
            {
                overlapping.Add(rule);
            }
        }

        if (overlapping.Count == 0)
        {
            return new PriceMatchResult(
                CalcStatus.NoValidPrice,
                null,
                source,
                matchKey,
                false,
                $"在周期 {matchKey} 内未找到生效的价格区间。");
        }

        if (overlapping.Count > 1)
        {
            return new PriceMatchResult(
                CalcStatus.ConflictPrice,
                null,
                source,
                matchKey,
                false,
                $"周期 {matchKey} 内命中 {overlapping.Count} 条价格区间（可能存在月中调价），请人工确认适用规则。");
        }

        MaterialPriceRule matched = overlapping[0];
        PricingMode effectiveMode = itemPricingMode ?? matched.PricingMode;
        bool isPartialMonth = source == PriceMatchSource.RefDocMonth
            && (matched.EffectiveFrom > windowStart || matched.EffectiveTo < windowEnd);

        // 计价模式冲突阻断（例如：采购单因空备注/非标准备注推断为「按件固定」，但匹配到的价格表规则为「公斤封顶（元/kg）」）
        if (itemPricingMode.HasValue && itemPricingMode.Value != matched.PricingMode)
        {
            return new PriceMatchResult(
                CalcStatus.PricingModeMismatch,
                matched,
                source,
                matchKey,
                isPartialMonth,
                $"计价模式不匹配：采购明细为「{itemPricingMode.Value.ToDisplayText()}」，但命中的价格规则（ID={matched.Id}）为「{matched.PricingMode.ToDisplayText()}」，已阻断核算，请核对备注栏单重或调整计价方式。",
                itemPricingMode.Value);
        }

        if (!matched.UnitPrice.HasValue)
        {
            return new PriceMatchResult(
                CalcStatus.MissingPrice,
                matched,
                source,
                matchKey,
                isPartialMonth,
                $"命中的价格规则（ID={matched.Id}）尚未填写批准单价。",
                effectiveMode);
        }

        if (effectiveMode == PricingMode.WeightCappedKg)
        {
            if (!deliveryWeight.HasValue || deliveryWeight.Value <= 0m)
            {
                return new PriceMatchResult(
                    CalcStatus.MissingWeight,
                    matched,
                    source,
                    matchKey,
                    isPartialMonth,
                    "该物料按公斤计价，但采购明细缺少大于 0 的送货重量。",
                    effectiveMode);
            }

            if (FinanceMath.RoundMetric(matched.DrawingWeight) <= 0m)
            {
                return new PriceMatchResult(
                    CalcStatus.MissingWeight,
                    matched,
                    source,
                    matchKey,
                    isPartialMonth,
                    "该物料按公斤计价，但对应物料主数据未维护大于 0 的图纸重量。",
                    effectiveMode);
            }
        }

        return new PriceMatchResult(
            CalcStatus.Calculated,
            matched,
            source,
            matchKey,
            isPartialMonth,
            isPartialMonth ? $"价格区间仅覆盖 {matchKey} 的部分日期，建议复核。" : null,
            effectiveMode);
    }
}
