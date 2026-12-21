using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.Engines;
using FinTally.Domain.Enums;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 功能 4 供应商对账 4-Sheet 彩色差异报告导出器：
/// Sheet 1：对账汇总表（总览指标 + 差异分类统计 + 预警信息）
/// Sheet 2：差异明细表（仅列不匹配项，按差异类型分色高亮）
/// Sheet 3：按规格汇总对比表（按图纸编号聚合双方数量与 4 位金额及净差额）
/// Sheet 4：全量比对底稿（含完全一致/尾差通过/全部差异，便于归档留底）
/// </summary>
public sealed class ReconciliationReportExporter : IReconciliationReportExporter
{
    public Task Export4SheetReportAsync(
        string outputPath,
        ReconciliationRunOutcome outcome,
        CancellationToken ct = default)
    {
        return Task.Run(() => ExportInternal(outputPath, outcome, ct), ct);
    }

    private static void ExportInternal(
        string outputPath,
        ReconciliationRunOutcome outcome,
        CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var wb = new XLWorkbook();
        BuildSummarySheet(wb, outcome);
        BuildDetailSheet(
            wb,
            sheetName: "差异明细表",
            lines: outcome.Result.Lines
                .Where(l => l.MatchStatus is not (ReconcileMatchStatus.Matched or ReconcileMatchStatus.MatchedTolerance))
                .ToList(),
            ct);
        BuildSpecSummarySheet(wb, outcome.Result.SpecSummaries, ct);
        BuildDetailSheet(wb, sheetName: "全量比对底稿", lines: outcome.Result.Lines, ct);

        wb.SaveAs(outputPath);
    }

    private static void BuildSummarySheet(XLWorkbook wb, ReconciliationRunOutcome outcome)
    {
        IXLWorksheet ws = wb.Worksheets.Add("对账汇总表");
        ws.Style.Font.FontName = "Microsoft YaHei";
        ws.Style.Font.FontSize = 10;

        ws.Range(1, 1, 1, 4).Merge();
        ws.Cell(1, 1).Value = "FinTally 供应商交货明细对账汇总报告";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        ws.Row(1).Height = 28;

        var s = outcome.Session;
        var r = outcome.Result;

        (string Label, object Value, string? NumFmt, ExcelNumericMetric? Metric)[] kpis =
        [
            ("对账会话号", s.SessionNo, null, null),
            ("对账供应商", outcome.SupplierName, null, null),
            ("对账单据日期范围", $"{ExcelCellHelper.FormatIsoDate(s.DateFrom)} 至 {ExcelCellHelper.FormatIsoDate(s.DateTo)}", null, null),
            ("供应商回传文件", s.SupplierFileName, null, null),
            ("金额容差阈值 (元)", s.ToleranceAmount, "#,##0.0000", ExcelNumericMetric.BasePrice),
            ("我方采购明细笔数", r.InternalCount, "#,##0", ExcelNumericMetric.Quantity),
            ("供应商交货明细笔数", r.SupplierCount, "#,##0", ExcelNumericMetric.Quantity),
            ("完全一致笔数", r.MatchedCount, "#,##0", ExcelNumericMetric.Quantity),
            ("尾差通过笔数", r.ToleranceMatchedCount, "#,##0", ExcelNumericMetric.Quantity),
            ("存在差异笔数", r.DiscrepancyCount, "#,##0", ExcelNumericMetric.DiffAmount),
            ("我方价税合计 (4位)", r.InternalGrossTotal, "#,##0.0000", ExcelNumericMetric.GrossAmount),
            ("供应商价税合计 (4位)", r.SupplierGrossTotal, "#,##0.0000", ExcelNumericMetric.GrossAmount),
            ("价税合计净差额 (供应商 - 我方)", r.DiffGrossTotal, "#,##0.0000", ExcelNumericMetric.DiffAmount)
        ];

        int row = 3;
        foreach ((string label, object val, string? fmt, ExcelNumericMetric? metric) in kpis)
        {
            ws.Cell(row, 1).Value = label;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F5F9");

            IXLCell vCell = ws.Cell(row, 2);
            if (val is decimal dec) vCell.Value = dec;
            else if (val is int iv) vCell.Value = iv;
            else vCell.Value = val.ToString() ?? string.Empty;

            if (!string.IsNullOrEmpty(fmt))
            {
                vCell.Style.NumberFormat.Format = fmt;
                vCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            }

            if (metric.HasValue)
            {
                ExcelNumericColumnPalette.ApplyDataCell(vCell, metric.Value);
            }

            row++;
        }

        ws.Range(3, 1, row - 1, 2).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(3, 1, row - 1, 2).Style.Border.InsideBorder = XLBorderStyleValues.Thin;

        // 按差异类型统计
        row += 2;
        ws.Cell(row, 1).Value = "差异分类统计";
        ws.Cell(row, 1).Style.Font.Bold = true;
        ws.Cell(row, 1).Style.Font.FontSize = 11;
        row++;

        ws.Cell(row, 1).Value = "比对结果类型";
        ws.Cell(row, 2).Value = "明细笔数";
        ws.Range(row, 1, row, 2).Style.Font.Bold = true;
        ws.Range(row, 1, row, 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
        int statStart = row;
        row++;

        foreach (IGrouping<ReconcileMatchStatus, ReconcileLineResult> g in r.Lines.GroupBy(x => x.MatchStatus).OrderBy(x => x.Key))
        {
            ws.Cell(row, 1).Value = FormatStatusLabel(g.Key);
            ws.Cell(row, 2).Value = g.Count();
            ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            ws.Range(row, 1, row, 2).Style.Fill.BackgroundColor = GetStatusColor(g.Key);
            row++;
        }

        ws.Range(statStart, 1, row - 1, 2).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(statStart, 1, row - 1, 2).Style.Border.InsideBorder = XLBorderStyleValues.Thin;

        if (outcome.Warnings.Count > 0)
        {
            row += 2;
            ws.Cell(row, 1).Value = "对账预警与表头核验提示";
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#B45309");
            row++;
            foreach (string w in outcome.Warnings)
            {
                ws.Cell(row, 1).Value = "• " + w;
                ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#92400E");
                row++;
            }
        }

        ws.Column(1).Width = 30;
        ws.Column(2).Width = 36;
    }

    private static void BuildDetailSheet(
        XLWorkbook wb,
        string sheetName,
        IReadOnlyList<ReconcileLineResult> lines,
        CancellationToken ct)
    {
        IXLWorksheet ws = wb.Worksheets.Add(sheetName);
        ws.Style.Font.FontName = "Microsoft YaHei";
        ws.Style.Font.FontSize = 10;

        string[] headers =
        [
            "比对结果", "匹配方式", "单号", "引用单号", "货品名称", "规格(图号)",
            "我方数量", "供应商数量", "我方送货重", "供应商送货重",
            "我方偏差重", "供应商偏差重",
            "我方价税合计(4位)", "供应商价税合计(4位)", "金额差额(供-我)",
            "差异详情说明"
        ];

        for (int c = 0; c < headers.Length; c++)
        {
            IXLCell cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 7), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 8), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 9), ExcelNumericMetric.Weight);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 10), ExcelNumericMetric.Weight);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 11), ExcelNumericMetric.WeightDeviation);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 12), ExcelNumericMetric.WeightDeviation);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 13), ExcelNumericMetric.GrossAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 14), ExcelNumericMetric.GrossAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 15), ExcelNumericMetric.DiffAmount);

        int row = 2;
        foreach (ReconcileLineResult line in lines)
        {
            ct.ThrowIfCancellationRequested();

            ws.Range(row, 1, row, headers.Length).Style.Fill.BackgroundColor = GetStatusColor(line.MatchStatus);

            ws.Cell(row, 1).Value = FormatStatusLabel(line.MatchStatus);
            ws.Cell(row, 2).Value = line.MatchType switch
            {
                ReconcileMatchType.ExactKey => "精确键",
                ReconcileMatchType.FallbackKey => "降级键(需复核)",
                _ => "未匹配"
            };
            SetText(ws.Cell(row, 3), line.DocNo);
            SetText(ws.Cell(row, 4), line.RefDocNo);
            SetText(ws.Cell(row, 5), line.MaterialName);
            SetText(ws.Cell(row, 6), line.Spec);

            if (line.InternalRow is not null) SetNum(ws.Cell(row, 7), line.InternalRow.Quantity, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 7), ExcelNumericMetric.Quantity);
            if (line.SupplierRow is not null) SetNum(ws.Cell(row, 8), line.SupplierRow.Quantity, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 8), ExcelNumericMetric.Quantity);
            if (line.InternalRow?.DeliveryWeight is decimal iw) SetNum(ws.Cell(row, 9), iw, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 9), ExcelNumericMetric.Weight);
            if (line.SupplierRow?.DeliveryWeight is decimal sw) SetNum(ws.Cell(row, 10), sw, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 10), ExcelNumericMetric.Weight);
            if (line.InternalRow?.UnitWeightDeviation is decimal id) SetNum(ws.Cell(row, 11), id, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 11), ExcelNumericMetric.WeightDeviation);
            if (line.SupplierRow?.UnitWeightDeviation is decimal sd) SetNum(ws.Cell(row, 12), sd, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 12), ExcelNumericMetric.WeightDeviation);
            if (line.InternalRow?.GrossAmount is decimal ig) SetNum(ws.Cell(row, 13), ig, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 13), ExcelNumericMetric.GrossAmount);
            if (line.SupplierRow?.GrossAmount is decimal sg) SetNum(ws.Cell(row, 14), sg, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 14), ExcelNumericMetric.GrossAmount);
            if (line.DiffGross is decimal dg) SetNum(ws.Cell(row, 15), dg, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 15), ExcelNumericMetric.DiffAmount);

            SetText(ws.Cell(row, 16), line.DiffSummary);
            row++;
        }

        int lastRow = Math.Max(1, row - 1);
        ws.Range(1, 1, lastRow, headers.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(1, 1, lastRow, headers.Length).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, Math.Min(lastRow, 200));
    }

    private static void BuildSpecSummarySheet(
        XLWorkbook wb,
        IReadOnlyList<ReconcileSpecSummary> summaries,
        CancellationToken ct)
    {
        IXLWorksheet ws = wb.Worksheets.Add("按规格汇总对比表");
        ws.Style.Font.FontName = "Microsoft YaHei";
        ws.Style.Font.FontSize = 10;

        string[] headers =
        [
            "规格(图纸编号)", "货品名称", "我方笔数", "供应商笔数",
            "我方总数量", "供应商总数量", "数量差(供-我)",
            "我方价税合计(4位)", "供应商价税合计(4位)", "金额差额(供-我)", "差异明细行数"
        ];

        for (int c = 0; c < headers.Length; c++)
        {
            IXLCell cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 3), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 4), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 5), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 6), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 7), ExcelNumericMetric.DiffAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 8), ExcelNumericMetric.GrossAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 9), ExcelNumericMetric.GrossAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 10), ExcelNumericMetric.DiffAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 11), ExcelNumericMetric.DiffAmount);

        int row = 2;
        foreach (ReconcileSpecSummary s in summaries)
        {
            ct.ThrowIfCancellationRequested();

            if (s.DiscrepancyLineCount > 0 || s.DiffGross != 0m || s.DiffQty != 0m)
            {
                ws.Range(row, 1, row, headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF2F2");
            }

            SetText(ws.Cell(row, 1), s.SpecDisplay);
            SetText(ws.Cell(row, 2), s.MaterialName);
            ws.Cell(row, 3).Value = s.InternalLineCount;
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 3), ExcelNumericMetric.Quantity);
            ws.Cell(row, 4).Value = s.SupplierLineCount;
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 4), ExcelNumericMetric.Quantity);
            SetNum(ws.Cell(row, 5), s.InternalTotalQty, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 5), ExcelNumericMetric.Quantity);
            SetNum(ws.Cell(row, 6), s.SupplierTotalQty, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 6), ExcelNumericMetric.Quantity);
            SetNum(ws.Cell(row, 7), s.DiffQty, "0.######");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 7), ExcelNumericMetric.DiffAmount);
            SetNum(ws.Cell(row, 8), s.InternalTotalGross, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 8), ExcelNumericMetric.GrossAmount);
            SetNum(ws.Cell(row, 9), s.SupplierTotalGross, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 9), ExcelNumericMetric.GrossAmount);
            SetNum(ws.Cell(row, 10), s.DiffGross, "#,##0.0000");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 10), ExcelNumericMetric.DiffAmount);
            ws.Cell(row, 11).Value = s.DiscrepancyLineCount;
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 11), ExcelNumericMetric.DiffAmount);

            row++;
        }

        int lastRow = Math.Max(1, row - 1);
        ws.Range(1, 1, lastRow, headers.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        ws.Range(1, 1, lastRow, headers.Length).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, Math.Min(lastRow, 200));
    }

    private static string FormatStatusLabel(ReconcileMatchStatus status) => status switch
    {
        ReconcileMatchStatus.Matched => "完全一致",
        ReconcileMatchStatus.MatchedTolerance => "尾差通过",
        ReconcileMatchStatus.QtyDiff => "数量不符",
        ReconcileMatchStatus.WeightDiff => "送货重量不符",
        ReconcileMatchStatus.DeviationDiff => "图纸/偏差重量不符",
        ReconcileMatchStatus.PriceOrAmountDiff => "单价/金额不符",
        ReconcileMatchStatus.SupplierOnly => "供应商多出(我方漏记)",
        ReconcileMatchStatus.InternalOnly => "我方多出(供应商漏报)",
        ReconcileMatchStatus.DuplicateInFile => "供应商文件内重复",
        _ => status.ToString()
    };

    private static XLColor GetStatusColor(ReconcileMatchStatus status) => status switch
    {
        ReconcileMatchStatus.Matched => XLColor.FromHtml("#ECFDF5"),
        ReconcileMatchStatus.MatchedTolerance => XLColor.FromHtml("#EFF6FF"),
        ReconcileMatchStatus.QtyDiff or ReconcileMatchStatus.WeightDiff or ReconcileMatchStatus.DeviationDiff => XLColor.FromHtml("#FFF7ED"),
        ReconcileMatchStatus.PriceOrAmountDiff => XLColor.FromHtml("#FEF2F2"),
        ReconcileMatchStatus.SupplierOnly => XLColor.FromHtml("#F5F3FF"),
        ReconcileMatchStatus.InternalOnly => XLColor.FromHtml("#FEFCE8"),
        ReconcileMatchStatus.DuplicateInFile => XLColor.FromHtml("#FCE7F3"),
        _ => XLColor.White
    };

    private static void SetText(IXLCell cell, string val)
    {
        cell.Style.NumberFormat.Format = "@";
        cell.Value = val;
    }

    private static void SetNum(IXLCell cell, decimal val, string fmt)
    {
        cell.Value = val;
        cell.Style.NumberFormat.Format = fmt;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }
}
