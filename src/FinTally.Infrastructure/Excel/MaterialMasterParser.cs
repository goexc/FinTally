using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;
using MiniExcelLibs;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 附件 2（财务物料主数据与价格区间表）脏数据容错解析器。
/// 适配特性：
/// 1. 自动按位置区分双同名「备注」列（J 列价格备注、M 列确认备注）；
/// 2. 压缩表头多余空格（如「供应商  是否同意」）；
/// 3. 兼容混合日期格式（M/D/YYYY、YYYY/MM/DD、Excel 序列号）；
/// 4. 自动识别规格型号中含「作废」的行标记为 IsVoided = true；
/// 5. 检测到「/中文附加说明」时给出人工确认提示；
/// 6. 严格读取新增「税率」列与可选「计价方式」列（默认公斤封顶）。
/// </summary>
public sealed partial class MaterialMasterParser : IMaterialMasterParser
{
    [GeneratedRegex(@"/[\u4e00-\u9fa5]", RegexOptions.CultureInvariant)]
    private static partial Regex SlashChineseNoteRegex();

    private const long StreamingFileSizeThresholdBytes = 512 * 1024; // >= 512 KB 启用 MiniExcel SAX 流式解析 (P1-12)

    public Task<ParsedMaterialWorkbook> ParseAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Exists && fileInfo.Length >= StreamingFileSizeThresholdBytes)
            {
                return ParseStreamingMiniExcel(filePath, ct);
            }

            return ParseInternal(filePath, ct);
        }, ct);
    }

    /// <summary>
    /// P1-12 大文件 SAX 流式解析通道（基于 MiniExcel XmlReader，恒定低内存读取数万行物料表）。
    /// </summary>
    internal static ParsedMaterialWorkbook ParseStreamingMiniExcel(string filePath, CancellationToken ct)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        string sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        fs.Position = 0;

        var rows = new List<ParsedMaterialPriceRow>();
        var warnings = new List<string>();
        bool hasTaxRateCol = false;
        bool hasPricingModeCol = false;

        int headerRow = -1;
        MaterialColumnMap? map = null;
        int rowNo = 0;

        foreach (object rawRow in fs.Query(useHeaderRow: false))
        {
            ct.ThrowIfCancellationRequested();
            rowNo++;

            if (rawRow is not IDictionary<string, object?> dict)
            {
                continue;
            }

            object?[] values = ExtractOrderedColumnValues(dict);

            if (headerRow < 0)
            {
                if (rowNo <= 10 && TryBuildHeaderMapFromValues(values, out MaterialColumnMap candidate))
                {
                    headerRow = rowNo;
                    map = candidate;
                    hasTaxRateCol = map.TaxRateCol > 0;
                    hasPricingModeCol = map.PricingModeCol > 0;
                    if (!hasTaxRateCol)
                    {
                        warnings.Add("【缺少必填列】物料表未包含「税率」列，请在表头新增「税率」列（如 13% 或 0.13）后重新导入。");
                    }
                }

                continue;
            }

            if (map is null)
            {
                break;
            }

            string supplier = TextNormalizer.NormalizeSupplierName(ReadObjText(GetCol(values, map.SupplierCol)));
            string matName = TextNormalizer.NormalizeDisplay(ReadObjText(GetCol(values, map.MaterialNameCol)));
            string rawSpec = TextNormalizer.NormalizeDisplay(ReadObjText(GetCol(values, map.SpecCol)));

            if (string.IsNullOrEmpty(supplier) && string.IsNullOrEmpty(matName) && string.IsNullOrEmpty(rawSpec))
            {
                continue;
            }

            string? seqNo = NullIfEmpty(ReadObjText(GetCol(values, map.SeqCol)));
            DateOnly? issueDate = TryParseObjDate(GetCol(values, map.IssueDateCol), out DateOnly idt) ? idt : null;

            bool isVoided = rawSpec.Contains("作废", StringComparison.OrdinalIgnoreCase);
            string normalizedSpecCode = TextNormalizer.ResolveMaterialLookupKey(rawSpec, matName);

            string? advisoryWarning = null;
            if (!isVoided && SlashChineseNoteRegex().IsMatch(rawSpec))
            {
                advisoryWarning = $"规格型号「{rawSpec}」包含中文附加说明，导入预检可勾选自动剥离「/中文说明」到备注列。";
            }

            PricingMode pricingMode = PricingMode.WeightCappedKg;
            bool hasExplicitWeightMode = false;
            if (map.PricingModeCol > 0)
            {
                string modeText = TextNormalizer.NormalizeDisplay(ReadObjText(GetCol(values, map.PricingModeCol)));
                if (modeText.Contains("按件", StringComparison.OrdinalIgnoreCase)
                    || modeText.Contains("按数量", StringComparison.OrdinalIgnoreCase)
                    || modeText.Contains("固定", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(modeText, "FIXED_UNIT_PRICE", StringComparison.OrdinalIgnoreCase))
                {
                    pricingMode = PricingMode.FixedUnitPrice;
                }
                else if (!string.IsNullOrWhiteSpace(modeText))
                {
                    hasExplicitWeightMode = true;
                }
            }

            var errors = new List<string>();
            if (string.IsNullOrEmpty(supplier)) errors.Add("供应商不能为空");
            if (string.IsNullOrEmpty(matName)) errors.Add("货品名称不能为空");
            if (string.IsNullOrEmpty(normalizedSpecCode)) errors.Add("规格型号与货品名称不能同时为空");

            decimal drawingWeight = 0m;
            object? wObj = GetCol(values, map.DrawingWeightCol);
            if (wObj is not null && !string.IsNullOrWhiteSpace(ReadObjText(wObj)))
            {
                if (!TryParseObjDecimal(wObj, out drawingWeight) || drawingWeight < 0m)
                {
                    errors.Add("图纸重量格式无效或为负数");
                }
            }

            if (!isVoided && pricingMode == PricingMode.WeightCappedKg && drawingWeight <= 0m)
            {
                if (hasExplicitWeightMode)
                {
                    errors.Add("公斤封顶模式下图纸重量必须大于 0");
                }
                else
                {
                    // 未显式指定公斤模式且图纸重量为空/0，自动兼容为按数量/件固定计价
                    pricingMode = PricingMode.FixedUnitPrice;
                }
            }

            decimal? unitPrice = null;
            object? pObj = GetCol(values, map.UnitPriceCol);
            if (pObj is not null && !string.IsNullOrWhiteSpace(ReadObjText(pObj)))
            {
                if (TryParseObjDecimal(pObj, out decimal parsedPrice) && parsedPrice >= 0m)
                {
                    unitPrice = parsedPrice;
                }
                else
                {
                    errors.Add("批准价格格式无效或为负数");
                }
            }

            decimal? taxRate = null;
            if (map.TaxRateCol > 0)
            {
                if (TryParseObjTaxRate(GetCol(values, map.TaxRateCol), out decimal parsedTax))
                {
                    taxRate = parsedTax;
                }
                else if (!isVoided)
                {
                    errors.Add("税率缺失或格式无效（应为如 13% 或 0.13）");
                }
            }
            else if (!isVoided)
            {
                errors.Add("缺少「税率」列");
            }

            DateOnly? effFrom = null;
            if (map.FromDateCol > 0 && TryParseObjDate(GetCol(values, map.FromDateCol), out DateOnly parsedFrom))
            {
                effFrom = parsedFrom;
            }
            else if (!isVoided)
            {
                errors.Add("起始日期缺失或格式无效");
            }

            DateOnly? effTo = null;
            if (map.ToDateCol > 0)
            {
                object? toObj = GetCol(values, map.ToDateCol);
                if (toObj is null || string.IsNullOrWhiteSpace(ReadObjText(toObj)))
                {
                    effTo = new DateOnly(9999, 12, 31);
                }
                else if (TryParseObjDate(toObj, out DateOnly parsedTo))
                {
                    effTo = parsedTo;
                }
                else if (!isVoided)
                {
                    errors.Add("终止日期格式无效");
                }
            }
            else
            {
                effTo = new DateOnly(9999, 12, 31);
            }

            if (!isVoided && effFrom.HasValue && effTo.HasValue && effFrom.Value > effTo.Value)
            {
                errors.Add($"起始日期 ({effFrom:yyyy-MM-dd}) 晚于终止日期 ({effTo:yyyy-MM-dd})");
            }

            string? priceRemark = NullIfEmpty(ReadObjText(GetCol(values, map.PriceRemarkCol)));
            string? supplierAgreed = NullIfEmpty(ReadObjText(GetCol(values, map.AgreedCol)));
            string? agreedAt = NullIfEmpty(ReadObjText(GetCol(values, map.AgreedAtCol)));
            string? confirmRemark = NullIfEmpty(ReadObjText(GetCol(values, map.ConfirmRemarkCol)));

            rows.Add(new ParsedMaterialPriceRow(
                SourceRowNo: rowNo,
                SourceSeqNo: seqNo,
                IssueDate: issueDate,
                SupplierRawName: supplier,
                MaterialName: matName,
                RawSpecText: rawSpec,
                NormalizedSpecCode: normalizedSpecCode,
                PricingMode: pricingMode,
                DrawingWeight: drawingWeight,
                UnitPrice: unitPrice,
                TaxRate: taxRate,
                EffectiveFrom: effFrom,
                EffectiveTo: effTo,
                PriceRemark: priceRemark,
                SupplierAgreed: supplierAgreed,
                AgreedAt: agreedAt,
                ConfirmRemark: confirmRemark,
                IsVoided: isVoided,
                ValidationError: isVoided || errors.Count == 0 ? null : string.Join("；", errors),
                AdvisoryWarning: advisoryWarning));
        }

        if (headerRow < 0)
        {
            warnings.Add("未识别到有效的物料表头（需至少包含「供应商」「货品名称」「规格型号」「起始日期」等列）。");
        }

        return new ParsedMaterialWorkbook(
            filePath,
            Path.GetFileName(filePath),
            sha256,
            hasTaxRateCol,
            hasPricingModeCol,
            rows,
            warnings);
    }

    private static object?[] ExtractOrderedColumnValues(IDictionary<string, object?> dict)
    {
        int maxIdx = 0;
        foreach (string key in dict.Keys)
        {
            int col = ExcelColumnLettersToIndex(key);
            if (col > maxIdx) maxIdx = col;
        }

        var arr = new object?[maxIdx + 1];
        foreach (KeyValuePair<string, object?> kv in dict)
        {
            int col = ExcelColumnLettersToIndex(kv.Key);
            if (col >= 1 && col < arr.Length)
            {
                arr[col] = kv.Value;
            }
        }

        return arr;
    }

    private static int ExcelColumnLettersToIndex(string letters)
    {
        int sum = 0;
        foreach (char ch in letters)
        {
            if (ch is >= 'A' and <= 'Z') sum = sum * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') sum = sum * 26 + (ch - 'a' + 1);
        }
        return sum;
    }

    private static object? GetCol(object?[] values, int col) =>
        col > 0 && col < values.Length ? values[col] : null;

    private static string ReadObjText(object? value) => value switch
    {
        null => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        double d => FinanceMath.NormalizeExcelDouble(d).ToString(CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        _ => value.ToString()?.Trim() ?? string.Empty
    };

    private static bool TryParseObjDecimal(object? value, out decimal result)
    {
        result = 0m;
        if (value is null) return false;
        if (value is decimal m) { result = m; return true; }
        if (value is double d) { result = FinanceMath.NormalizeExcelDouble(d); return true; }
        if (value is float f) { result = FinanceMath.NormalizeExcelDouble(f); return true; }
        if (value is int i) { result = i; return true; }
        if (value is long l) { result = l; return true; }

        string text = value.ToString()?.Trim().Replace(",", string.Empty).Replace("¥", string.Empty).Replace("￥", string.Empty) ?? string.Empty;
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
    }

    private static bool TryParseObjTaxRate(object? value, out decimal rate)
    {
        rate = 0m;
        if (value is null) return false;

        string text = value.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text)) return false;

        if (text.EndsWith('%'))
        {
            string numPart = text[..^1].Trim();
            if (decimal.TryParse(numPart, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal pct) && pct >= 0m && pct <= 100m)
            {
                rate = pct / 100m;
                return true;
            }
            return false;
        }

        if (TryParseObjDecimal(value, out decimal raw) && raw >= 0m)
        {
            rate = raw > 1m && raw <= 100m ? raw / 100m : raw;
            return rate <= 1m;
        }

        return false;
    }

    private static readonly string[] StreamingDateFormats =
    [
        "yyyy-MM-dd", "yyyy/M/d", "yyyy/MM/dd", "yyyy.M.d", "yyyy.MM.dd",
        "M/d/yyyy", "MM/dd/yyyy", "yyyy年M月d日", "yyyy年MM月dd日", "yyyyMMdd"
    ];

    private static bool TryParseObjDate(object? value, out DateOnly date)
    {
        date = default;
        if (value is null) return false;
        if (value is DateTime dt) { date = DateOnly.FromDateTime(dt); return true; }
        if (value is double serial && serial is >= 1 and <= 2958465)
        {
            date = DateOnly.FromDateTime(DateTime.FromOADate(serial));
            return true;
        }

        string text = value.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text)) return false;
        int spIdx = text.IndexOf(' ');
        string datePart = spIdx > 0 ? text[..spIdx] : text;

        if (DateOnly.TryParseExact(datePart, StreamingDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return true;
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
        {
            date = DateOnly.FromDateTime(parsed);
            return true;
        }
        return false;
    }

    private static bool TryBuildHeaderMapFromValues(object?[] values, out MaterialColumnMap map)
    {
        map = new MaterialColumnMap();
        var remarkCols = new List<int>();

        for (int c = 1; c < values.Length; c++)
        {
            string normalized = TextNormalizer.NormalizeDisplay(ReadObjText(values[c]));
            string compact = normalized.Replace(" ", string.Empty);
            if (string.IsNullOrEmpty(compact)) continue;

            if (compact is "序号") map.SeqCol = c;
            else if (compact is "下发日期") map.IssueDateCol = c;
            else if (compact is "供应商" or "供应商名称") map.SupplierCol = c;
            else if (compact is "货品名称" or "物料名称" or "品名") map.MaterialNameCol = c;
            else if (compact is "规格型号" or "规格" or "图纸编号" or "图号") map.SpecCol = c;
            else if (compact.StartsWith("图纸重量", StringComparison.OrdinalIgnoreCase)) map.DrawingWeightCol = c;
            else if (compact.StartsWith("批准价格", StringComparison.OrdinalIgnoreCase)
                     || compact is "含税单价" or "公斤价" or "公斤价格" or "单价")
            {
                map.UnitPriceCol = c;
            }
            else if (compact is "起始日期" or "生效开始日期" or "开始日期") map.FromDateCol = c;
            else if (compact is "终止日期" or "生效结束日期" or "结束日期") map.ToDateCol = c;
            else if (compact is "税率" or "适用税率") map.TaxRateCol = c;
            else if (compact is "计价方式" or "计价模式") map.PricingModeCol = c;
            else if (compact is "供应商是否同意" or "是否同意") map.AgreedCol = c;
            else if (compact is "同意时间" or "确认时间") map.AgreedAtCol = c;
            else if (compact is "备注" or "价格备注" or "确认备注") remarkCols.Add(c);
        }

        if (remarkCols.Count >= 1) map.PriceRemarkCol = remarkCols[0];
        if (remarkCols.Count >= 2) map.ConfirmRemarkCol = remarkCols[1];

        return map.SupplierCol > 0 && map.MaterialNameCol > 0 && map.SpecCol > 0 && map.FromDateCol > 0;
    }

    private static ParsedMaterialWorkbook ParseInternal(string filePath, CancellationToken ct)
    {
        (XLWorkbook workbook, string sha256) = ExcelCellHelper.OpenWorkbookReadOnly(filePath);
        using (workbook)
        {
            var rows = new List<ParsedMaterialPriceRow>();
            var warnings = new List<string>();
            bool hasTaxRateCol = false;
            bool hasPricingModeCol = false;

            IXLWorksheet ws = workbook.Worksheets.First();
            IXLRange? used = ws.RangeUsed();
            if (used is null)
            {
                warnings.Add("工作表为空，未读取到任何物料记录。");
                return new ParsedMaterialWorkbook(filePath, Path.GetFileName(filePath), sha256, false, false, rows, warnings);
            }

            int firstRow = used.FirstRow().RowNumber();
            int lastRow = used.LastRow().RowNumber();
            int maxCol = used.LastColumn().ColumnNumber();

            // 扫描前 10 行定位表头
            int headerRow = -1;
            MaterialColumnMap? map = null;
            int scanLimit = Math.Min(lastRow, firstRow + 9);
            for (int r = firstRow; r <= scanLimit; r++)
            {
                if (TryBuildHeaderMap(ws, r, maxCol, out MaterialColumnMap candidate))
                {
                    headerRow = r;
                    map = candidate;
                    break;
                }
            }

            if (headerRow < 0 || map is null)
            {
                warnings.Add("未识别到有效的物料表头（需至少包含「供应商」「货品名称」「规格型号」「起始日期」等列）。");
                return new ParsedMaterialWorkbook(filePath, Path.GetFileName(filePath), sha256, false, false, rows, warnings);
            }

            hasTaxRateCol = map.TaxRateCol > 0;
            hasPricingModeCol = map.PricingModeCol > 0;

            if (!hasTaxRateCol)
            {
                warnings.Add("【缺少必填列】物料表未包含「税率」列，请在表头新增「税率」列（如 13% 或 0.13）后重新导入。");
            }

            for (int r = headerRow + 1; r <= lastRow; r++)
            {
                ct.ThrowIfCancellationRequested();

                string supplier = map.SupplierCol > 0 ? TextNormalizer.NormalizeSupplierName(ExcelCellHelper.ReadText(ws.Cell(r, map.SupplierCol))) : string.Empty;
                string matName = map.MaterialNameCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(r, map.MaterialNameCol))) : string.Empty;
                string rawSpec = map.SpecCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(r, map.SpecCol))) : string.Empty;

                // 跳过纯空行
                if (string.IsNullOrEmpty(supplier) && string.IsNullOrEmpty(matName) && string.IsNullOrEmpty(rawSpec))
                {
                    continue;
                }

                string? seqNo = map.SeqCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(r, map.SeqCol))) : null;
                DateOnly? issueDate = map.IssueDateCol > 0 && ExcelCellHelper.TryReadDateOnly(ws.Cell(r, map.IssueDateCol), out DateOnly idt)
                    ? idt
                    : null;

                bool isVoided = rawSpec.Contains("作废", StringComparison.OrdinalIgnoreCase);
                // P1-7：兼容极少数空规格物料（回退为 NAME:{货品名称}）
                string normalizedSpecCode = TextNormalizer.ResolveMaterialLookupKey(rawSpec, matName);

                string? advisoryWarning = null;
                if (!isVoided && SlashChineseNoteRegex().IsMatch(rawSpec))
                {
                    advisoryWarning = $"规格型号「{rawSpec}」包含中文附加说明，导入预检可勾选自动剥离「/中文说明」到备注列。";
                }

                PricingMode pricingMode = PricingMode.WeightCappedKg;
                bool hasExplicitWeightMode = false;
                if (map.PricingModeCol > 0)
                {
                    string modeText = ExcelCellHelper.ReadNormalizedHeader(ws.Cell(r, map.PricingModeCol));
                    if (modeText.Contains("按件", StringComparison.OrdinalIgnoreCase)
                        || modeText.Contains("按数量", StringComparison.OrdinalIgnoreCase)
                        || modeText.Contains("固定", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(modeText, "FIXED_UNIT_PRICE", StringComparison.OrdinalIgnoreCase))
                    {
                        pricingMode = PricingMode.FixedUnitPrice;
                    }
                    else if (!string.IsNullOrWhiteSpace(modeText))
                    {
                        hasExplicitWeightMode = true;
                    }
                }

                var errors = new List<string>();
                if (string.IsNullOrEmpty(supplier)) errors.Add("供应商不能为空");
                if (string.IsNullOrEmpty(matName)) errors.Add("货品名称不能为空");
                if (string.IsNullOrEmpty(normalizedSpecCode)) errors.Add("规格型号与货品名称不能同时为空");

                decimal drawingWeight = 0m;
                if (map.DrawingWeightCol > 0)
                {
                    IXLCell wCell = ws.Cell(r, map.DrawingWeightCol);
                    if (!wCell.IsEmpty() && !string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(wCell)))
                    {
                        if (!ExcelCellHelper.TryReadDecimal(wCell, out drawingWeight) || drawingWeight < 0m)
                        {
                            errors.Add("图纸重量格式无效或为负数");
                        }
                    }
                }

                if (!isVoided && pricingMode == PricingMode.WeightCappedKg && drawingWeight <= 0m)
                {
                    if (hasExplicitWeightMode)
                    {
                        errors.Add("公斤封顶模式下图纸重量必须大于 0");
                    }
                    else
                    {
                        // 未显式指定公斤模式且图纸重量为空/0，自动兼容为按数量/件固定计价
                        pricingMode = PricingMode.FixedUnitPrice;
                    }
                }

                decimal? unitPrice = null;
                if (map.UnitPriceCol > 0)
                {
                    IXLCell pCell = ws.Cell(r, map.UnitPriceCol);
                    if (!pCell.IsEmpty() && !string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(pCell)))
                    {
                        if (ExcelCellHelper.TryReadDecimal(pCell, out decimal parsedPrice) && parsedPrice >= 0m)
                        {
                            unitPrice = parsedPrice;
                        }
                        else
                        {
                            errors.Add("批准价格格式无效或为负数");
                        }
                    }
                }

                decimal? taxRate = null;
                if (map.TaxRateCol > 0)
                {
                    IXLCell tCell = ws.Cell(r, map.TaxRateCol);
                    if (ExcelCellHelper.TryReadTaxRate(tCell, out decimal parsedTax))
                    {
                        taxRate = parsedTax;
                    }
                    else if (!isVoided)
                    {
                        errors.Add("税率缺失或格式无效（应为如 13% 或 0.13）");
                    }
                }
                else if (!isVoided)
                {
                    errors.Add("缺少「税率」列");
                }

                DateOnly? effFrom = null;
                if (map.FromDateCol > 0 && ExcelCellHelper.TryReadDateOnly(ws.Cell(r, map.FromDateCol), out DateOnly parsedFrom))
                {
                    effFrom = parsedFrom;
                }
                else if (!isVoided)
                {
                    errors.Add("起始日期缺失或格式无效");
                }

                DateOnly? effTo = null;
                if (map.ToDateCol > 0)
                {
                    IXLCell toCell = ws.Cell(r, map.ToDateCol);
                    if (toCell.IsEmpty() || string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(toCell)))
                    {
                        effTo = new DateOnly(9999, 12, 31);
                    }
                    else if (ExcelCellHelper.TryReadDateOnly(toCell, out DateOnly parsedTo))
                    {
                        effTo = parsedTo;
                    }
                    else if (!isVoided)
                    {
                        errors.Add("终止日期格式无效");
                    }
                }
                else
                {
                    effTo = new DateOnly(9999, 12, 31);
                }

                if (!isVoided && effFrom.HasValue && effTo.HasValue && effFrom.Value > effTo.Value)
                {
                    errors.Add($"起始日期 ({effFrom:yyyy-MM-dd}) 晚于终止日期 ({effTo:yyyy-MM-dd})");
                }

                string? priceRemark = map.PriceRemarkCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(r, map.PriceRemarkCol))) : null;
                string? supplierAgreed = map.AgreedCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(r, map.AgreedCol))) : null;
                string? agreedAt = map.AgreedAtCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(r, map.AgreedAtCol))) : null;
                string? confirmRemark = map.ConfirmRemarkCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(r, map.ConfirmRemarkCol))) : null;

                rows.Add(new ParsedMaterialPriceRow(
                    SourceRowNo: r,
                    SourceSeqNo: seqNo,
                    IssueDate: issueDate,
                    SupplierRawName: supplier,
                    MaterialName: matName,
                    RawSpecText: rawSpec,
                    NormalizedSpecCode: normalizedSpecCode,
                    PricingMode: pricingMode,
                    DrawingWeight: drawingWeight,
                    UnitPrice: unitPrice,
                    TaxRate: taxRate,
                    EffectiveFrom: effFrom,
                    EffectiveTo: effTo,
                    PriceRemark: priceRemark,
                    SupplierAgreed: supplierAgreed,
                    AgreedAt: agreedAt,
                    ConfirmRemark: confirmRemark,
                    IsVoided: isVoided,
                    ValidationError: isVoided || errors.Count == 0 ? null : string.Join("；", errors),
                    AdvisoryWarning: advisoryWarning));
            }

            return new ParsedMaterialWorkbook(
                filePath,
                Path.GetFileName(filePath),
                sha256,
                hasTaxRateCol,
                hasPricingModeCol,
                rows,
                warnings);
        }
    }

    private static bool TryBuildHeaderMap(IXLWorksheet ws, int row, int maxCol, out MaterialColumnMap map)
    {
        map = new MaterialColumnMap();
        var remarkCols = new List<int>();

        for (int c = 1; c <= maxCol; c++)
        {
            string normalized = ExcelCellHelper.ReadNormalizedHeader(ws.Cell(row, c));
            string compact = normalized.Replace(" ", string.Empty);
            if (string.IsNullOrEmpty(compact))
            {
                continue;
            }

            if (compact is "序号") map.SeqCol = c;
            else if (compact is "下发日期") map.IssueDateCol = c;
            else if (compact is "供应商" or "供应商名称") map.SupplierCol = c;
            else if (compact is "货品名称" or "物料名称" or "品名") map.MaterialNameCol = c;
            else if (compact is "规格型号" or "规格" or "图纸编号" or "图号") map.SpecCol = c;
            else if (compact.StartsWith("图纸重量", StringComparison.OrdinalIgnoreCase)) map.DrawingWeightCol = c;
            else if (compact.StartsWith("批准价格", StringComparison.OrdinalIgnoreCase)
                     || compact is "含税单价" or "公斤价" or "公斤价格" or "单价")
            {
                map.UnitPriceCol = c;
            }
            else if (compact is "起始日期" or "生效开始日期" or "开始日期") map.FromDateCol = c;
            else if (compact is "终止日期" or "生效结束日期" or "结束日期") map.ToDateCol = c;
            else if (compact is "税率" or "适用税率") map.TaxRateCol = c;
            else if (compact is "计价方式" or "计价模式") map.PricingModeCol = c;
            else if (compact is "供应商是否同意" or "是否同意") map.AgreedCol = c;
            else if (compact is "同意时间" or "确认时间") map.AgreedAtCol = c;
            else if (compact is "备注" or "价格备注" or "确认备注") remarkCols.Add(c);
        }

        if (remarkCols.Count >= 1) map.PriceRemarkCol = remarkCols[0];
        if (remarkCols.Count >= 2) map.ConfirmRemarkCol = remarkCols[1];

        return map.SupplierCol > 0 && map.MaterialNameCol > 0 && map.SpecCol > 0 && map.FromDateCol > 0;
    }

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : TextNormalizer.NormalizeDisplay(value);

    private sealed class MaterialColumnMap
    {
        public int SeqCol { get; set; } = -1;
        public int IssueDateCol { get; set; } = -1;
        public int SupplierCol { get; set; } = -1;
        public int MaterialNameCol { get; set; } = -1;
        public int SpecCol { get; set; } = -1;
        public int DrawingWeightCol { get; set; } = -1;
        public int UnitPriceCol { get; set; } = -1;
        public int FromDateCol { get; set; } = -1;
        public int ToDateCol { get; set; } = -1;
        public int TaxRateCol { get; set; } = -1;
        public int PricingModeCol { get; set; } = -1;
        public int PriceRemarkCol { get; set; } = -1;
        public int AgreedCol { get; set; } = -1;
        public int AgreedAtCol { get; set; } = -1;
        public int ConfirmRemarkCol { get; set; } = -1;
    }
}
