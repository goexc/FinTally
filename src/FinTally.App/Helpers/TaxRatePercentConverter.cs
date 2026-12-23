using System.Globalization;
using System.Windows.Data;
using FinTally.Domain.ValueObjects;

namespace FinTally.App.Helpers;

/// <summary>
/// 税率小数比例精准百分比显示转换器（如 0.13m -> "13%"，0.015m -> "1.5%"，杜绝 P0 舍入失真）。
/// </summary>
public sealed class TaxRatePercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is decimal rate)
        {
            return $"{FinanceMath.FormatExact(rate * 100m)}%";
        }

        return string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string text && FinanceMath.TryParseTaxRate(text, out decimal parsed))
        {
            return parsed;
        }

        return Binding.DoNothing;
    }
}
