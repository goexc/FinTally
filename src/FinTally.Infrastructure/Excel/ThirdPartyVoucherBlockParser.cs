using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 附件 1（第三方财务系统采购开单）多区块状态机解析器。
/// 支持单个 Sheet 内纵向包含多张「采购开单 (PK-...)」区块，以及跨多 Sheet 解析；
/// 自动识别表头元信息、动态明细列（含可选「送货重量」列）、合计行数量自检及制单/审核人尾注。
/// </summary>
public sealed class ThirdPartyVoucherBlockParser : IThirdPartyPurchaseParser
{
    private enum ParserState
    {
        SeekingVoucher,
        ParsingHeader,
        ParsingItems,
        ParsingFooter
    }

    public Task<ParsedPurchaseWorkbook> ParseAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run(() => ParseInternal(filePath, ct), ct);
    }

    private static ParsedPurchaseWorkbook ParseInternal(string filePath, CancellationToken ct)
    {
        (XLWorkbook workbook, string sha256) = ExcelCellHelper.OpenWorkbookReadOnly(filePath);
        using (workbook)
        {
            var allVouchers = new List<ParsedPurchaseVoucherBlock>();
            var fileWarnings = new List<string>();

            foreach (IXLWorksheet ws in workbook.Worksheets)
            {
                ct.ThrowIfCancellationRequested();
                if (ws.Visibility != XLWorksheetVisibility.Visible)
                {
                    fileWarnings.Add($"已跳过隐藏工作表「{ws.Name}」。");
                    continue;
                }

                IXLRange? used = ws.RangeUsed();
                if (used is null)
                {
                    continue;
                }

                int firstRow = used.FirstRow().RowNumber();
                int lastRow = used.LastRow().RowNumber();
                int maxCol = Math.Max(used.LastColumn().ColumnNumber(), 16);

                var state = ParserState.SeekingVoucher;
                VoucherBuilder? current = null;
                ColumnMap? colMap = null;

                for (int r = firstRow; r <= lastRow; r++)
                {
                    ct.ThrowIfCancellationRequested();

                    var rowTexts = ReadRowNonEmptyCells(ws, r, maxCol);
                    if (rowTexts.Count == 0)
                    {
                        continue;
                    }

                    // 检测新单据标题「采购开单」
                    if (IsVoucherTitleRow(rowTexts))
                    {
                        FinalizeVoucher(current, allVouchers);
                        current = new VoucherBuilder(r);
                        colMap = null;
                        state = ParserState.ParsingHeader;
                        continue;
                    }

                    // 兼容无标题行、直接出现「单号」+「日期」元信息行开启新单据的情况
                    if ((state == ParserState.SeekingVoucher || state == ParserState.ParsingFooter)
                        && ContainsHeaderAnchor(rowTexts))
                    {
                        FinalizeVoucher(current, allVouchers);
                        current = new VoucherBuilder(r);
                        colMap = null;
                        state = ParserState.ParsingHeader;
                        ParseHeaderRow(ws, r, maxCol, rowTexts, current);
                        continue;
                    }

                    if (state == ParserState.ParsingHeader && current is not null)
                    {
                        if (TryBuildColumnMap(rowTexts, out ColumnMap detectedMap))
                        {
                            colMap = detectedMap;
                            state = ParserState.ParsingItems;
                            if (colMap.DeliveryWeightCol < 0 && colMap.RemarkCol < 0)
                            {
                                current.Warnings.Add($"单据 {current.DocNo}（第 {r} 行表头）未包含「备注」或「送货重量」列，公斤计价物料将在核算时标记缺送货重量。");
                            }
                        }
                        else
                        {
                            ParseHeaderRow(ws, r, maxCol, rowTexts, current);
                        }

                        continue;
                    }

                    if (state == ParserState.ParsingItems && current is not null && colMap is not null)
                    {
                        if (IsTotalRow(rowTexts))
                        {
                            if (colMap.QuantityCol > 0
                                && ExcelCellHelper.TryReadDecimal(ws.Cell(r, colMap.QuantityCol), out decimal declaredQty))
                            {
                                current.DeclaredTotalQuantity = FinanceMath.RoundMetric(declaredQty);
                            }

                            state = ParserState.ParsingFooter;
                            continue;
                        }

                        if (IsFooterMetaRow(rowTexts))
                        {
                            ParseFooterRow(ws, r, maxCol, rowTexts, current);
                            state = ParserState.ParsingFooter;
                            continue;
                        }

                        // 若无合计行直接遇到下一个单据的元信息行
                        if (ContainsHeaderAnchor(rowTexts))
                        {
                            FinalizeVoucher(current, allVouchers);
                            current = new VoucherBuilder(r);
                            colMap = null;
                            state = ParserState.ParsingHeader;
                            ParseHeaderRow(ws, r, maxCol, rowTexts, current);
                            continue;
                        }

                        ParsedPurchaseItemRow? item = ParseItemRow(ws, r, current.Items.Count + 1, colMap);
                        if (item is not null)
                        {
                            current.Items.Add(item);
                        }

                        continue;
                    }

                    if (state == ParserState.ParsingFooter && current is not null)
                    {
                        ParseFooterRow(ws, r, maxCol, rowTexts, current);
                    }
                }

                FinalizeVoucher(current, allVouchers);
            }

            if (allVouchers.Count == 0)
            {
                fileWarnings.Add("未在工作簿中识别到任何「采购开单」单据区块，请确认文件格式符合第三方采购开单规范。");
            }

            return new ParsedPurchaseWorkbook(
                filePath,
                Path.GetFileName(filePath),
                sha256,
                allVouchers,
                fileWarnings);
        }
    }

    private static List<(int Col, string Text)> ReadRowNonEmptyCells(IXLWorksheet ws, int row, int maxCol)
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

    private static string CompactLabel(string text) =>
        text.Replace(" ", string.Empty).TrimEnd(':', '：');

    private static bool IsVoucherTitleRow(List<(int Col, string Text)> cells)
    {
        if (cells.Count is 0 or > 2) return false;
        if (cells.Any(c => CompactLabel(c.Text) is "单据类型" or "摘要" or "供应商" or "供应商名称" or "单号" or "日期"))
        {
            return false;
        }

        return cells.Any(c => CompactLabel(c.Text) is "采购开单" or "采购入库单");
    }

    private static bool ContainsHeaderAnchor(List<(int Col, string Text)> cells)
    {
        bool hasDocNo = cells.Any(c => CompactLabel(c.Text) is "单号" or "单据号" or "采购单号");
        bool hasDateOrSup = cells.Any(c => CompactLabel(c.Text) is "日期" or "单据日期" or "供应商" or "供应商名称");
        return hasDocNo && hasDateOrSup;
    }

    private static bool IsTotalRow(List<(int Col, string Text)> cells) =>
        cells.Count > 0 && CompactLabel(cells[0].Text) is "合计" or "总计" or "小计" or "本页合计" or "数量合计" or "金额合计";

    private static bool IsFooterMetaRow(List<(int Col, string Text)> cells) =>
        cells.Any(c => c.Text is "制单人" or "审核人" or "摘要");

    private static void ParseHeaderRow(
        IXLWorksheet ws,
        int row,
        int maxCol,
        List<(int Col, string Text)> cells,
        VoucherBuilder builder)
    {
        foreach ((int col, string label) in cells)
        {
            switch (label)
            {
                case "审核":
                case "已审核":
                case "未审核":
                    builder.AuditStatus = label;
                    break;
                case "日期":
                case "单据日期":
                    IXLCell? dateCell = ExcelCellHelper.FindAdjacentCell(ws, row, col, maxCol);
                    if (dateCell is not null && ExcelCellHelper.TryReadDateOnly(dateCell, out DateOnly parsedDate))
                    {
                        builder.DocDate = parsedDate;
                    }

                    break;
                case "单号":
                case "单据号":
                case "采购单号":
                    string docNo = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(docNo))
                    {
                        builder.DocNo = TextNormalizer.NormalizeDisplay(docNo);
                    }

                    break;
                case "单据类型":
                    string docType = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(docType))
                    {
                        builder.DocType = TextNormalizer.NormalizeDisplay(docType);
                    }

                    break;
                case "供应商":
                case "供应商名称":
                    string supplier = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(supplier))
                    {
                        builder.SupplierRawName = TextNormalizer.NormalizeSupplierName(supplier);
                    }

                    break;
                case "结算单位":
                    string settle = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(settle))
                    {
                        builder.SettlementUnit = TextNormalizer.NormalizeSupplierName(settle);
                    }

                    break;
                case "发票号":
                case "发票号码":
                    string inv = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    if (!string.IsNullOrEmpty(inv))
                    {
                        builder.InvoiceNo = TextNormalizer.NormalizeDisplay(inv);
                    }

                    break;
            }
        }
    }

    private static void ParseFooterRow(
        IXLWorksheet ws,
        int row,
        int maxCol,
        List<(int Col, string Text)> cells,
        VoucherBuilder builder)
    {
        foreach ((int col, string label) in cells)
        {
            switch (label)
            {
                case "制单人":
                    builder.Maker = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    break;
                case "审核人":
                    builder.Auditor = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    break;
                case "摘要":
                    builder.Summary = ExcelCellHelper.FindAdjacentValue(ws, row, col, maxCol);
                    break;
            }
        }
    }

    private static bool TryBuildColumnMap(List<(int Col, string Text)> cells, out ColumnMap map)
    {
        map = new ColumnMap();
        foreach ((int col, string text) in cells)
        {
            string key = text.Replace(" ", string.Empty);
            switch (key)
            {
                case "仓库名称":
                case "仓库":
                    map.WarehouseCol = col;
                    break;
                case "货品名称":
                case "物料名称":
                case "品名":
                    map.MaterialNameCol = col;
                    break;
                case "规格":
                case "规格型号":
                case "图纸编号":
                case "图号":
                    map.SpecCol = col;
                    break;
                case "单位":
                case "计量单位":
                    map.UnitCol = col;
                    break;
                case "数量":
                    map.QuantityCol = col;
                    break;
                case "引用单号":
                case "来源单号":
                case "入库单号":
                    map.RefDocNoCol = col;
                    break;
                case "送货重量":
                case "送货重量(kg)":
                case "送货重量/kg":
                case "实际重量":
                case "单件实重":
                case "单件实际重量":
                case "实重":
                    map.DeliveryWeightCol = col;
                    break;
                case "备注":
                    if (map.RemarkCol < 0) map.RemarkCol = col;
                    break;
            }
        }

        return map.MaterialNameCol > 0 && map.QuantityCol > 0;
    }

    private static ParsedPurchaseItemRow? ParseItemRow(IXLWorksheet ws, int row, int lineOrder, ColumnMap map)
    {
        string warehouse = map.WarehouseCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.WarehouseCol))) : string.Empty;
        string materialName = TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.MaterialNameCol)));
        string spec = map.SpecCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.SpecCol))) : string.Empty;
        string unit = map.UnitCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.UnitCol))) : string.Empty;
        string refDocNo = map.RefDocNoCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.RefDocNoCol))) : string.Empty;
        string remark = map.RemarkCol > 0 ? TextNormalizer.NormalizeDisplay(ExcelCellHelper.ReadText(ws.Cell(row, map.RemarkCol))) : string.Empty;

        IXLCell qtyCell = ws.Cell(row, map.QuantityCol);
        bool hasQtyCell = !qtyCell.IsEmpty() && !string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(qtyCell));

        // 跳过仅含空白或无关符号的空行
        if (string.IsNullOrEmpty(materialName) && string.IsNullOrEmpty(spec) && !hasQtyCell && string.IsNullOrEmpty(refDocNo))
        {
            return null;
        }

        var errors = new List<string>();
        if (string.IsNullOrEmpty(materialName))
        {
            errors.Add("货品名称不能为空");
        }

        decimal qty = 0m;
        if (!ExcelCellHelper.TryReadDecimal(qtyCell, out qty))
        {
            errors.Add("数量格式无效或为空");
        }
        else if (qty == 0m)
        {
            errors.Add("数量不能为 0");
        }
        else
        {
            qty = FinanceMath.RoundMetric(qty);
            if (qty == 0m)
            {
                errors.Add("数量保留 2 位小数后不能为 0");
            }
        }

        decimal? deliveryWeight = null;
        if (map.DeliveryWeightCol > 0)
        {
            IXLCell weightCell = ws.Cell(row, map.DeliveryWeightCol);
            if (ExcelCellHelper.IsFormulaOrValueError(weightCell))
            {
                errors.Add("送货重量存在公式错误（如 #DIV/0! / #N/A）");
            }
            else if (!weightCell.IsEmpty() && !string.IsNullOrWhiteSpace(ExcelCellHelper.ReadText(weightCell)))
            {
                if (ExcelCellHelper.TryReadDecimal(weightCell, out decimal w))
                {
                    if (w < 0m)
                    {
                        errors.Add("送货重量不能为负数");
                    }
                    else if (w > 0m)
                    {
                        decimal rounded = FinanceMath.RoundMetric(w);
                        if (rounded > 0m)
                        {
                            deliveryWeight = rounded;
                        }
                    }
                }
                else
                {
                    errors.Add("送货重量格式无效");
                }
            }
        }

        string effectiveUnit = string.IsNullOrEmpty(unit) ? "件" : unit;
        RemarkPricingParseResult remarkParsed = PurchaseRemarkWeightParser.Parse(remark, effectiveUnit);
        PricingMode? inferredPricingMode;
        string? remarkWarning = null;

        if (remarkParsed.Kind == RemarkPricingKind.WeightPerUnit)
        {
            inferredPricingMode = PricingMode.WeightCappedKg;
            if (!deliveryWeight.HasValue)
            {
                deliveryWeight = remarkParsed.ExtractedWeightKg;
            }
            else if (remarkParsed.ExtractedWeightKg.HasValue && deliveryWeight.Value != remarkParsed.ExtractedWeightKg.Value)
            {
                remarkWarning = $"备注单重（{FinanceMath.FormatMetric(remarkParsed.ExtractedWeightKg.Value)} kg）与「送货重量」列（{FinanceMath.FormatMetric(deliveryWeight.Value)} kg）不一致，已优先采用送货重量列，请核对。";
            }

            if (!string.IsNullOrWhiteSpace(remarkParsed.WarningMessage))
            {
                remarkWarning = string.IsNullOrWhiteSpace(remarkWarning)
                    ? remarkParsed.WarningMessage
                    : $"{remarkWarning}；{remarkParsed.WarningMessage}";
            }
        }
        else if (remarkParsed.Kind == RemarkPricingKind.Empty)
        {
            if (deliveryWeight.HasValue)
            {
                inferredPricingMode = PricingMode.WeightCappedKg;
            }
            else if (map.RemarkCol > 0)
            {
                // 第三方采购开单包含「备注」列且该行备注为空 -> 按数量计价
                inferredPricingMode = PricingMode.FixedUnitPrice;
            }
            else
            {
                // 无「备注」列的历史/自定义仅含送货重量列模板 -> 跟随物料主数据默认计价方式
                inferredPricingMode = null;
            }
        }
        else
        {
            // 其他格式备注：若有显式送货重量列则仍按公斤计价，否则默认按数量计价并在预检过程给出显著提示
            inferredPricingMode = deliveryWeight.HasValue ? PricingMode.WeightCappedKg : PricingMode.FixedUnitPrice;
            remarkWarning = remarkParsed.WarningMessage;
        }

        string? refYm = RefDocMonthExtractor.TryExtract(refDocNo, out YearMonth ym)
            ? ym.ToIsoString()
            : null;

        return new ParsedPurchaseItemRow(
            SourceRowNo: row,
            LineOrder: lineOrder,
            WarehouseName: string.IsNullOrEmpty(warehouse) ? null : warehouse,
            MaterialName: materialName,
            Spec: spec,
            Unit: effectiveUnit,
            Quantity: qty,
            DeliveryWeight: deliveryWeight,
            RefDocNo: refDocNo,
            RefYearMonth: refYm,
            Remark: string.IsNullOrEmpty(remark) ? null : remark,
            ValidationError: errors.Count == 0 ? null : string.Join("；", errors),
            InferredPricingMode: inferredPricingMode,
            RemarkPricingKind: remarkParsed.Kind,
            RemarkWarning: remarkWarning);
    }

    private static void FinalizeVoucher(VoucherBuilder? builder, List<ParsedPurchaseVoucherBlock> output)
    {
        if (builder is null || (builder.Items.Count == 0 && string.IsNullOrEmpty(builder.DocNo)))
        {
            return;
        }

        if (builder.DeclaredTotalQuantity.HasValue)
        {
            decimal actualSum = FinanceMath.RoundMetric(builder.Items.Where(i => i.ValidationError is null).Sum(i => i.Quantity));
            if (actualSum != builder.DeclaredTotalQuantity.Value)
            {
                builder.Warnings.Add(
                    $"单据 {builder.DocNo} 明细数量合计（{FinanceMath.FormatMetric(actualSum)}）与源表「合计」行（{FinanceMath.FormatMetric(builder.DeclaredTotalQuantity.Value)}）不一致，请复核！");
            }
        }

        output.Add(new ParsedPurchaseVoucherBlock(
            HeaderStartRow: builder.HeaderStartRow,
            DocNo: builder.DocNo,
            DocDate: builder.DocDate,
            DocType: builder.DocType,
            SupplierRawName: builder.SupplierRawName,
            SettlementUnit: builder.SettlementUnit,
            InvoiceNo: builder.InvoiceNo,
            AuditStatus: builder.AuditStatus,
            Maker: builder.Maker,
            Auditor: builder.Auditor,
            Summary: builder.Summary,
            DeclaredTotalQuantity: builder.DeclaredTotalQuantity,
            Items: builder.Items,
            Warnings: builder.Warnings));
    }

    private sealed class VoucherBuilder(int headerStartRow)
    {
        public int HeaderStartRow { get; } = headerStartRow;
        public string DocNo { get; set; } = string.Empty;
        public DateOnly? DocDate { get; set; }
        public string? DocType { get; set; }
        public string SupplierRawName { get; set; } = string.Empty;
        public string? SettlementUnit { get; set; }
        public string? InvoiceNo { get; set; }
        public string? AuditStatus { get; set; }
        public string? Maker { get; set; }
        public string? Auditor { get; set; }
        public string? Summary { get; set; }
        public decimal? DeclaredTotalQuantity { get; set; }
        public List<ParsedPurchaseItemRow> Items { get; } = [];
        public List<string> Warnings { get; } = [];
    }

    private sealed class ColumnMap
    {
        public int WarehouseCol { get; set; } = -1;
        public int MaterialNameCol { get; set; } = -1;
        public int SpecCol { get; set; } = -1;
        public int UnitCol { get; set; } = -1;
        public int QuantityCol { get; set; } = -1;
        public int RefDocNoCol { get; set; } = -1;
        public int DeliveryWeightCol { get; set; } = -1;
        public int RemarkCol { get; set; } = -1;
    }
}
