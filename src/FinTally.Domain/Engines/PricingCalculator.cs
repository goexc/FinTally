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
/// 1. 公斤封顶模式：计价单重 = min(送货重量, 图纸重量)；单件偏差重量 = 送货重量 &lt; 图纸重量 ? (送货重量 - 图纸重量) : 0（仅负值与 0，不记录总偏差）。
/// 2. 单件含税价 = 计价单重 × 含税公斤单价（中间不舍入，保留 128 位 decimal 全精度）。
/// 3. 价税合计 = Round(单件含税价 × 数量, 4, AwayFromZero)；金额(非税) = Round(价税合计 / (1 + 税率), 4, AwayFromZero)；税额 = 价税合计 - 非税金额。
/// </summary>
public static class PricingCalculator
{
    public static PricingCalculationResult Calculate(PricingCalculationInput input)
    {
        if (input.UnitPrice < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "含税单价不能为负数。");
        }

        if (input.TaxRate < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "税率不能为负数。");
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
        if (input.DrawingWeight <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "公斤封顶模式下，图纸重量必须大于 0。");
        }

        if (!input.DeliveryWeight.HasValue)
        {
            throw new ArgumentException("公斤封顶模式下，必须提供送货重量。", nameof(input));
        }

        decimal deliveryWeight = input.DeliveryWeight.Value;
        if (deliveryWeight < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "送货重量不能为负数。");
        }

        decimal drawingWeight = input.DrawingWeight;
        bool isOverweightCapped = deliveryWeight > drawingWeight;
        decimal billableUnitWeight = isOverweightCapped ? drawingWeight : deliveryWeight;

        // 单件偏差重量：仅保留负值与 0；当送货重量 >= 图纸重量时恒为 0
        decimal unitWeightDeviation = deliveryWeight < drawingWeight
            ? FinanceMath.RoundMetric(deliveryWeight - drawingWeight)
            : 0m;

        // 单件含税价中间不舍入，保留 128 位 decimal 全精度直接参与数量乘法
        decimal computedUnitPrice = billableUnitWeight * input.UnitPrice;

        (decimal grossAmount, decimal netAmount, decimal taxAmount) =
            ComputeTaxBreakdown(computedUnitPrice, input.Quantity, input.TaxRate);

        return new PricingCalculationResult(
            AppliedPricingMode: PricingMode.WeightCappedKg,
            AppliedDrawingWeight: drawingWeight,
            BillableUnitWeight: billableUnitWeight,
            UnitWeightDeviation: unitWeightDeviation,
            IsOverweightCapped: isOverweightCapped,
            AppliedUnitPrice: input.UnitPrice,
            ComputedUnitPrice: computedUnitPrice,
            ComputedUnitPriceExact: FinanceMath.FormatExact(computedUnitPrice),
            AppliedTaxRate: input.TaxRate,
            NetAmount: netAmount,
            TaxAmount: taxAmount,
            GrossAmount: grossAmount);
    }

    private static PricingCalculationResult CalculateFixedUnitPrice(PricingCalculationInput input)
    {
        decimal computedUnitPrice = input.UnitPrice;

        (decimal grossAmount, decimal netAmount, decimal taxAmount) =
            ComputeTaxBreakdown(computedUnitPrice, input.Quantity, input.TaxRate);

        return new PricingCalculationResult(
            AppliedPricingMode: PricingMode.FixedUnitPrice,
            AppliedDrawingWeight: input.DrawingWeight,
            BillableUnitWeight: 0m,
            UnitWeightDeviation: null,
            IsOverweightCapped: false,
            AppliedUnitPrice: input.UnitPrice,
            ComputedUnitPrice: computedUnitPrice,
            ComputedUnitPriceExact: FinanceMath.FormatExact(computedUnitPrice),
            AppliedTaxRate: input.TaxRate,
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
