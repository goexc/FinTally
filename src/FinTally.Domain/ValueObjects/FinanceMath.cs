using System.Globalization;

namespace FinTally.Domain.ValueObjects;

/// <summary>
/// 财务级高精度十进制与定点整型换算工具。
/// 全链路禁止对金额/重量/单价/数量/税率执行二进制浮点算术；
/// 金额与业务度量（重量/单价/数量/偏差）统一按中国会计标准四舍五入（AwayFromZero）保留 2 位小数；
/// 数据库兼容沿用 64 位定点放大整型存储（金额列 ×10^4、度量与税率列 ×10^6），税率保留 6 位小数精度（如 13% = 0.13、1.5% = 0.015）。
/// </summary>
public static class FinanceMath
{
    public const int AmountDecimals = 2;
    public const int MetricDecimals = 2;
    public const int TaxRateDecimals = 6;
    public const long Scale4 = 10_000L;
    public const long Scale6 = 1_000_000L;
    private const decimal Scale4Decimal = 10_000m;
    private const decimal Scale6Decimal = 1_000_000m;

    /// <summary>标准四舍五入保留 2 位小数（金额精度）。</summary>
    public static decimal RoundAmount(decimal value) =>
        Math.Round(value, AmountDecimals, MidpointRounding.AwayFromZero);

    /// <summary>标准四舍五入保留 2 位小数（重量/单价/数量/偏差等业务度量精度）。</summary>
    public static decimal RoundMetric(decimal value) =>
        Math.Round(value, MetricDecimals, MidpointRounding.AwayFromZero);

    /// <summary>标准四舍五入保留 6 位小数（税率比例精度，防止 1.5% / 13.5% 等非整数百分比失真）。</summary>
    public static decimal RoundTaxRate(decimal value) =>
        Math.Round(value, TaxRateDecimals, MidpointRounding.AwayFromZero);

    /// <summary>将金额按 2 位小数归整并转换为数据库定点整型（×10^4），开启溢出检查。</summary>
    public static long ToScaled4(decimal value)
    {
        decimal rounded = RoundAmount(value);
        return checked((long)decimal.Truncate(rounded * Scale4Decimal));
    }

    /// <summary>从数据库定点整型（×10^4）还原为精确 decimal。</summary>
    public static decimal FromScaled4(long scaled) => scaled / Scale4Decimal;

    public static long? ToScaled4Nullable(decimal? value) =>
        value.HasValue ? ToScaled4(value.Value) : null;

    public static decimal? FromScaled4Nullable(long? scaled) =>
        scaled.HasValue ? FromScaled4(scaled.Value) : null;

    /// <summary>将重量/数量/单价等业务度量按 2 位小数归整并转换为数据库定点整型（×10^6），开启溢出检查。</summary>
    public static long ToScaled6(decimal value)
    {
        decimal rounded = RoundMetric(value);
        return checked((long)decimal.Truncate(rounded * Scale6Decimal));
    }

    /// <summary>将税率比例保留 6 位小数并转换为数据库定点整型（×10^6），开启溢出检查。</summary>
    public static long ToScaled6TaxRate(decimal value)
    {
        decimal rounded = RoundTaxRate(value);
        return checked((long)decimal.Truncate(rounded * Scale6Decimal));
    }

    public static long? ToScaled6TaxRateNullable(decimal? value) =>
        value.HasValue ? ToScaled6TaxRate(value.Value) : null;

    /// <summary>从数据库定点整型（×10^6）还原为精确 decimal。</summary>
    public static decimal FromScaled6(long scaled) => scaled / Scale6Decimal;

    public static long? ToScaled6Nullable(decimal? value) =>
        value.HasValue ? ToScaled6(value.Value) : null;

    public static decimal? FromScaled6Nullable(long? scaled) =>
        scaled.HasValue ? FromScaled6(scaled.Value) : null;

    /// <summary>
    /// 消除 Excel OpenXML IEEE 754 double 序列化尾数伪影（如 12.300000000000001 -> 12.3）。
    /// </summary>
    public static decimal NormalizeExcelDouble(double rawValue)
    {
        if (double.IsNaN(rawValue) || double.IsInfinity(rawValue))
        {
            throw new ArgumentOutOfRangeException(nameof(rawValue), "Excel 数值不能为 NaN 或无穷大。");
        }

        string cleaned = rawValue.ToString("G15", CultureInfo.InvariantCulture);
        return decimal.Parse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 尝试解析税率文本：支持 "13%"、"0.13"、"13" 等常见格式，返回小数形式（如 0.13m）。
    /// </summary>
    public static bool TryParseTaxRate(string? raw, out decimal taxRate)
    {
        taxRate = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim().Replace("％", "%");
        bool hasPercent = trimmed.EndsWith('%');
        if (hasPercent)
        {
            trimmed = trimmed[..^1].Trim();
        }

        if (!decimal.TryParse(trimmed, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal parsed))
        {
            return false;
        }

        if (parsed < 0m)
        {
            return false;
        }

        if (hasPercent)
        {
            if (parsed > 100m)
            {
                return false;
            }

            taxRate = RoundTaxRate(parsed / 100m);
            return true;
        }

        // 无百分号时，裸 "1" 存在 1%（小规模纳税人）与 100% 歧义，强制要求写明 "1%" 或 "0.01"
        if (parsed == 1m)
        {
            return false;
        }

        if (parsed > 1m && parsed <= 100m)
        {
            taxRate = RoundTaxRate(parsed / 100m);
            return true;
        }

        if (parsed < 1m)
        {
            taxRate = RoundTaxRate(parsed);
            return true;
        }

        return false;
    }

    /// <summary>去除小数尾部多余 0 的精确字符串表达（用于税率百分比与底层原始数值读取）。</summary>
    public static string FormatExact(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>最多 2 位小数格式化（去除尾部多余 0，用于重量、数量、单价、偏差等度量展示）。</summary>
    public static string FormatMetric(decimal value) =>
        RoundMetric(value).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>固定 2 位小数格式化（用于金额展示与核对）。</summary>
    public static string FormatAmount2(decimal value) =>
        RoundAmount(value).ToString("F2", CultureInfo.InvariantCulture);
}
