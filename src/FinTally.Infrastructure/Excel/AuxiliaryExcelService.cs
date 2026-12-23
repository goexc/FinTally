using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 预检异常/冲突清单导出器 (P2-6) 与批量送货重量表解析器 (P2-7)。
/// </summary>
public sealed class AuxiliaryExcelService : IImportIssuesExporter, IDeliveryWeightBatchParser
{
    public Task ExportPurchaseIssuesAsync(
        string outputPath,
        PurchaseImportPreview preview,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureDir(outputPath);
            using var wb = new XLWorkbook();
            IXLWorksheet ws = wb.Worksheets.Add("采购导入异常与冲突清单");
            ws.Style.Font.FontName = "Microsoft YaHei";
            ws.Style.Font.FontSize = 10;

            string[] headers = ["行号", "分桶状态", "单号", "引用单号", "供应商", "货品名称", "规格", "新数量", "新送货重", "备注原文", "计价方式", "库中原数量", "库中原实重", "原因/备注提示"];
            for (int c = 0; c < headers.Length; c++)
            {
                ws.Cell(1, c + 1).Value = headers[c];
                ws.Cell(1, c + 1).Style.Font.Bold = true;
                ws.Cell(1, c + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            }

            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 8), ExcelNumericMetric.Quantity);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 9), ExcelNumericMetric.Weight);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 12), ExcelNumericMetric.Quantity);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 13), ExcelNumericMetric.Weight);

            int r = 2;
            foreach (PurchasePreviewItem item in preview.Items.Where(i => i.Bucket != ImportRowBucket.New || !string.IsNullOrWhiteSpace(i.RemarkWarning)))
            {
                ct.ThrowIfCancellationRequested();
                if (item.Bucket == ImportRowBucket.Invalid)
                {
                    ws.Range(r, 1, r, headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF2F2");
                }
                else if (item.Bucket == ImportRowBucket.Conflict)
                {
                    ws.Range(r, 1, r, headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFF7ED");
                }
                else if (!string.IsNullOrWhiteSpace(item.RemarkWarning))
                {
                    ws.Range(r, 1, r, headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFFBEB");
                }

                ws.Cell(r, 1).Value = item.SourceRowNo;
                ws.Cell(r, 2).Value = item.Bucket.ToDisplayText();
                ws.Cell(r, 3).Value = item.DocNo;
                ws.Cell(r, 4).Value = item.RefDocNo;
                ws.Cell(r, 5).Value = item.SupplierResolvedName;
                ws.Cell(r, 6).Value = item.MaterialName;
                ws.Cell(r, 7).Value = item.Spec;
                ws.Cell(r, 8).Value = FinanceMath.RoundMetric(item.Quantity);
                ws.Cell(r, 8).Style.NumberFormat.Format = "0.##";
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 8), ExcelNumericMetric.Quantity);
                if (item.DeliveryWeight.HasValue)
                {
                    ws.Cell(r, 9).Value = FinanceMath.RoundMetric(item.DeliveryWeight.Value);
                    ws.Cell(r, 9).Style.NumberFormat.Format = "0.##";
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 9), ExcelNumericMetric.Weight);
                ws.Cell(r, 10).Value = item.Remark ?? string.Empty;
                ws.Cell(r, 11).Value = item.InferredPricingMode switch
                {
                    PricingMode.WeightCappedKg => "按公斤计价",
                    PricingMode.FixedUnitPrice => "按数量计价",
                    _ => "随物料规则"
                };
                if (item.ExistingSnapshot is not null)
                {
                    ws.Cell(r, 12).Value = FinanceMath.RoundMetric(item.ExistingSnapshot.Quantity);
                    ws.Cell(r, 12).Style.NumberFormat.Format = "0.##";
                    if (item.ExistingSnapshot.DeliveryWeight.HasValue)
                    {
                        ws.Cell(r, 13).Value = FinanceMath.RoundMetric(item.ExistingSnapshot.DeliveryWeight.Value);
                        ws.Cell(r, 13).Style.NumberFormat.Format = "0.##";
                    }
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 12), ExcelNumericMetric.Quantity);
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 13), ExcelNumericMetric.Weight);

                string combinedReason = string.IsNullOrWhiteSpace(item.RemarkWarning)
                    ? item.Reason
                    : string.IsNullOrWhiteSpace(item.Reason) ? item.RemarkWarning : $"{item.Reason}；{item.RemarkWarning}";
                ws.Cell(r, 14).Value = combinedReason;

                r++;
            }

            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents();
            wb.SaveAs(outputPath);
        }, ct);
    }

    public Task ExportMaterialIssuesAsync(
        string outputPath,
        MaterialImportPreview preview,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureDir(outputPath);
            using var wb = new XLWorkbook();

            IXLWorksheet ws1 = wb.Worksheets.Add("物料行校验问题");
            ws1.Style.Font.FontName = "Microsoft YaHei";
            ws1.Style.Font.FontSize = 10;
            string[] h1 = ["行号", "供应商", "货品名称", "规格型号", "图纸重量", "批准单价", "税率", "起始日期", "终止日期", "作废", "校验错误", "提醒"];
            for (int c = 0; c < h1.Length; c++)
            {
                ws1.Cell(1, c + 1).Value = h1[c];
                ws1.Cell(1, c + 1).Style.Font.Bold = true;
                ws1.Cell(1, c + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            }

            ExcelNumericColumnPalette.ApplyHeader(ws1.Cell(1, 5), ExcelNumericMetric.Weight);
            ExcelNumericColumnPalette.ApplyHeader(ws1.Cell(1, 6), ExcelNumericMetric.BasePrice);
            ExcelNumericColumnPalette.ApplyHeader(ws1.Cell(1, 7), ExcelNumericMetric.TaxRate);

            int r1 = 2;
            foreach (ParsedMaterialPriceRow row in preview.Rows.Where(x =>
                         !string.IsNullOrWhiteSpace(x.ValidationError) || !string.IsNullOrWhiteSpace(x.AdvisoryWarning) || x.IsVoided || !x.UnitPrice.HasValue))
            {
                ct.ThrowIfCancellationRequested();
                ws1.Cell(r1, 1).Value = row.SourceRowNo;
                ws1.Cell(r1, 2).Value = row.SupplierRawName;
                ws1.Cell(r1, 3).Value = row.MaterialName;
                ws1.Cell(r1, 4).Value = row.RawSpecText;
                ws1.Cell(r1, 5).Value = FinanceMath.RoundMetric(row.DrawingWeight);
                ws1.Cell(r1, 5).Style.NumberFormat.Format = "0.##";
                ExcelNumericColumnPalette.ApplyDataCell(ws1.Cell(r1, 5), ExcelNumericMetric.Weight);
                if (row.UnitPrice.HasValue)
                {
                    ws1.Cell(r1, 6).Value = FinanceMath.RoundMetric(row.UnitPrice.Value);
                    ws1.Cell(r1, 6).Style.NumberFormat.Format = "0.##";
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws1.Cell(r1, 6), ExcelNumericMetric.BasePrice);
                if (row.TaxRate.HasValue)
                {
                    ws1.Cell(r1, 7).Value = row.TaxRate.Value;
                    ws1.Cell(r1, 7).Style.NumberFormat.Format = "0.##%";
                }
                ExcelNumericColumnPalette.ApplyDataCell(ws1.Cell(r1, 7), ExcelNumericMetric.TaxRate);
                if (row.EffectiveFrom.HasValue) ExcelCellHelper.SetDateCell(ws1.Cell(r1, 8), row.EffectiveFrom.Value);
                if (row.EffectiveTo.HasValue) ExcelCellHelper.SetDateCell(ws1.Cell(r1, 9), row.EffectiveTo.Value);
                ws1.Cell(r1, 10).Value = row.IsVoided ? "是" : "否";
                ws1.Cell(r1, 11).Value = row.ValidationError ?? "";
                ws1.Cell(r1, 12).Value = row.AdvisoryWarning ?? "";
                r1++;
            }

            ws1.SheetView.FreezeRows(1);
            ws1.Columns().AdjustToContents();
            if (ws1.Column(8).Width < 13) ws1.Column(8).Width = 13;
            if (ws1.Column(9).Width < 13) ws1.Column(9).Width = 13;

            IXLWorksheet ws2 = wb.Worksheets.Add("区间重叠冲突");
            ws2.Style.Font.FontName = "Microsoft YaHei";
            ws2.Style.Font.FontSize = 10;
            string[] h2 = ["供应商", "规格型号", "冲突来源1", "冲突来源2", "重叠起始", "重叠终止", "冲突详情"];
            for (int c = 0; c < h2.Length; c++)
            {
                ws2.Cell(1, c + 1).Value = h2[c];
                ws2.Cell(1, c + 1).Style.Font.Bold = true;
                ws2.Cell(1, c + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
            }

            int r2 = 2;
            foreach (DateRangeConflict conflict in preview.RangeCheckReport.Conflicts)
            {
                ws2.Cell(r2, 1).Value = conflict.SupplierDisplay;
                ws2.Cell(r2, 2).Value = conflict.SpecDisplay;
                ws2.Cell(r2, 3).Value = conflict.FirstSourceTag;
                ws2.Cell(r2, 4).Value = conflict.SecondSourceTag;
                ExcelCellHelper.SetDateCell(ws2.Cell(r2, 5), conflict.OverlapFrom);
                ExcelCellHelper.SetDateCell(ws2.Cell(r2, 6), conflict.OverlapTo);
                ws2.Cell(r2, 7).Value = conflict.Message;
                r2++;
            }

            ws2.Columns().AdjustToContents();
            if (ws2.Column(5).Width < 13) ws2.Column(5).Width = 13;
            if (ws2.Column(6).Width < 13) ws2.Column(6).Width = 13;
            wb.SaveAs(outputPath);
        }, ct);
    }

    public Task<(IReadOnlyList<ParsedWeightPatchRow> Rows, IReadOnlyList<string> Warnings)> ParseAsync(
        string filePath,
        CancellationToken ct = default)
    {
        return Task.Run<(IReadOnlyList<ParsedWeightPatchRow>, IReadOnlyList<string>)>(() =>
        {
            (XLWorkbook wb, _) = ExcelCellHelper.OpenWorkbookReadOnly(filePath);
            using (wb)
            {
                var rows = new List<ParsedWeightPatchRow>();
                var warnings = new List<string>();
                IXLWorksheet ws = wb.Worksheets.First();
                IXLRange? used = ws.RangeUsed();
                if (used is null)
                {
                    warnings.Add("送货重量补录表为空。");
                    return (rows, warnings);
                }

                int firstRow = used.FirstRow().RowNumber();
                int lastRow = used.LastRow().RowNumber();
                int maxCol = used.LastColumn().ColumnNumber();

                int docCol = -1, refCol = -1, matCol = -1, specCol = -1, weightCol = -1, keyCol = -1;
                int headerRow = firstRow;

                for (int r = firstRow; r <= Math.Min(lastRow, firstRow + 5); r++)
                {
                    int rowDocCol = -1, rowRefCol = -1, rowMatCol = -1, rowSpecCol = -1, rowWeightCol = -1, rowKeyCol = -1;
                    for (int c = 1; c <= maxCol; c++)
                    {
                        string h = ExcelCellHelper.ReadNormalizedHeader(ws.Cell(r, c)).Replace(" ", string.Empty);
                        if (h is "单号" or "单据号" or "采购单号") rowDocCol = c;
                        else if (h is "引用单号" or "来源单号") rowRefCol = c;
                        else if (h is "货品名称" or "物料名称" or "品名") rowMatCol = c;
                        else if (h is "规格" or "规格型号" or "规格(图号)" or "图纸编号" or "图号") rowSpecCol = c;
                        else if (h is "送货重量" or "送货重量(kg)" or "送货重量/kg" or "实际重量" or "单件实际重量" or "单件实重" or "实重" or "新送货重") rowWeightCol = c;
                        else if (h is "业务键" or "BusinessKey") rowKeyCol = c;
                    }

                    if (rowWeightCol > 0 && (rowKeyCol > 0 || (rowDocCol > 0 && rowMatCol > 0)))
                    {
                        docCol = rowDocCol;
                        refCol = rowRefCol;
                        matCol = rowMatCol;
                        specCol = rowSpecCol;
                        weightCol = rowWeightCol;
                        keyCol = rowKeyCol;
                        headerRow = r;
                        break;
                    }
                }

                if (weightCol <= 0 || (keyCol <= 0 && (docCol <= 0 || matCol <= 0)))
                {
                    warnings.Add("表头未识别：请包含「单号」「引用单号」「货品名称」「规格」「送货重量」列（或「业务键」「送货重量」列）。");
                    return (rows, warnings);
                }

                for (int r = headerRow + 1; r <= lastRow; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    IXLCell wCell = ws.Cell(r, weightCol);
                    string rawWeightText = ExcelCellHelper.ReadText(wCell);
                    if (string.IsNullOrWhiteSpace(rawWeightText))
                    {
                        continue;
                    }

                    if (!ExcelCellHelper.TryReadDecimal(wCell, out decimal weight) || weight <= 0m)
                    {
                        warnings.Add($"第 {r} 行送货重量「{rawWeightText}」无效或未大于 0，已跳过。");
                        continue;
                    }

                    string key = keyCol > 0
                        ? TextNormalizer.NormalizeKeySegment(ExcelCellHelper.ReadText(ws.Cell(r, keyCol)))
                        : TextNormalizer.BuildPurchaseBusinessKey(
                            ExcelCellHelper.ReadText(ws.Cell(r, docCol)),
                            refCol > 0 ? ExcelCellHelper.ReadText(ws.Cell(r, refCol)) : string.Empty,
                            ExcelCellHelper.ReadText(ws.Cell(r, matCol)),
                            specCol > 0 ? ExcelCellHelper.ReadText(ws.Cell(r, specCol)) : string.Empty);

                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        rows.Add(new ParsedWeightPatchRow(r, key, FinanceMath.RoundMetric(weight)));
                    }
                }

                return (rows, warnings);
            }
        }, ct);
    }

    private static void EnsureDir(string outputPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }
}
