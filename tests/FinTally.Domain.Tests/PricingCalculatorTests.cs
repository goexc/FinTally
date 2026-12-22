using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Tests;

public sealed class PricingCalculatorTests
{
    [Fact]
    public void WeightCapped_Overweight_CapsToDrawingWeight_AndDeviationIsZero()
    {
        // 场景 1：图重 2.50，送货重 2.62（超重），公斤价 10.55，数量 37，税率 13%
        // 单件含税价 = Round2(2.50 * 10.55 = 26.375) = 26.38；价税合计 = 26.38 * 37 = 976.06
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 37m,
            DeliveryWeight: 2.620m,
            DrawingWeight: 2.500m,
            UnitPrice: 10.55m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.True(result.IsOverweightCapped);
        Assert.Equal(2.50m, result.BillableUnitWeight);
        Assert.Equal(0m, result.UnitWeightDeviation);
        Assert.Equal(26.38m, result.ComputedUnitPrice);
        Assert.Equal("26.38", result.ComputedUnitPriceExact);
        Assert.Equal(976.06m, result.GrossAmount);
        Assert.Equal(863.77m, result.NetAmount);
        Assert.Equal(112.29m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void WeightCapped_Underweight_RoundedMetricsAndUnitPrice_NegativeDeviation()
    {
        // 场景 2：图重 2.50，送货重 2.345 -> 2.35（偏轻），公斤价 11.125 -> 11.13，数量 100，税率 13%
        // 单件含税价 = Round2(2.35 * 11.13 = 26.1555) = 26.16；价税合计 = 26.16 * 100 = 2616.00
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 100m,
            DeliveryWeight: 2.345m,
            DrawingWeight: 2.500m,
            UnitPrice: 11.125m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.False(result.IsOverweightCapped);
        Assert.Equal(2.35m, result.BillableUnitWeight);
        Assert.Equal(-0.15m, result.UnitWeightDeviation);
        Assert.Equal(11.13m, result.AppliedUnitPrice);
        Assert.Equal(26.16m, result.ComputedUnitPrice);
        Assert.Equal("26.16", result.ComputedUnitPriceExact);
        Assert.Equal(2616.00m, result.GrossAmount);
        Assert.Equal(2315.04m, result.NetAmount);
        Assert.Equal(300.96m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void WeightCapped_EqualWeight_NotCapped_AndDeviationIsZero()
    {
        // 场景 3：图重 1.44，送货重 1.44，公斤价 10.00，数量 10，税率 13%
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 10m,
            DeliveryWeight: 1.440m,
            DrawingWeight: 1.440m,
            UnitPrice: 10.00m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.False(result.IsOverweightCapped);
        Assert.Equal(1.44m, result.BillableUnitWeight);
        Assert.Equal(0m, result.UnitWeightDeviation);
        Assert.Equal(14.4m, result.ComputedUnitPrice);
        Assert.Equal("14.4", result.ComputedUnitPriceExact);
        Assert.Equal(144.00m, result.GrossAmount);
        Assert.Equal(127.43m, result.NetAmount);
        Assert.Equal(16.57m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void FixedUnitPrice_CalculatesCorrectly_WithNullDeviation()
    {
        // 按件固定含税单价 12.3456 -> 12.35，数量 50 -> 价税合计 617.50
        var input = new PricingCalculationInput(
            PricingMode.FixedUnitPrice,
            Quantity: 50m,
            DeliveryWeight: null,
            DrawingWeight: 0m,
            UnitPrice: 12.3456m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.Equal(PricingMode.FixedUnitPrice, result.AppliedPricingMode);
        Assert.Null(result.UnitWeightDeviation);
        Assert.False(result.IsOverweightCapped);
        Assert.Equal(12.35m, result.ComputedUnitPrice);
        Assert.Equal(617.50m, result.GrossAmount);
        Assert.Equal(546.46m, result.NetAmount);
        Assert.Equal(71.04m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void RedInkReturn_NegativeQuantity_MaintainsSymmetricRoundingAndIdentity()
    {
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: -37m,
            DeliveryWeight: 2.620m,
            DrawingWeight: 2.500m,
            UnitPrice: 10.55m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.Equal(-976.06m, result.GrossAmount);
        Assert.Equal(-863.77m, result.NetAmount);
        Assert.Equal(-112.29m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void FinanceMath_UsesAwayFromZeroRounding_AndNormalizesExcelDoubleNoise()
    {
        // 验证非银行家舍入（2 位标准四舍五入）：0.025 -> 0.03（ToEven 会变成 0.02）
        Assert.Equal(0.03m, FinanceMath.RoundAmount(0.025m));
        Assert.Equal(-0.03m, FinanceMath.RoundAmount(-0.025m));
        Assert.Equal(1.23m, FinanceMath.RoundMetric(1.225m));
        Assert.Equal(-1.23m, FinanceMath.RoundMetric(-1.225m));

        // 格式化输出校验
        Assert.Equal("12.30", FinanceMath.FormatAmount2(12.3m));
        Assert.Equal("12.3", FinanceMath.FormatMetric(12.30m));
        Assert.Equal("12", FinanceMath.FormatMetric(12.00m));

        // 验证 Excel IEEE 754 double 尾数伪影清除
        Assert.Equal(12.3m, FinanceMath.NormalizeExcelDouble(12.300000000000001d));
        Assert.Equal(1.44m, FinanceMath.NormalizeExcelDouble(1.4400000000000002d));

        // 税率解析与 6 位比例精度保留（1.5% / 13.5% 不被 2 位度量截断）
        Assert.True(FinanceMath.TryParseTaxRate("13%", out decimal r1));
        Assert.Equal(0.13m, r1);
        Assert.True(FinanceMath.TryParseTaxRate("0.13", out decimal r2));
        Assert.Equal(0.13m, r2);
        Assert.True(FinanceMath.TryParseTaxRate("6％", out decimal r3));
        Assert.Equal(0.06m, r3);
        Assert.True(FinanceMath.TryParseTaxRate("13", out decimal r4));
        Assert.Equal(0.13m, r4);
        Assert.True(FinanceMath.TryParseTaxRate("1.5%", out decimal r5));
        Assert.Equal(0.015m, r5);
        Assert.Equal(15_000L, FinanceMath.ToScaled6TaxRate(r5));
        Assert.Equal(0.015m, FinanceMath.FromScaled6(FinanceMath.ToScaled6TaxRate(r5)));
        Assert.False(FinanceMath.TryParseTaxRate("-5%", out _));
        Assert.False(FinanceMath.TryParseTaxRate("120%", out _));

        // 定点放大整型精确互转（2 位精度归整后按兼容缩放因子存储）
        long s4 = FinanceMath.ToScaled4(147696.015m);
        Assert.Equal(1476960200L, s4);
        Assert.Equal(147696.02m, FinanceMath.FromScaled4(s4));

        long s6 = FinanceMath.ToScaled6(2.345m);
        Assert.Equal(2_350_000L, s6);
        Assert.Equal(2.35m, FinanceMath.FromScaled6(s6));
    }

    [Fact]
    public void Invariants_HoldAcrossThousandRandomizedWeightCappedCases()
    {
        var rng = new Random(20261220);
        for (int i = 0; i < 1000; i++)
        {
            decimal drawing = Math.Round((decimal)(rng.NextDouble() * 20.0 + 0.05), 3, MidpointRounding.AwayFromZero);
            decimal delivery = Math.Round((decimal)(rng.NextDouble() * 25.0), 3, MidpointRounding.AwayFromZero);
            decimal price = Math.Round((decimal)(rng.NextDouble() * 50.0 + 1.0), 4, MidpointRounding.AwayFromZero);
            decimal qty = rng.Next(-500, 5000);
            decimal taxRate = (i % 4) switch { 0 => 0.13m, 1 => 0.09m, 2 => 0.06m, _ => 0m };

            PricingCalculationResult res = PricingCalculator.Calculate(
                new PricingCalculationInput(PricingMode.WeightCappedKg, qty, delivery, drawing, price, taxRate));

            Assert.Equal(res.GrossAmount, res.NetAmount + res.TaxAmount);
            Assert.Equal(FinanceMath.RoundAmount(res.GrossAmount), res.GrossAmount);
            Assert.Equal(FinanceMath.RoundAmount(res.NetAmount), res.NetAmount);
            Assert.Equal(FinanceMath.RoundAmount(res.TaxAmount), res.TaxAmount);
            Assert.Equal(FinanceMath.RoundMetric(res.ComputedUnitPrice), res.ComputedUnitPrice);
            Assert.True(res.UnitWeightDeviation <= 0m, "单件偏差重量只能是负值或 0");

            decimal roundedDelivery = FinanceMath.RoundMetric(delivery);
            decimal roundedDrawing = FinanceMath.RoundMetric(drawing);
            if (roundedDelivery >= roundedDrawing)
            {
                Assert.Equal(0m, res.UnitWeightDeviation);
            }
            else
            {
                Assert.True(res.UnitWeightDeviation < 0m);
            }
        }
    }
}
