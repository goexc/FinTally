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
        XLCellValue safeVal = ReadCellValueSafe(cell);
        if (safeVal.IsBlank)
        {
            return string.Empty;
        }

        return safeVal.Type switch
        {
            XLDataType.Text => safeVal.GetText().Trim(),
            XLDataType.Number => double.IsFinite(safeVal.GetNumber())
                ? FinanceMath.FormatExact(FinanceMath.NormalizeExcelDouble(safeVal.GetNumber()))
                : string.Empty,
            XLDataType.DateTime => safeVal.GetDateTime().ToString(IsoDateFormat, CultureInfo.InvariantCulture),
            XLDataType.Boolean => safeVal.GetBoolean() ? "是" : "否",
            XLDataType.Error => string.Empty,
            _ => safeVal.ToString().Trim()
        };
    }

    private static XLCellValue ReadCellValueSafe(IXLCell cell)
    {
        if (cell.HasFormula)
        {
            try
            {
                XLCellValue cached = cell.CachedValue;
                if (!cached.IsBlank)
                {
                    return cached;
                }
            }
            catch
            {
                // 忽略异常缓存值并回退读取 Value
            }
        }

        try
        {
            return cell.Value;
        }
        catch
        {
            try
            {
                return cell.CachedValue;
            }
            catch
            {
                return Blank.Value;
            }
        }
    }

    public static bool IsFormulaOrValueError(IXLCell cell) =>
        ReadCellValueSafe(cell).IsError;

    public static string ReadNormalizedHeader(IXLCell cell) =>
        TextNormalizer.NormalizeDisplay(ReadText(cell));

    public static bool TryReadDecimal(IXLCell cell, out decimal value)
    {
        value = 0m;
        XLCellValue safeVal = ReadCellValueSafe(cell);
        if (safeVal.IsBlank)
        {
            return false;
        }

        if (safeVal.IsNumber)
        {
            double rawNum = safeVal.GetNumber();
            if (!double.IsFinite(rawNum))
            {
                return false;
            }

            value = FinanceMath.NormalizeExcelDouble(rawNum);
            return true;
        }

        if (!safeVal.IsText)
        {
            return false;
        }

        string raw = safeVal.GetText().Trim();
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
        XLCellValue safeVal = ReadCellValueSafe(cell);
        if (safeVal.IsBlank)
        {
            return false;
        }

        if (safeVal.IsDateTime)
        {
            date = DateOnly.FromDateTime(safeVal.GetDateTime());
            return true;
        }

        if (safeVal.IsNumber)
        {
            return TryParseDateNumber(safeVal.GetNumber(), out date);
        }

        if (!safeVal.IsText)
        {
            return false;
        }

        return TryParseDateString(safeVal.GetText(), out date);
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

        // 限制合理业务日期 Excel 序列号范围（1980-01-01 ~ 2099-12-31），防止误将年份 2026 或序号 1 解析成 1905/1899 年
        if (rawNumber is >= 29_221.0 and <= 73_050.0)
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

        // 仅允许包含明确「年-月-日」三段的文本日期回退解析，防止 "2026-01" 或 "10:30" 被错误补齐为 2026-01-01 或当天
        if (System.Text.RegularExpressions.Regex.IsMatch(normalized, @"\d{4}\s*[-/.年]\s*\d{1,2}\s*[-/.月]\s*\d{1,2}")
            && DateTime.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault | DateTimeStyles.RoundtripKind, out DateTime dtFallback)
            && dtFallback.Year >= 1900 && dtFallback.Year <= 2199)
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
        "审核",
        "日期", "单据日期", "单号", "单据号", "采购单号",
        "单据类型", "供应商", "供应商名称", "结算单位",
        "发票号", "发票号码", "价税合计",
        "制单人", "审核人", "摘要", "合计", "总计", "小计",
        "币别", "部门", "业务员", "付款方式"
    };

    public static bool IsKnownHeaderLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string compact = TextNormalizer.NormalizeDisplay(text).Replace(" ", string.Empty).TrimEnd(':', '：');
        return KnownHeaderLabels.Contains(compact);
    }

    public static string FindAdjacentValue(IXLWorksheet ws, int row, int labelCol, int maxCol, int maxLookahead = 3)
    {
        IXLCell? cell = FindAdjacentCell(ws, row, labelCol, maxCol, maxLookahead);
        return cell is null ? string.Empty : ReadText(cell);
    }

    public static IXLCell? FindAdjacentCell(IXLWorksheet ws, int row, int labelCol, int maxCol, int maxLookahead = 3)
    {
        IXLCell labelCell = ws.Cell(row, labelCol);
        int startCol = labelCell.IsMerged()
            ? labelCell.MergedRange().LastColumn().ColumnNumber() + 1
            : labelCol + 1;
        int upper = Math.Min(maxCol, startCol + maxLookahead - 1);
        for (int c = startCol; c <= upper; c++)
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

    /// <summary>
    /// 估算字符串在 Excel 单元格中的显示列宽（按全角中文/CJK 字符 2.15、宽 ASCII 1.15、常规字符 1.0 计权，
    /// 结合加粗系数与单元格留白，支持多行文本取最宽行）。
    /// </summary>
    public static double EstimateTextDisplayWidth(string? text, bool isBold = false, double horizontalPadding = 3.2)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        double maxLineWidth = 0;
        string[] lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (string line in lines)
        {
            double lineWidth = 0;
            foreach (char ch in line)
            {
                if (IsEastAsianWideChar(ch))
                {
                    lineWidth += 2.15;
                }
                else if (ch is (>= 'A' and <= 'Z') or '@' or '%' or '¥')
                {
                    lineWidth += 1.15;
                }
                else
                {
                    lineWidth += 1.0;
                }
            }

            if (lineWidth > maxLineWidth)
            {
                maxLineWidth = lineWidth;
            }
        }

        if (maxLineWidth <= 0)
        {
            return 0;
        }

        double scaled = isBold ? maxLineWidth * 1.08 : maxLineWidth;
        return scaled + horizontalPadding;
    }

    /// <summary>
    /// 结合各列业务语义最小列宽与单元格实际显示字符串长度，为工作表设置合理的列宽：
    /// 1. 保留各列针对典型业务数据的最小可用宽度（避免空列或短示例值导致模板过窄）；
    /// 2. 自动根据中英文表头、格式化数值、日期及合并表头内容向上扩展列宽，避免截断或出现 ###；
    /// 3. 通过最大列宽上限防止超长异常备注无限撑宽工作表。
    /// </summary>
    public static void ApplyAdaptiveColumnWidths(
        IXLWorksheet ws,
        IReadOnlyList<double> minWidths,
        IReadOnlyList<double> maxWidths,
        int maxSampleRows = 2000)
    {
        int colCount = minWidths.Count;
        if (colCount == 0)
        {
            return;
        }

        var widths = new double[colCount];
        for (int c = 0; c < colCount; c++)
        {
            widths[c] = minWidths[c];
        }

        IXLRange? used = ws.RangeUsed();
        if (used is not null)
        {
            int firstRow = used.FirstRow().RowNumber();
            int lastRow = Math.Min(used.LastRow().RowNumber(), firstRow + maxSampleRows - 1);

            for (int r = firstRow; r <= lastRow; r++)
            {
                for (int c = 1; c <= colCount; c++)
                {
                    IXLCell cell = ws.Cell(r, c);
                    if (cell.IsEmpty())
                    {
                        continue;
                    }

                    bool isBold = cell.Style.Font.Bold;
                    string displayText = GetDisplayTextForWidth(cell);
                    if (string.IsNullOrEmpty(displayText))
                    {
                        continue;
                    }

                    double required = RoundUpHalf(EstimateTextDisplayWidth(displayText, isBold));

                    if (cell.IsMerged())
                    {
                        IXLRange merged = cell.MergedRange();
                        if (!cell.Address.Equals(merged.FirstCell().Address))
                        {
                            continue;
                        }

                        int spanStart = Math.Max(1, merged.FirstColumn().ColumnNumber());
                        int spanEnd = Math.Min(colCount, merged.LastColumn().ColumnNumber());
                        int spanCols = spanEnd - spanStart + 1;

                        // 跨整表的居中大标题不用于撑宽明细列
                        if (spanCols >= colCount)
                        {
                            continue;
                        }

                        double spanCurrent = 0;
                        double spanRemainingCap = 0;
                        for (int sc = spanStart; sc <= spanEnd; sc++)
                        {
                            spanCurrent += widths[sc - 1];
                            spanRemainingCap += Math.Max(0, maxWidths[sc - 1] - widths[sc - 1]);
                        }

                        if (required > spanCurrent && spanRemainingCap > 0)
                        {
                            double needed = Math.Min(required - spanCurrent, spanRemainingCap);
                            for (int sc = spanStart; sc <= spanEnd; sc++)
                            {
                                double cap = Math.Max(0, maxWidths[sc - 1] - widths[sc - 1]);
                                if (cap <= 0) continue;
                                double add = needed * (cap / spanRemainingCap);
                                widths[sc - 1] = Math.Min(maxWidths[sc - 1], RoundUpHalf(widths[sc - 1] + add));
                            }
                        }
                    }
                    else
                    {
                        double clamped = Math.Min(maxWidths[c - 1], required);
                        if (clamped > widths[c - 1])
                        {
                            widths[c - 1] = clamped;
                        }
                    }
                }
            }
        }

        for (int c = 0; c < colCount; c++)
        {
            ws.Column(c + 1).Width = widths[c];
        }
    }

    private static string GetDisplayTextForWidth(IXLCell cell)
    {
        if (cell.IsEmpty())
        {
            return string.Empty;
        }

        return cell.DataType switch
        {
            XLDataType.DateTime => cell.GetDateTime().ToString(IsoDateFormat, CultureInfo.InvariantCulture),
            XLDataType.Number => FormatNumberForWidth(cell),
            XLDataType.Text => cell.GetString(),
            XLDataType.Boolean => cell.GetBoolean() ? "TRUE" : "FALSE",
            _ => cell.GetFormattedString(CultureInfo.InvariantCulture)
        };
    }

    private static string FormatNumberForWidth(IXLCell cell)
    {
        try
        {
            string formatted = cell.GetFormattedString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(formatted))
            {
                return formatted;
            }
        }
        catch
        {
            // 格式串无法由 ClosedXML 格式化时回退精确数值文本
        }

        return ReadText(cell);
    }

    private static bool IsEastAsianWideChar(char ch) =>
        ch is (>= '\u2E80' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF')
            or (>= '\uF900' and <= '\uFAFF')
            or (>= '\uFE10' and <= '\uFE6F')
            or (>= '\uFF00' and <= '\uFF60')
            or (>= '\uFFE0' and <= '\uFFE6')
            or (>= '\u3000' and <= '\u303F');

    private static double RoundUpHalf(double value) => Math.Ceiling(value * 2.0) / 2.0;
}
