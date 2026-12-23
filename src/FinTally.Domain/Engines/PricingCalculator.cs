using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Engines;

public sealed record PricingCalculationInput(
    PricingMode PricingMode,
    decimal Quantity,
    decimal? DeliveryWeight,
    decimal DrawingWeight,
    decimal UnitPrice,
    decimal TaxRate);

public sealed record PricingCalculationResult(
    PricingMode AppliedPricingMode,
    decimal AppliedDrawingWeight,
    decimal BillableUnitWeight,
    decimal? UnitWeightDeviation,
    bool IsOverweightCapped,
    decimal AppliedUnitPrice,
    decimal ComputedUnitPrice,
    string ComputedUnitPriceExact,
    decimal AppliedTaxRate,
    decimal NetAmount,
    decimal TaxAmount,
    decimal GrossAmount);

/// <summary>
/// 财务核心计价与价税反算引擎。
/// 规则：
/// 1. 公斤封顶模式：重量、单价、数量统一按 2 位小数标准四舍五入（AwayFromZero）；计价单重 = min(送货重量, 图纸重量)；单件偏差重量 = 送货重量 &lt; 图纸重量 ? (送货重量 - 图纸重量) : 0（仅负值与 0，不记录总偏差）。
/// 2. 单件含税价 = Round(计价单重 × 含税公斤单价, 2, AwayFromZero)（按件固定模式取 2 位含税单价）。
/// 3. 价税合计 = Round(单件含税价 × 数量, 2, AwayFromZero)；金额(非税) = Round(价税合计 / (1 + 税率), 2, AwayFromZero)；税额 = 价税合计 - 非税金额。
/// </summary>
public static class PricingCalculator
{
    public static PricingCalculationResult Calculate(PricingCalculationInput input)
    {
        if (input.UnitPrice < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "含税单价不能为负数。");
        }

        if (input.TaxRate < 0m || input.TaxRate > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "税率需在 0 ~ 1 之间的小数比例（如 13% 请传入 0.13）。");
        }

        if (input.DrawingWeight < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "图纸重量不能为负数。");
        }

        return input.PricingMode switch
        {
            PricingMode.WeightCappedKg => CalculateWeightCapped(input),
            PricingMode.FixedUnitPrice => CalculateFixedUnitPrice(input),
            _ => throw new ArgumentOutOfRangeException(nameof(input), $"不支持的计价模式：{input.PricingMode}")
        };
    }

    private static PricingCalculationResult CalculateWeightCapped(PricingCalculationInput input)
    {
        decimal drawingWeight = FinanceMath.RoundMetric(input.DrawingWeight);
        if (input.DrawingWeight <= 0m || drawingWeight <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "公斤封顶模式下，图纸重量必须大于 0。");
        }

        if (!input.DeliveryWeight.HasValue)
        {
            throw new ArgumentException("公斤封顶模式下，必须提供送货重量。", nameof(input));
        }

        if (input.DeliveryWeight.Value < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "送货重量不能为负数。");
        }

        decimal deliveryWeight = FinanceMath.RoundMetric(input.DeliveryWeight.Value);
        decimal unitPrice = FinanceMath.RoundMetric(input.UnitPrice);
        decimal quantity = FinanceMath.RoundMetric(input.Quantity);
        decimal taxRate = FinanceMath.RoundTaxRate(input.TaxRate);

        bool isOverweightCapped = deliveryWeight > drawingWeight;
        decimal billableUnitWeight = isOverweightCapped ? drawingWeight : deliveryWeight;

        // 单件偏差重量：仅保留负值与 0；当送货重量 >= 图纸重量时恒为 0
        decimal unitWeightDeviation = deliveryWeight < drawingWeight
            ? FinanceMath.RoundMetric(deliveryWeight - drawingWeight)
            : 0m;

        // 单件含税价按 2 位小数标准四舍五入（AwayFromZero）
        decimal computedUnitPrice = FinanceMath.RoundMetric(billableUnitWeight * unitPrice);

        (decimal grossAmount, decimal netAmount, decimal taxAmount) =
            ComputeTaxBreakdown(computedUnitPrice, quantity, taxRate);

        return new PricingCalculationResult(
            AppliedPricingMode: PricingMode.WeightCappedKg,
            AppliedDrawingWeight: drawingWeight,
            BillableUnitWeight: billableUnitWeight,
            UnitWeightDeviation: unitWeightDeviation,
            IsOverweightCapped: isOverweightCapped,
            AppliedUnitPrice: unitPrice,
            ComputedUnitPrice: computedUnitPrice,
            ComputedUnitPriceExact: FinanceMath.FormatMetric(computedUnitPrice),
            AppliedTaxRate: taxRate,
            NetAmount: netAmount,
            TaxAmount: taxAmount,
            GrossAmount: grossAmount);
    }

    private static PricingCalculationResult CalculateFixedUnitPrice(PricingCalculationInput input)
    {
        decimal drawingWeight = FinanceMath.RoundMetric(input.DrawingWeight);
        decimal unitPrice = FinanceMath.RoundMetric(input.UnitPrice);
        decimal quantity = FinanceMath.RoundMetric(input.Quantity);
        decimal taxRate = FinanceMath.RoundTaxRate(input.TaxRate);
        decimal computedUnitPrice = unitPrice;

        (decimal grossAmount, decimal netAmount, decimal taxAmount) =
            ComputeTaxBreakdown(computedUnitPrice, quantity, taxRate);

        return new PricingCalculationResult(
            AppliedPricingMode: PricingMode.FixedUnitPrice,
            AppliedDrawingWeight: drawingWeight,
            BillableUnitWeight: 0m,
            UnitWeightDeviation: null,
            IsOverweightCapped: false,
            AppliedUnitPrice: unitPrice,
            ComputedUnitPrice: computedUnitPrice,
            ComputedUnitPriceExact: FinanceMath.FormatMetric(computedUnitPrice),
            AppliedTaxRate: taxRate,
            NetAmount: netAmount,
            TaxAmount: taxAmount,
            GrossAmount: grossAmount);
    }

    private static (decimal GrossAmount, decimal NetAmount, decimal TaxAmount) ComputeTaxBreakdown(
        decimal computedUnitPrice,
        decimal quantity,
        decimal taxRate)
    {
        decimal grossAmount = FinanceMath.RoundAmount(computedUnitPrice * quantity);
        decimal netAmount = taxRate == 0m
            ? grossAmount
            : FinanceMath.RoundAmount(grossAmount / (1m + taxRate));
        decimal taxAmount = grossAmount - netAmount;

        return (grossAmount, netAmount, taxAmount);
    }
}
