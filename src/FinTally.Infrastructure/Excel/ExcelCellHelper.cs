using System.Globalization;
using ClosedXML.Excel;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

internal static class ExcelCellHelper
{
    private static readonly string[] SupportedDateFormats =
    [
        "yyyy-MM-dd",
        "yyyy/MM/dd",
        "yyyy-M-d",
        "yyyy/M/d",
        "M/d/yyyy",
        "MM/dd/yyyy",
        "yyyy.MM.dd",
        "yyyy.M.d",
        "yyyyMMdd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy/MM/dd HH:mm:ss",
        "M/d/yyyy H:mm:ss"
    ];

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
            XLDataType.DateTime => cell.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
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
            double serial = cell.GetDouble();
            if (serial is > 1.0 and < 2_958_466.0)
            {
                date = DateOnly.FromDateTime(DateTime.FromOADate(serial));
                return true;
            }

            return false;
        }

        string raw = TextNormalizer.NormalizeDisplay(cell.GetString());
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        if (DateOnly.TryParseExact(raw, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return true;
        }

        if (DateTime.TryParseExact(raw, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtExact))
        {
            date = DateOnly.FromDateTime(dtExact);
            return true;
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtFallback))
        {
            date = DateOnly.FromDateTime(dtFallback);
            return true;
        }

        return false;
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
