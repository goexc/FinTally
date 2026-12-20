using System.Globalization;
using ClosedXML.Excel;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

internal static class ExcelCellHelper
{
    public const string IsoDateFormat = "yyyy-MM-dd";
    public const string ExcelDateNumberFormat = "yyyy-mm-dd";

    private static readonly string[] SupportedDateFormats =
    [
        "yyyy-MM-dd",
        "yyyy-M-d",
        "yyyy/MM/dd",
        "yyyy/M/d",
        "yyyy.MM.dd",
        "yyyy.M.d",
        "yyyy年MM月dd日",
        "yyyy年M月d日",
        "M/d/yyyy",
        "MM/dd/yyyy",
        "yyyyMMdd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-M-d H:mm:ss",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy/M/d H:mm:ss",
        "M/d/yyyy H:mm:ss",
        "MM/dd/yyyy HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss"
    ];

    public static string FormatIsoDate(DateOnly date) =>
        date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// 统一以 Excel 原生日期类型写入单元格，并设置显示格式为 yyyy-mm-dd（如 2026-01-01），
    /// 便于在 Excel 内按日期筛选与公式计算。
    /// </summary>
    public static void SetDateCell(IXLCell cell, DateOnly date)
    {
        if (date.Year >= 1900)
        {
            cell.Value = date.ToDateTime(TimeOnly.MinValue);
            cell.Style.NumberFormat.Format = ExcelDateNumberFormat;
        }
        else
        {
            cell.Style.NumberFormat.Format = "@";
            cell.Value = FormatIsoDate(date);
        }
    }

    /// <summary>
    /// 以共享读模式流式计算 SHA-256 并打开工作簿（消除旧版 byte[] 二次内存拷贝，降低大文件峰值内存）。
    /// </summary>
    public static (XLWorkbook Workbook, string FileSha256) OpenWorkbookReadOnly(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("指定的 Excel 文件不存在。", filePath);
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536);
        string sha256 = TextNormalizer.ComputeFileSha256Hex(fs);
        fs.Position = 0;

        // ClosedXML 构造期间会读取流，构造完成后释放 FileStream，避免长期占锁
        var workbook = new XLWorkbook(fs);
        return (workbook, sha256);
    }

    public static string ReadText(IXLCell cell)
    {
        if (cell.IsEmpty())
        {
            return string.Empty;
        }

        return cell.DataType switch
        {
            XLDataType.Text => cell.GetString().Trim(),
            XLDataType.Number => FinanceMath.FormatExact(FinanceMath.NormalizeExcelDouble(cell.GetDouble())),
            XLDataType.DateTime => cell.GetDateTime().ToString(IsoDateFormat, CultureInfo.InvariantCulture),
            XLDataType.Boolean => cell.GetBoolean() ? "是" : "否",
            _ => cell.GetFormattedString().Trim()
        };
    }

    public static string ReadNormalizedHeader(IXLCell cell) =>
        TextNormalizer.NormalizeDisplay(ReadText(cell));

    public static bool TryReadDecimal(IXLCell cell, out decimal value)
    {
        value = 0m;
        if (cell.IsEmpty())
        {
            return false;
        }

        if (cell.DataType == XLDataType.Number)
        {
            value = FinanceMath.NormalizeExcelDouble(cell.GetDouble());
            return true;
        }

        string raw = cell.GetString().Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        raw = raw.Replace(",", string.Empty)
            .Replace("¥", string.Empty)
            .Replace("￥", string.Empty)
            .Trim();

        return decimal.TryParse(raw, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryReadDateOnly(IXLCell cell, out DateOnly date)
    {
        date = default;
        if (cell.IsEmpty())
        {
            return false;
        }

        if (cell.DataType == XLDataType.DateTime)
        {
            date = DateOnly.FromDateTime(cell.GetDateTime());
            return true;
        }

        if (cell.DataType == XLDataType.Number)
        {
            return TryParseDateNumber(cell.GetDouble(), out date);
        }

        return TryParseDateString(cell.GetString(), out date);
    }

    public static bool TryParseDateObject(object? value, out DateOnly date)
    {
        date = default;
        if (value is null)
        {
            return false;
        }

        return value switch
        {
            DateOnly dOnly => SetOut(dOnly, out date),
            DateTime dt => SetOut(DateOnly.FromDateTime(dt), out date),
            DateTimeOffset dto => SetOut(DateOnly.FromDateTime(dto.DateTime), out date),
            double d => TryParseDateNumber(d, out date),
            float f => TryParseDateNumber(f, out date),
            decimal dec => TryParseDateNumber((double)dec, out date),
            int i => TryParseDateNumber(i, out date),
            long l => TryParseDateNumber(l, out date),
            _ => TryParseDateString(value.ToString(), out date)
        };
    }

    public static bool TryParseDateNumber(double rawNumber, out DateOnly date)
    {
        date = default;
        if (double.IsNaN(rawNumber) || double.IsInfinity(rawNumber))
        {
            return false;
        }

        if (rawNumber is >= 1.0 and < 2_958_466.0)
        {
            date = DateOnly.FromDateTime(DateTime.FromOADate(rawNumber));
            return true;
        }

        // 兼容将 8 位紧凑数字日期（如 20260101）存为数值型单元格的场景
        if (rawNumber is >= 19000101.0 and <= 99991231.0 && Math.Truncate(rawNumber) == rawNumber)
        {
            string digits = ((long)rawNumber).ToString(CultureInfo.InvariantCulture);
            if (DateOnly.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryParseDateString(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string normalized = TextNormalizer.NormalizeDisplay(raw);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        if (DateOnly.TryParseExact(normalized, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return true;
        }

        if (DateTime.TryParseExact(normalized, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtExact))
        {
            date = DateOnly.FromDateTime(dtExact);
            return true;
        }

        int sepIdx = normalized.IndexOfAny([' ', 'T']);
        if (sepIdx > 0)
        {
            string datePart = normalized[..sepIdx];
            if (DateOnly.TryParseExact(datePart, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                return true;
            }
        }

        if (DateTime.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtFallback))
        {
            date = DateOnly.FromDateTime(dtFallback);
            return true;
        }

        return false;
    }

    public static string? ReadNormalizedDateOrText(IXLCell cell)
    {
        if (cell.IsEmpty())
        {
            return null;
        }

        if (TryReadDateOnly(cell, out DateOnly parsed))
        {
            return FormatIsoDate(parsed);
        }

        string text = TextNormalizer.NormalizeDisplay(ReadText(cell));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    public static string? ReadNormalizedDateOrText(object? value, Func<object?, string> textFallback)
    {
        if (value is null)
        {
            return null;
        }

        if (TryParseDateObject(value, out DateOnly parsed))
        {
            return FormatIsoDate(parsed);
        }

        string text = TextNormalizer.NormalizeDisplay(textFallback(value));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool SetOut(DateOnly value, out DateOnly output)
    {
        output = value;
        return true;
    }

    public static bool TryReadTaxRate(IXLCell cell, out decimal taxRate)
    {
        taxRate = 0m;
        if (cell.IsEmpty())
        {
            return false;
        }

        if (cell.DataType == XLDataType.Number)
        {
            decimal num = FinanceMath.NormalizeExcelDouble(cell.GetDouble());
            if (num < 0m)
            {
                return false;
            }

            if (num <= 1m)
            {
                taxRate = num;
                return true;
            }

            if (num <= 100m)
            {
                taxRate = num / 100m;
                return true;
            }

            return false;
        }

        return FinanceMath.TryParseTaxRate(ReadText(cell), out taxRate);
    }

    private static readonly HashSet<string> KnownHeaderLabels = new(StringComparer.Ordinal)
    {
        "采购开单", "采购入库单", "审核", "已审核", "未审核",
        "日期", "单据日期", "单号", "单据号", "采购单号",
        "单据类型", "供应商", "供应商名称", "结算单位",
        "发票号", "发票号码", "价税合计",
        "制单人", "审核人", "摘要", "合计", "总计", "小计"
    };

    public static bool IsKnownHeaderLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string compact = TextNormalizer.NormalizeDisplay(text).Replace(" ", string.Empty);
        return KnownHeaderLabels.Contains(compact);
    }

    public static string FindAdjacentValue(IXLWorksheet ws, int row, int labelCol, int maxCol, int maxLookahead = 3)
    {
        IXLCell? cell = FindAdjacentCell(ws, row, labelCol, maxCol, maxLookahead);
        return cell is null ? string.Empty : ReadText(cell);
    }

    public static IXLCell? FindAdjacentCell(IXLWorksheet ws, int row, int labelCol, int maxCol, int maxLookahead = 3)
    {
        int upper = Math.Min(maxCol, labelCol + maxLookahead);
        for (int c = labelCol + 1; c <= upper; c++)
        {
            IXLCell cell = ws.Cell(row, c);
            if (!cell.IsEmpty())
            {
                string txt = ReadText(cell);
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    // P1-5：遇到右侧下一个已知表头标签时立即中止，杜绝空白字段越界误吞相邻标签！
                    if (IsKnownHeaderLabel(txt))
                    {
                        return null;
                    }

                    return cell;
                }
            }
        }

        return null;
    }
}
