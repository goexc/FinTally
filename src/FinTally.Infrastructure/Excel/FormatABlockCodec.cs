using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 标准采购开单（原格式 A）统一单据区块编解码器。
/// 导出：无论单张还是多张单号，严格输出「采购开单标题 + 2行元信息表头 + 15列明细（含税率）+ 合计行」，
///       列序按「含税单价 / 金额 / 税率 / 税额 / 价税合计」对齐发票核验习惯，
///       多张单号在同 Sheet 内依次纵向拼接（空 2 行分隔），所有金额（含单据头与合计行）与度量字段统一保留 2 位小数。
/// 解析：支持读取供应商回传的单/多单据 15 列标准采购开单文件（强校验必填「税率」列），供供应商对账直接复用。
/// </summary>
public sealed class FormatABlockCodec : IFormatAExcelCodec
{
    private const int TotalColumns = 15;

    private static readonly string[] ColumnHeaders =
    [
        "仓库名称",
        "货品名称",
        "规格",
        "单位",
        "数量",
        "含税单价",
        "金额",
        "税率",
        "税额",
        "价税合计",
        "引用单号",
        "送货重量",
        "图纸重量",
        "公斤价",
        "送货重量-\n图纸重量"
    ];

    // 标准采购开单 15 列基础最小列宽与自适应上限：
    // 兼顾表头文字、典型长字段（仓库/货品/规格/引用单号）、2位小数含税单价、税率、2位小数千分位大金额及单据头合并区（供应商/发票号）
    private static readonly double[] MinColumnWidths =
    [
        14, // 1(A)  仓库名称（兼单据头「单据类型」）
        22, // 2(B)  货品名称
        24, // 3(C)  规格（图号）
        8,  // 4(D)  单位
        12, // 5(E)  数量（兼单据头「单号」「供应商」）
        15, // 6(F)  含税单价 (0.##)
        17, // 7(G)  金额 (非税 #,##0.00)
        10, // 8(H)  税率 (0.##%)
        15, // 9(I)  税额 (#,##0.00)
        18, // 10(J) 价税合计 (#,##0.00 兼单据头「发票号」「价税合计」)
        21, // 11(K) 引用单号 (PV-YYYY-MM-NNNNN)
        13, // 12(L) 送货重量
        13, // 13(M) 图纸重量
        12, // 14(N) 公斤价
        14  // 15(O) 送货重量-图纸重量
    ];

    private static readonly double[] MaxColumnWidths =
    [
        28, 38, 40, 12, 18, 22, 24, 14, 22, 26, 32, 18, 18, 18, 20
    ];

    public Task ExportAsync(
        string outputPath,
        IReadOnlyList<FormatAVoucherBlock> vouchers,
        CancellationToken ct = default)
    {
        return Task.Run(() => ExportInternal(outputPath, vouchers, ct), ct);
    }

    public Task<ParsedFormatAWorkbook> ParseAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run(() => ParseInternal(filePath, ct), ct);
    }

    private static void ExportInternal(
        string outputPath,
        IReadOnlyList<FormatAVoucherBlock> vouchers,
        CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("采购开单");
        ws.Style.Font.FontName = "宋体";
        ws.Style.Font.FontSize = 10;

        int row = 1;
        foreach (FormatAVoucherBlock voucher in vouchers)
        {
            ct.ThrowIfCancellationRequested();

            bool hasAnyCalculated = voucher.Items.Any(i => i.GrossAmount.HasValue);
            decimal totalQty = FinanceMath.RoundMetric(voucher.Items.Sum(i => FinanceMath.RoundMetric(i.Quantity)));
            decimal totalNet = hasAnyCalculated ? FinanceMath.RoundAmount(voucher.Items.Sum(i => i.NetAmount.HasValue ? FinanceMath.RoundAmount(i.NetAmount.Value) : 0m)) : 0m;
            decimal totalTax = hasAnyCalculated ? FinanceMath.RoundAmount(voucher.Items.Sum(i => i.TaxAmount.HasValue ? FinanceMath.RoundAmount(i.TaxAmount.Value) : 0m)) : 0m;
            decimal totalGross = hasAnyCalculated ? FinanceMath.RoundAmount(voucher.Items.Sum(i => i.GrossAmount.HasValue ? FinanceMath.RoundAmount(i.GrossAmount.Value) : 0m)) : 0m;

            // 第 1 行：采购开单标题（合并 A..O）
            IXLRange titleRange = ws.Range(row, 1, row, TotalColumns);
            titleRange.Merge();
            ws.Cell(row, 1).Value = "采购开单";
            titleRange.Style.Font.Bold = true;
            titleRange.Style.Font.FontSize = 13;
            titleRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            titleRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Row(row).Height = 24;
            row++;

            // 第 2 行：日期 (A, B..D) / 单号 (E, F..I) / 发票号 (J, K..O)
            ws.Cell(row, 1).Value = "日期";
            ws.Range(row, 2, row, 4).Merge();
            ExcelCellHelper.SetDateCell(ws.Cell(row, 2), voucher.DocDate);
            ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            ws.Cell(row, 2).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            ws.Cell(row, 5).Value = "单号";
            ws.Range(row, 6, row, 9).Merge();
            SetTextCell(ws.Cell(row, 6), voucher.DocNo);

            ws.Cell(row, 10).Value = "发票号";
            ws.Range(row, 11, row, TotalColumns).Merge();
            SetTextCell(ws.Cell(row, 11), voucher.InvoiceNo ?? string.Empty);
            StyleMetaRow(ws.Range(row, 1, row, TotalColumns));
            ws.Row(row).Height = 20;
            row++;

            // 第 3 行：单据类型 (A, B..D) / 供应商 (E, F..I) / 价税合计 (J, K..O，2位小数，J 列对齐下方明细价税合计)
            ws.Cell(row, 1).Value = "单据类型";
            ws.Range(row, 2, row, 4).Merge();
            SetTextCell(ws.Cell(row, 2), voucher.DocType ?? string.Empty);

            ws.Cell(row, 5).Value = "供应商";
            ws.Range(row, 6, row, 9).Merge();
            SetTextCell(ws.Cell(row, 6), voucher.SupplierName);

            ws.Cell(row, 10).Value = "价税合计";
            ws.Range(row, 11, row, TotalColumns).Merge();
            if (hasAnyCalculated)
            {
                ws.Cell(row, 11).Value = totalGross;
                ws.Cell(row, 11).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(row, 11).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 11).Style.Font.Bold = true;
            }

            StyleMetaRow(ws.Range(row, 1, row, TotalColumns));
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 10), ExcelNumericMetric.GrossAmount);
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 11), ExcelNumericMetric.GrossAmount);
            ws.Row(row).Height = 20;
            row++;

            // 第 4 行：15 列固定明细表头
            for (int c = 0; c < ColumnHeaders.Length; c++)
            {
                IXLCell headerCell = ws.Cell(row, c + 1);
                headerCell.Value = ColumnHeaders[c];
                headerCell.Style.Font.Bold = true;
                headerCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                headerCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                headerCell.Style.Alignment.WrapText = true;
                headerCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#F2F4F7");
            }

            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 5), ExcelNumericMetric.Quantity);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 6), ExcelNumericMetric.UnitPrice);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 7), ExcelNumericMetric.NetAmount);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 8), ExcelNumericMetric.TaxRate);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 9), ExcelNumericMetric.TaxAmount);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 10), ExcelNumericMetric.GrossAmount);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 12), ExcelNumericMetric.Weight);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 13), ExcelNumericMetric.Weight);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 14), ExcelNumericMetric.BasePrice);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(row, 15), ExcelNumericMetric.WeightDeviation);

            ApplyThinBorders(ws.Range(row, 1, row, TotalColumns));
            ws.Row(row).Height = 26;
            row++;

            // 明细数据行
            int dataStartRow = row;
            foreach (FormatAItemRow item in voucher.Items)
            {
                SetTextCell(ws.Cell(row, 1), item.WarehouseName ?? string.Empty);
                SetTextCell(ws.Cell(row, 2), item.MaterialName);
                SetTextCell(ws.Cell(row, 3), item.Spec);
                SetTextCell(ws.Cell(row, 4), item.Unit);
                ws.Cell(row, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

                SetNumberCell(ws.Cell(row, 5), FinanceMath.RoundMetric(item.Quantity), "0.##");
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 5), ExcelNumericMetric.Quantity);

                if (item.TaxInclusiveUnitPrice.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 6), FinanceMath.RoundMetric(item.TaxInclusiveUnitPrice.Value), "0.##");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 6), ExcelNumericMetric.UnitPrice);

                if (item.NetAmount.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 7), FinanceMath.RoundAmount(item.NetAmount.Value), "#,##0.00");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 7), ExcelNumericMetric.NetAmount);

                if (item.TaxRate.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 8), FinanceMath.RoundTaxRate(item.TaxRate.Value), "0.##%");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 8), ExcelNumericMetric.TaxRate);

                if (item.TaxAmount.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 9), FinanceMath.RoundAmount(item.TaxAmount.Value), "#,##0.00");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 9), ExcelNumericMetric.TaxAmount);

                if (item.GrossAmount.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 10), FinanceMath.RoundAmount(item.GrossAmount.Value), "#,##0.00");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 10), ExcelNumericMetric.GrossAmount);

                SetTextCell(ws.Cell(row, 11), item.RefDocNo);

                if (item.DeliveryWeight.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 12), FinanceMath.RoundMetric(item.DeliveryWeight.Value), "0.##");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 12), ExcelNumericMetric.Weight);

                if (item.DrawingWeight.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 13), FinanceMath.RoundMetric(item.DrawingWeight.Value), "0.##");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 13), ExcelNumericMetric.Weight);

                if (item.PricePerKg.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 14), FinanceMath.RoundMetric(item.PricePerKg.Value), "0.##");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 14), ExcelNumericMetric.BasePrice);

                if (item.UnitWeightDeviation.HasValue)
                {
                    SetNumberCell(ws.Cell(row, 15), FinanceMath.RoundMetric(item.UnitWeightDeviation.Value), "0.##");
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 15), ExcelNumericMetric.WeightDeviation);

                ws.Row(row).Height = 19;
                row++;
            }

            if (row > dataStartRow)
            {
                ApplyThinBorders(ws.Range(dataStartRow, 1, row - 1, TotalColumns));
            }

            // 区块合计行（全部金额与数量统一保留 2 位小数）
            IXLRange totalRange = ws.Range(row, 1, row, TotalColumns);
            totalRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FAFAFA");

            ws.Cell(row, 1).Value = "合计";
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

            SetNumberCell(ws.Cell(row, 5), totalQty, "0.##");
            ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 5), ExcelNumericMetric.Quantity);

            if (hasAnyCalculated)
            {
                SetNumberCell(ws.Cell(row, 7), totalNet, "#,##0.00");
                ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 7), ExcelNumericMetric.NetAmount);

                SetNumberCell(ws.Cell(row, 9), totalTax, "#,##0.00");
                ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 9), ExcelNumericMetric.TaxAmount);

                SetNumberCell(ws.Cell(row, 10), totalGross, "#,##0.00");
                ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 10), ExcelNumericMetric.GrossAmount);
            }

            ApplyThinBorders(totalRange);
            ws.Row(row).Height = 20;

            // 多单号同 Sheet 纵向拼接，区块之间空 2 行
            row += 3;
        }

        ExcelCellHelper.ApplyAdaptiveColumnWidths(ws, MinColumnWidths, MaxColumnWidths);

        wb.SaveAs(outputPath);
    }

    private static ParsedFormatAWorkbook ParseInternal(string filePath, CancellationToken ct)
    {
        (XLWorkbook workbook, string sha256) = ExcelCellHelper.OpenWorkbookReadOnly(filePath);
        using (workbook)
        {
            var vouchers = new List<FormatAVoucherBlock>();
            var warnings = new List<string>();

            foreach (IXLWorksheet ws in workbook.Worksheets)
            {
                ct.ThrowIfCancellationRequested();
                if (ws.Visibility != XLWorksheetVisibility.Visible)
                {
                    warnings.Add($"已跳过隐藏工作表「{ws.Name}」。");
                    continue;
                }

                IXLRange? used = ws.RangeUsed();
                if (used is null) continue;

                int firstRow = used.FirstRow().RowNumber();
                int lastRow = used.LastRow().RowNumber();
                int maxCol = Math.Max(used.LastColumn().ColumnNumber(), TotalColumns);

                bool inItems = false;
                FormatAVoucherBuilder? current = null;
                FormatAColMap? map = null;

                for (int r = firstRow; r <= lastRow; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = ReadNonEmpty(ws, r, maxCol);
                    if (cells.Count == 0) continue;

                    if (cells.Count <= 2
                        && !cells.Any(c => c.Text.Replace(" ", string.Empty).TrimEnd(':', '：') is "单据类型" or "摘要")
                        && cells.Any(c => c.Text.Replace(" ", string.Empty) == "采购开单"))
                    {
                        FinalizeFormatAVoucher(current, vouchers, warnings);
                        current = new FormatAVoucherBuilder();
                        map = null;
                        inItems = false;
                        continue;
                    }

                    if (!inItems && current is not null)
                    {
                        if (TryBuildFormatAMap(cells, out FormatAColMap detected))
                        {
                            if (detected.TaxRateCol <= 0)
                            {
                                warnings.Add($"标准采购开单第 {r} 行表头缺少必填「税率」列，请按 15 列标准采购开单规范补充「税率」列。");
                                current = null;
                                map = null;
                                inItems = false;
                            }
                            else
                            {
                                map = detected;
                                inItems = true;
                            }
                        }
                        else
                        {
                            ParseFormatAHeaderRow(ws, r, maxCol, cells, current);
                        }

                        continue;
                    }

                    if (inItems && current is not null && map is not null)
                    {
                        string firstCompact = cells[0].Text.Replace(" ", string.Empty).TrimEnd(':', '：');
                        if (firstCompact is "合计" or "总计" or "小计" or "本页合计" or "数量合计" or "金额合计")
                        {
                            FinalizeFormatAVoucher(current, vouchers, warnings);
                            current = null;
                            map = null;
                            inItems = false;
                            continue;
                        }

                        // 兼容无合计行直接遇到下一个单据元信息
                        if (cells.Any(c => c.Text == "日期") && cells.Any(c => c.Text == "单号"))
                        {
                            FinalizeFormatAVoucher(current, vouchers, warnings);
                            current = new FormatAVoucherBuilder();
                            map = null;
                            inItems = false;
                            ParseFormatAHeaderRow(ws, r, maxCol, cells, current);
                            continue;
                        }

                        FormatAItemRow? item = ParseFormatAItem(ws, r, map, warnings);
                        if (item is not null)
                        {
                            current.Items.Add(item);
                        }
                    }
                    else if (current is null && cells.Any(c => c.Text == "日期") && cells.Any(c => c.Text == "单号"))
                    {
                        current = new FormatAVoucherBuilder();
                        ParseFormatAHeaderRow(ws, r, maxCol, cells, current);
                    }
                }

                FinalizeFormatAVoucher(current, vouchers, warnings);
            }

            if (vouchers.Count == 0 && !warnings.Any(w => w.Contains("缺少必填「税率」列")))
            {
                warnings.Add("未在文件中识别到符合「标准采购开单」规范的数据区块。");
            }

            return new ParsedFormatAWorkbook(filePath, Path.GetFileName(filePath), sha256, vouchers, warnings);
        }
    }

    private static List<(int Col, string Text)> ReadNonEmpty(IXLWorksheet ws, int row, int maxCol)
    {
        var list = new List<(int Col, string Text)>();
        for (int c = 1; c <= maxCol; c++)
        {
            string text = ExcelCellHelper.ReadNormalizedHeader(ws.Cell(row, c));
            if (!string.IsNullOrEmpty(text))
            {
                list.Add((c, text));
            }
        }

        return list;
    }

    private static void ParseFormatAHeaderRow(
        IXLWorksheet ws,
        int row,
        int maxCol,
        List<(int Col, string Text)> cells,
        FormatAVoucherBuilder builder)
    {
        foreach ((int col, string label) in cells)
        {
            switch (label)
            {
                case "日期":
                    IXLCell? dCell = ExcelCellHelper.FindAdjacentCell(ws, row, col, maxCol);
                    if (dCell is not null && ExcelCellHelper.TryReadDateOnly(dCell, out DateOnly dt))
                    {
                        builder.DocDate = dt;
                    }

                    break;
                case "单号":
                    builder.DocNo = TextNormalizer.NormalizeDisplay(ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol));
                    break;
                case "发票号":
                    string inv = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(inv)) builder.InvoiceNo = TextNormalizer.NormalizeDisplay(inv);
                    break;
                case "单据类型":
                    string dtType = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(dtType)) builder.DocType = TextNormalizer.NormalizeDisplay(dtType);
                    break;
                case "供应商":
                    builder.SupplierName = TextNormalizer.NormalizeSupplierName(ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol));
                    break;
                case "价税合计":
                    IXLCell? gCell = ExcelCellHelper.FindAdjacentCell(ws, row, col, maxCol);
                    if (gCell is not null && ExcelCellHelper.TryReadDecimal(gCell, out decimal declared))
                    {
                        builder.DeclaredGrossTotal = FinanceMath.RoundAmount(declared);
                    }

                    break;
            }
        }
    }

    private static bool TryBuildFormatAMap(List<(int Col, string Text)> cells, out FormatAColMap map)
    {
        map = new FormatAColMap();
        foreach ((int col, string text) in cells)
        {
            string key = text.Replace(" ", string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty);
            switch (key)
            {
                case "仓库名称": map.WarehouseCol = col; break;
                case "货品名称": map.MaterialNameCol = col; break;
                case "规格":
                case "规格型号": map.SpecCol = col; break;
                case "单位": map.UnitCol = col; break;
                case "数量": map.QuantityCol = col; break;
                case "含税单价": map.UnitPriceCol = col; break;
                case "金额":
                case "非税金额": map.NetCol = col; break;
                case "税率": map.TaxRateCol = col; break;
                case "税额": map.TaxCol = col; break;
                case "价税合计":
                case "含税金额": map.GrossCol = col; break;
                case "引用单号": map.RefDocCol = col; break;
                case "送货重量": map.DeliveryWeightCol = col; break;
                case "图纸重量": map.DrawingWeightCol = col; break;
                case "公斤价": map.PricePerKgCol = col; break;
                case "送货重量-图纸重量":
                case "偏差重量": map.DeviationCol = col; break;
            }
        }

        return map.MaterialNameCol > 0 && map.QuantityCol > 0;
    }

    private static FormatAItemRow? ParseFormatAItem(
        IXLWorksheet ws,
        int row,
        FormatAColMap map,
        List<string> warnings)
    {
        string matName = TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.MaterialNameCol)));
        string spec = map.SpecCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.SpecCol))) : string.Empty;
        if (string.IsNullOrEmpty(matName) && string.IsNullOrEmpty(spec))
        {
            return null;
        }

        // P1-6：严格检查数量单元格解析结果，拒绝静默置 0；超过 2 位小数一律四舍五入
        IXLCell qtyCell = ws.Cell(row, map.QuantityCol);
        if (!ExcelCellHelper.TryReadDecimal(qtyCell, out decimal qty))
        {
            string rawQty = ExcelCellHelper.ReadText(qtyCell);
            warnings.Add($"标准采购开单第 {row} 行（{matName} / {spec}）数量单元格为空或格式非法：「{rawQty}」，已按 0 读取，请核实源表！");
        }
        else
        {
            qty = FinanceMath.RoundMetric(qty);
        }

        decimal? taxRate = null;
        if (map.TaxRateCol > 0)
        {
            IXLCell taxRateCell = ws.Cell(row, map.TaxRateCol);
            if (!taxRateCell.IsEmpty() && !string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(taxRateCell)))
            {
                if (ExcelCellHelper.TryReadTaxRate(taxRateCell, out decimal parsedRate))
                {
                    taxRate = FinanceMath.RoundTaxRate(parsedRate);
                }
                else
                {
                    string rawRate = ExcelCellHelper.ReadText(taxRateCell);
                    warnings.Add($"标准采购开单第 {row} 行（{matName} / {spec}）税率单元格格式非法：「{rawRate}」，请核实源表！");
                }
            }
        }

        return new FormatAItemRow(
            SourceRowNo: row,
            WarehouseName: map.WarehouseCol > 0 ? NullIfEmpty(ExcelCellHelper.ReadText(ws.Cell(row, map.WarehouseCol))) : null,
            MaterialName: matName,
            Spec: spec,
            Unit: map.UnitCol > 0 ? DefaultIfEmpty(ExcelCellHelper.ReadText(ws.Cell(row, map.UnitCol)), "件") : "件",
            Quantity: qty,
            TaxInclusiveUnitPrice: ReadOptionalRoundedMetric(ws, row, map.UnitPriceCol),
            NetAmount: ReadOptionalRoundedAmount(ws, row, map.NetCol),
            TaxRate: taxRate,
            TaxAmount: ReadOptionalRoundedAmount(ws, row, map.TaxCol),
            GrossAmount: ReadOptionalRoundedAmount(ws, row, map.GrossCol),
            RefDocNo: map.RefDocCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.RefDocCol))) : string.Empty,
            DeliveryWeight: ReadOptionalRoundedMetric(ws, row, map.DeliveryWeightCol),
            DrawingWeight: ReadOptionalRoundedMetric(ws, row, map.DrawingWeightCol),
            PricePerKg: ReadOptionalRoundedMetric(ws, row, map.PricePerKgCol),
            UnitWeightDeviation: ReadOptionalRoundedMetric(ws, row, map.DeviationCol));
    }

    private static void FinalizeFormatAVoucher(
        FormatAVoucherBuilder? builder,
        List<FormatAVoucherBlock> output,
        List<string> warnings)
    {
        if (builder is null || builder.Items.Count == 0)
        {
            return;
        }

        if (builder.DeclaredGrossTotal.HasValue && builder.Items.Any(i => i.GrossAmount.HasValue))
        {
            decimal sumGross = FinanceMath.RoundAmount(builder.Items.Sum(i => i.GrossAmount ?? 0m));
            if (sumGross != builder.DeclaredGrossTotal.Value)
            {
                warnings.Add(
                    $"标准采购开单 {builder.DocNo} 表头价税合计（{FinanceMath.FormatAmount2(builder.DeclaredGrossTotal.Value)}）与明细之和（{FinanceMath.FormatAmount2(sumGross)}）不一致。");
            }
        }

        output.Add(new FormatAVoucherBlock(
            builder.DocNo,
            builder.DocDate,
            builder.DocType,
            builder.SupplierName,
            builder.InvoiceNo,
            builder.DeclaredGrossTotal,
            builder.Items));
    }

    private static decimal? ReadOptionalRoundedAmount(IXLWorksheet ws, int row, int col)
    {
        if (col <= 0) return null;
        return ExcelCellHelper.TryReadDecimal(ws.Cell(row, col), out decimal val)
            ? FinanceMath.RoundAmount(val)
            : null;
    }

    private static decimal? ReadOptionalRoundedMetric(IXLWorksheet ws, int row, int col)
    {
        if (col <= 0) return null;
        return ExcelCellHelper.TryReadDecimal(ws.Cell(row, col), out decimal val)
            ? FinanceMath.RoundMetric(val)
            : null;
    }

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : TextNormalizer.NormalizeDisplay(value);

    private static string DefaultIfEmpty(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : TextNormalizer.NormalizeDisplay(value);

    private static void SetTextCell(IXLCell cell, string value)
    {
        cell.Style.NumberFormat.Format = "@";
        cell.Value = value;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    private static void SetNumberCell(IXLCell cell, decimal value, string format)
    {
        cell.Value = value;
        cell.Style.NumberFormat.Format = format;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    private static void StyleMetaRow(IXLRange range)
    {
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
    }

    private static void ApplyThinBorders(IXLRange range)
    {
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    }

    private sealed class FormatAVoucherBuilder
    {
        public string DocNo { get; set; } = string.Empty;
        public DateOnly DocDate { get; set; }
        public string? DocType { get; set; }
        public string SupplierName { get; set; } = string.Empty;
        public string? InvoiceNo { get; set; }
        public decimal? DeclaredGrossTotal { get; set; }
        public List<FormatAItemRow> Items { get; } = [];
    }

    private sealed class FormatAColMap
    {
        public int WarehouseCol { get; set; } = -1;
        public int MaterialNameCol { get; set; } = -1;
        public int SpecCol { get; set; } = -1;
        public int UnitCol { get; set; } = -1;
        public int QuantityCol { get; set; } = -1;
        public int UnitPriceCol { get; set; } = -1;
        public int NetCol { get; set; } = -1;
        public int TaxRateCol { get; set; } = -1;
        public int TaxCol { get; set; } = -1;
        public int GrossCol { get; set; } = -1;
        public int RefDocCol { get; set; } = -1;
        public int DeliveryWeightCol { get; set; } = -1;
        public int DrawingWeightCol { get; set; } = -1;
        public int PricePerKgCol { get; set; } = -1;
        public int DeviationCol { get; set; } = -1;
    }
}
