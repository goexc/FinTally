using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Tests;

public sealed class PricingCalculatorTests
{
    [Fact]
    public void WeightCapped_Overweight_CapsToDrawingWeight_AndDeviationIsZero()
    {
        // 设计文档场景 1：图重 2.500，送货重 2.620（超重），公斤价 10.55，数量 37，税率 13%
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 37m,
            DeliveryWeight: 2.620m,
            DrawingWeight: 2.500m,
            UnitPrice: 10.55m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.True(result.IsOverweightCapped);
        Assert.Equal(2.500m, result.BillableUnitWeight);
        Assert.Equal(0m, result.UnitWeightDeviation);
        Assert.Equal(26.375m, result.ComputedUnitPrice);
        Assert.Equal("26.375", result.ComputedUnitPriceExact);
        Assert.Equal(975.8750m, result.GrossAmount);
        Assert.Equal(863.6062m, result.NetAmount);
        Assert.Equal(112.2688m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void WeightCapped_Underweight_UnroundedUnitPrice_NegativeDeviation()
    {
        // 设计文档场景 2：图重 2.500，送货重 2.345（偏轻），公斤价 11.125，数量 100，税率 13%
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 100m,
            DeliveryWeight: 2.345m,
            DrawingWeight: 2.500m,
            UnitPrice: 11.125m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.False(result.IsOverweightCapped);
        Assert.Equal(2.345m, result.BillableUnitWeight);
        Assert.Equal(-0.155m, result.UnitWeightDeviation);
        Assert.Equal(26.088125m, result.ComputedUnitPrice);
        Assert.Equal("26.088125", result.ComputedUnitPriceExact);
        Assert.Equal(2608.8125m, result.GrossAmount);
        Assert.Equal(2308.6836m, result.NetAmount);
        Assert.Equal(300.1289m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void WeightCapped_EqualWeight_NotCapped_AndDeviationIsZero()
    {
        // 设计文档场景 3：图重 1.440，送货重 1.440，公斤价 10.00，数量 10，税率 13%
        var input = new PricingCalculationInput(
            PricingMode.WeightCappedKg,
            Quantity: 10m,
            DeliveryWeight: 1.440m,
            DrawingWeight: 1.440m,
            UnitPrice: 10.00m,
            TaxRate: 0.13m);

        PricingCalculationResult result = PricingCalculator.Calculate(input);

        Assert.False(result.IsOverweightCapped);
        Assert.Equal(1.440m, result.BillableUnitWeight);
        Assert.Equal(0m, result.UnitWeightDeviation);
        Assert.Equal(14.4m, result.ComputedUnitPrice);
        Assert.Equal(144.0000m, result.GrossAmount);
        Assert.Equal(127.4336m, result.NetAmount);
        Assert.Equal(16.5664m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void FixedUnitPrice_CalculatesCorrectly_WithNullDeviation()
    {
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
        Assert.Equal(617.2800m, result.GrossAmount);
        Assert.Equal(546.2655m, result.NetAmount);
        Assert.Equal(71.0145m, result.TaxAmount);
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

        Assert.Equal(-975.8750m, result.GrossAmount);
        Assert.Equal(-863.6062m, result.NetAmount);
        Assert.Equal(-112.2688m, result.TaxAmount);
        Assert.Equal(result.GrossAmount, result.NetAmount + result.TaxAmount);
    }

    [Fact]
    public void FinanceMath_UsesAwayFromZeroRounding_AndNormalizesExcelDoubleNoise()
    {
        // 验证非银行家舍入：0.00025 -> 0.0003（ToEven 会变成 0.0002）
        Assert.Equal(0.0003m, FinanceMath.RoundAmount(0.00025m));
        Assert.Equal(-0.0003m, FinanceMath.RoundAmount(-0.00025m));

        // 验证 Excel IEEE 754 double 尾数伪影清除
        Assert.Equal(12.3m, FinanceMath.NormalizeExcelDouble(12.300000000000001d));
        Assert.Equal(1.44m, FinanceMath.NormalizeExcelDouble(1.4400000000000002d));

        // 税率解析
        Assert.True(FinanceMath.TryParseTaxRate("13%", out decimal r1));
        Assert.Equal(0.13m, r1);
        Assert.True(FinanceMath.TryParseTaxRate("0.13", out decimal r2));
        Assert.Equal(0.13m, r2);
        Assert.True(FinanceMath.TryParseTaxRate("6％", out decimal r3));
        Assert.Equal(0.06m, r3);
        Assert.True(FinanceMath.TryParseTaxRate("13", out decimal r4));
        Assert.Equal(0.13m, r4);
        Assert.False(FinanceMath.TryParseTaxRate("-5%", out _));
        Assert.False(FinanceMath.TryParseTaxRate("120%", out _));

        // 定点放大整型精确互转
        long s4 = FinanceMath.ToScaled4(147696.0125m);
        Assert.Equal(1476960125L, s4);
        Assert.Equal(147696.0125m, FinanceMath.FromScaled4(s4));
    }

    [Fact]
    public void Invariants_HoldAcrossThousandRandomizedWeightCappedCases()
    {
        var rng = new Random(20261220);
        for (int i = 0; i < 1000; i++)
        {
            decimal drawing = Math.Round((decimal)(rng.NextDouble() * 20.0 + 0.05), 3);
            decimal delivery = Math.Round((decimal)(rng.NextDouble() * 25.0), 3);
            decimal price = Math.Round((decimal)(rng.NextDouble() * 50.0 + 1.0), 4);
            decimal qty = rng.Next(-500, 5000);
            decimal taxRate = (i % 4) switch { 0 => 0.13m, 1 => 0.09m, 2 => 0.06m, _ => 0m };

            PricingCalculationResult res = PricingCalculator.Calculate(
                new PricingCalculationInput(PricingMode.WeightCappedKg, qty, delivery, drawing, price, taxRate));

            Assert.Equal(res.GrossAmount, res.NetAmount + res.TaxAmount);
            Assert.True(res.UnitWeightDeviation <= 0m, "单件偏差重量只能是负值或 0");
            if (delivery >= drawing)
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
