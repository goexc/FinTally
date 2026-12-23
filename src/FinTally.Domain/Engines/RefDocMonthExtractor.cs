using System.Globalization;
using System.Text.RegularExpressions;
using FinTally.Domain.ValueObjects;

namespace FinTally.Domain.Engines;

public readonly record struct YearMonth(int Year, int Month) : IComparable<YearMonth>
{
    public DateOnly StartDate => new(Year, Month, 1);

    public DateOnly EndDate => new(Year, Month, DateTime.DaysInMonth(Year, Month));

    public string ToIsoString() => $"{Year:D4}-{Month:D2}";

    public int CompareTo(YearMonth other)
    {
        int yearCmp = Year.CompareTo(other.Year);
        return yearCmp != 0 ? yearCmp : Month.CompareTo(other.Month);
    }

    public override string ToString() => ToIsoString();
}

/// <summary>
/// 从引用单号（如 PV-2026-04-00161）中提取“年度-月份”字符串，用于定位物料价格有效区间。
/// </summary>
public static partial class RefDocMonthExtractor
{
    // 优先匹配标准单号前缀：如 PV-2026-04-00161 / RK-2026/02-001 / PV202604001
    [GeneratedRegex(@"^[A-Za-z]+[-_/]?(20\d{2})[-/_]?(0[1-9]|1[0-2])(?:[-/_]|$|\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedDocRegex();

    // 兜底匹配任意独立的 YYYY-MM、YYYY/MM 或 YYYY_MM
    [GeneratedRegex(@"(?<!\d)(20\d{2})[-/_](0[1-9]|1[0-2])(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex GenericYearMonthRegex();

    public static bool TryExtract(string? refDocNo, out YearMonth yearMonth)
    {
        yearMonth = default;
        if (string.IsNullOrWhiteSpace(refDocNo))
        {
            return false;
        }

        string trimmed = TextNormalizer.NormalizeDisplay(refDocNo);
        Match match = PrefixedDocRegex().Match(trimmed);
        if (!match.Success)
        {
            match = GenericYearMonthRegex().Match(trimmed);
        }

        if (!match.Success)
        {
            return false;
        }

        int year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (month is < 1 or > 12)
        {
            return false;
        }

        yearMonth = new YearMonth(year, month);
        return true;
    }
}
