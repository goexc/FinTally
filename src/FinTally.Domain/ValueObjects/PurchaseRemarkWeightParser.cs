using System.Globalization;
using System.Text.RegularExpressions;
using FinTally.Domain.Enums;

namespace FinTally.Domain.ValueObjects;

/// <summary>
/// 第三方采购开单「备注」栏的计价模式识别结果类别。
/// </summary>
public enum RemarkPricingKind
{
    /// <summary>备注为空：按数量计价（FixedUnitPrice）。</summary>
    Empty = 0,

    /// <summary>备注符合「1.2Kg/件」格式：提取单件送货重量，按公斤封顶计价（WeightCappedKg）。</summary>
    WeightPerUnit = 1,

    /// <summary>备注为其他非空格式（如“硅胶胶条”、“1.2kg”等）：导入预检必须高亮提示，默认按数量计价并允许人工确认/调整。</summary>
    UnrecognizedFormat = 2
}

public sealed record RemarkPricingParseResult(
    RemarkPricingKind Kind,
    PricingMode InferredPricingMode,
    decimal? ExtractedWeightKg,
    string? UnitText,
    string? WarningMessage);

/// <summary>
/// 第三方采购开单「备注」栏单重与计价方式解析器。
/// 规则：
/// 1. 备注匹配「&lt;正数&gt;Kg/&lt;单位&gt;」（大小写不敏感，自动归一化全半角与多余空格，如“1.2Kg/件”、“0.85 kg/个”）-> 按公斤计价并提取单重；
/// 2. 备注为空 -> 按数量计价；
/// 3. 备注为其他任意非空文本 -> 标记 UnrecognizedFormat 并生成预检提示信息（默认按数量计价）。
/// </summary>
public static partial class PurchaseRemarkWeightParser
{
    [GeneratedRegex(@"^(?<weight>\d+(?:\.\d+)?)\s*kg\s*/\s*(?<unit>[^\s/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeightPerUnitRegex();

    public static RemarkPricingParseResult Parse(string? rawRemark, string? itemUnit = null)
    {
        string normalized = TextNormalizer.NormalizeDisplay(rawRemark);
        if (string.IsNullOrEmpty(normalized))
        {
            return new RemarkPricingParseResult(
                Kind: RemarkPricingKind.Empty,
                InferredPricingMode: PricingMode.FixedUnitPrice,
                ExtractedWeightKg: null,
                UnitText: null,
                WarningMessage: null);
        }

        Match match = WeightPerUnitRegex().Match(normalized);
        if (match.Success
            && decimal.TryParse(match.Groups["weight"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal weightKg))
        {
            decimal roundedWeightKg = FinanceMath.RoundMetric(weightKg);
            if (weightKg <= 0m || roundedWeightKg <= 0m)
            {
                return new RemarkPricingParseResult(
                    Kind: RemarkPricingKind.UnrecognizedFormat,
                    InferredPricingMode: PricingMode.FixedUnitPrice,
                    ExtractedWeightKg: null,
                    UnitText: null,
                    WarningMessage: $"备注「{normalized}」中的单重数值必须大于 0（保留 2 位小数后需大于 0），暂按数量计价，请核对！");
            }

            string unitText = match.Groups["unit"].Value.Trim();
            string normalizedItemUnit = TextNormalizer.NormalizeDisplay(itemUnit);
            string? unitMismatchWarning = null;
            if (!string.IsNullOrEmpty(normalizedItemUnit)
                && !string.Equals(unitText, normalizedItemUnit, StringComparison.OrdinalIgnoreCase))
            {
                unitMismatchWarning =
                    $"备注「{normalized}」单位（{unitText}）与单据单位（{normalizedItemUnit}）不一致，已提取 {FinanceMath.FormatMetric(roundedWeightKg)} kg 按公斤计价，请核对。";
            }

            return new RemarkPricingParseResult(
                Kind: RemarkPricingKind.WeightPerUnit,
                InferredPricingMode: PricingMode.WeightCappedKg,
                ExtractedWeightKg: roundedWeightKg,
                UnitText: unitText,
                WarningMessage: unitMismatchWarning);
        }

        return new RemarkPricingParseResult(
            Kind: RemarkPricingKind.UnrecognizedFormat,
            InferredPricingMode: PricingMode.FixedUnitPrice,
            ExtractedWeightKg: null,
            UnitText: null,
            WarningMessage: $"备注「{normalized}」不是标准「如 1.2Kg/件」格式，默认按数量计价，请核对是否需调整计价方式。");
    }
}
