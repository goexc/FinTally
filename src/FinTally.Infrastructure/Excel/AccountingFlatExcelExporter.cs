using System.Globalization;
using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.ValueObjects;
using MiniExcelLib.Core.Attributes;
using MiniExcelLibs;
using MiniExcelLibs.OpenXml;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 功能 3 财务核算明细平铺汇总表导出器（P1-12 分级流式优化）：
/// - ≤ 10,000 行：使用 ClosedXML 输出带边框、冻结表头、自适应列宽的精致财务样式；
/// - &gt; 10,000 行：自动切换 MiniExcel 流式低内存写入（10 万行级内存恒定低占用、秒级完成）。
/// </summary>
public sealed class AccountingFlatExcelExporter : IAccountingFlatExporter
{
    private const int StreamingRowThreshold = 10_000;

    public async Task ExportAsync(
        string outputPath,
        IReadOnlyList<PurchaseDetailView> details,
        PurchaseTotalsSummary totals,
        CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (details.Count > StreamingRowThreshold)
        {
            await ExportStreamingMiniExcelAsync(outputPath, details, totals, ct);
        }
        else
        {
            await Task.Run(() => ExportStyledClosedXml(outputPath, details, totals, ct), ct);
        }
    }

    internal static async Task ExportStreamingMiniExcelAsync(
        string outputPath,
        IReadOnlyList<PurchaseDetailView> details,
        PurchaseTotalsSummary totals,
        CancellationToken ct)
    {
        IEnumerable<Dictionary<string, object?>> StreamRows()
        {
            foreach (PurchaseDetailView item in details)
            {
                ct.ThrowIfCancellationRequested();
                object? computedUnitPriceVal = !string.IsNullOrEmpty(item.ComputedUnitPriceExact)
                    && decimal.TryParse(item.ComputedUnitPriceExact, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedUp)
                    ? FinanceMath.RoundMetric(parsedUp)
                    : null;

                yield return new Dictionary<string, object?>
                {
                    ["单号"] = item.DocNo,
                    ["单据日期"] = item.DocDate.Year >= 1900
                        ? item.DocDate.ToDateTime(TimeOnly.MinValue)
                        : ExcelCellHelper.FormatIsoDate(item.DocDate),
                    ["供应商"] = item.SupplierName,
                    ["发票号"] = item.InvoiceNo ?? string.Empty,
                    ["仓库名称"] = item.WarehouseName ?? string.Empty,
                    ["货品名称"] = item.MaterialName,
                    ["规格(图号)"] = item.Spec,
                    ["单位"] = item.Unit,
                    ["数量"] = item.Quantity,
                    ["引用单号"] = item.RefDocNo,
                    ["匹配年月"] = item.RefYearMonth ?? string.Empty,
                    ["送货重量(kg)"] = item.DeliveryWeight,
                    ["图纸重量(kg)"] = item.AppliedDrawingWeight,
                    ["送货重量-图纸重量"] = item.UnitWeightDeviation,
                    ["超重封顶"] = item.IsOverweightCapped ? "是" : "否",
                    ["适用公斤/固定价"] = item.AppliedUnitPrice,
                    ["含税单价(2位)"] = computedUnitPriceVal,
                    ["金额(非税/2位)"] = item.NetAmount,
                    ["税率"] = item.AppliedTaxRate,
                    ["税额(2位)"] = item.TaxAmount,
                    ["价税合计(2位)"] = item.GrossAmount,
                    ["核算状态"] = item.CalcStatusDisplay
                };
            }

            yield return new Dictionary<string, object?>
            {
                ["单号"] = "合计",
                ["单据日期"] = null,
                ["供应商"] = string.Empty,
                ["发票号"] = string.Empty,
                ["仓库名称"] = string.Empty,
                ["货品名称"] = string.Empty,
                ["规格(图号)"] = string.Empty,
                ["单位"] = string.Empty,
                ["数量"] = totals.TotalQuantity,
                ["引用单号"] = string.Empty,
                ["匹配年月"] = string.Empty,
                ["送货重量(kg)"] = null,
                ["图纸重量(kg)"] = null,
                ["送货重量-图纸重量"] = null,
                ["超重封顶"] = string.Empty,
                ["适用公斤/固定价"] = null,
                ["含税单价(2位)"] = null,
                ["金额(非税/2位)"] = totals.TotalNetAmount,
                ["税率"] = null,
                ["税额(2位)"] = totals.TotalTaxAmount,
                ["价税合计(2位)"] = totals.TotalGrossAmount,
                ["核算状态"] = string.Empty
            };
        }

        var config = new OpenXmlConfiguration
        {
            Culture = CultureInfo.InvariantCulture,
            AutoFilter = false, // 末行包含「合计」汇总行，禁用默认筛选防止排序/筛选吞掉合计行
            DynamicColumns =
            [
                new DynamicExcelColumn("单号") { Format = "@", Width = 20 },
                new DynamicExcelColumn("单据日期")
                {
                    Format = ExcelCellHelper.ExcelDateNumberFormat,
                    Width = 13
                },
                new DynamicExcelColumn("供应商") { Format = "@", Width = 24 },
                new DynamicExcelColumn("发票号") { Format = "@", Width = 18 },
                new DynamicExcelColumn("仓库名称") { Format = "@", Width = 14 },
                new DynamicExcelColumn("货品名称") { Format = "@", Width = 18 },
                new DynamicExcelColumn("规格(图号)") { Format = "@", Width = 22 },
                new DynamicExcelColumn("单位") { Format = "@", Width = 8 },
                new DynamicExcelColumn("数量") { Format = "0.##", Width = 12 },
                new DynamicExcelColumn("引用单号") { Format = "@", Width = 20 },
                new DynamicExcelColumn("匹配年月") { Format = "@", Width = 11 },
                new DynamicExcelColumn("送货重量(kg)") { Format = "0.##", Width = 14 },
                new DynamicExcelColumn("图纸重量(kg)") { Format = "0.##", Width = 14 },
                new DynamicExcelColumn("送货重量-图纸重量") { Format = "0.##", Width = 16 },
                new DynamicExcelColumn("超重封顶") { Format = "@", Width = 10 },
                new DynamicExcelColumn("适用公斤/固定价") { Format = "0.##", Width = 15 },
                new DynamicExcelColumn("含税单价(2位)") { Format = "0.##", Width = 14 },
                new DynamicExcelColumn("金额(非税/2位)") { Format = "#,##0.00", Width = 16 },
                new DynamicExcelColumn("税率") { Format = "0.##%", Width = 10 },
                new DynamicExcelColumn("税额(2位)") { Format = "#,##0.00", Width = 14 },
                new DynamicExcelColumn("价税合计(2位)") { Format = "#,##0.00", Width = 16 },
                new DynamicExcelColumn("核算状态") { Format = "@", Width = 14 }
            ]
        };

        await MiniExcel.SaveAsAsync(outputPath, StreamRows(), sheetName: "财务核算明细", configuration: config, overwriteFile: true, cancellationToken: ct);
    }

    private static void ExportStyledClosedXml(
        string outputPath,
        IReadOnlyList<PurchaseDetailView> details,
        PurchaseTotalsSummary totals,
        CancellationToken ct)
    {
        using var wb = new XLWorkbook();
        IXLWorksheet ws = wb.Worksheets.Add("财务核算明细");
        ws.Style.Font.FontName = "Microsoft YaHei";
        ws.Style.Font.FontSize = 10;

        string[] headers =
        [
            "单号", "单据日期", "供应商", "发票号", "仓库名称",
            "货品名称", "规格(图号)", "单位", "数量", "引用单号", "匹配年月",
            "送货重量(kg)", "图纸重量(kg)", "送货重量-图纸重量", "超重封顶",
            "适用公斤/固定价", "含税单价(2位)", "金额(非税/2位)",
            "税率", "税额(2位)", "价税合计(2位)", "核算状态"
        ];

        for (int c = 0; c < headers.Length; c++)
        {
            IXLCell cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 9), ExcelNumericMetric.Quantity);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 12), ExcelNumericMetric.Weight);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 13), ExcelNumericMetric.Weight);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 14), ExcelNumericMetric.WeightDeviation);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 16), ExcelNumericMetric.BasePrice);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 17), ExcelNumericMetric.UnitPrice);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 18), ExcelNumericMetric.NetAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 19), ExcelNumericMetric.TaxRate);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 20), ExcelNumericMetric.TaxAmount);
        ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 21), ExcelNumericMetric.GrossAmount);

        int row = 2;
        foreach (PurchaseDetailView item in details)
        {
            ct.ThrowIfCancellationRequested();

            SetText(ws.Cell(row, 1), item.DocNo);
            ExcelCellHelper.SetDateCell(ws.Cell(row, 2), item.DocDate);
            SetText(ws.Cell(row, 3), item.SupplierName);
            SetText(ws.Cell(row, 4), item.InvoiceNo ?? string.Empty);
            SetText(ws.Cell(row, 5), item.WarehouseName ?? string.Empty);
            SetText(ws.Cell(row, 6), item.MaterialName);
            SetText(ws.Cell(row, 7), item.Spec);
            SetText(ws.Cell(row, 8), item.Unit);
            SetNum(ws.Cell(row, 9), item.Quantity, "0.##");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 9), ExcelNumericMetric.Quantity);
            SetText(ws.Cell(row, 10), item.RefDocNo);
            SetText(ws.Cell(row, 11), item.RefYearMonth ?? string.Empty);

            if (item.DeliveryWeight.HasValue) SetNum(ws.Cell(row, 12), item.DeliveryWeight.Value, "0.##");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 12), ExcelNumericMetric.Weight);
            if (item.AppliedDrawingWeight.HasValue) SetNum(ws.Cell(row, 13), item.AppliedDrawingWeight.Value, "0.##");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 13), ExcelNumericMetric.Weight);
            if (item.UnitWeightDeviation.HasValue) SetNum(ws.Cell(row, 14), item.UnitWeightDeviation.Value, "0.##");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 14), ExcelNumericMetric.WeightDeviation);

            ws.Cell(row, 15).Value = item.IsOverweightCapped ? "是" : "否";
            ws.Cell(row, 15).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

            if (item.AppliedUnitPrice.HasValue) SetNum(ws.Cell(row, 16), item.AppliedUnitPrice.Value, "0.##");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 16), ExcelNumericMetric.BasePrice);
            if (!string.IsNullOrEmpty(item.ComputedUnitPriceExact)
                && decimal.TryParse(item.ComputedUnitPriceExact, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal exactUp))
            {
                SetNum(ws.Cell(row, 17), FinanceMath.RoundMetric(exactUp), "0.##");
            }
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 17), ExcelNumericMetric.UnitPrice);

            if (item.NetAmount.HasValue) SetNum(ws.Cell(row, 18), item.NetAmount.Value, "#,##0.00");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 18), ExcelNumericMetric.NetAmount);
            if (item.AppliedTaxRate.HasValue) SetNum(ws.Cell(row, 19), item.AppliedTaxRate.Value, "0.##%");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 19), ExcelNumericMetric.TaxRate);
            if (item.TaxAmount.HasValue) SetNum(ws.Cell(row, 20), item.TaxAmount.Value, "#,##0.00");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 20), ExcelNumericMetric.TaxAmount);
            if (item.GrossAmount.HasValue) SetNum(ws.Cell(row, 21), item.GrossAmount.Value, "#,##0.00");
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(row, 21), ExcelNumericMetric.GrossAmount);

            SetText(ws.Cell(row, 22), item.CalcStatusDisplay);
            row++;
        }

        IXLRange totalRowRange = ws.Range(row, 1, row, headers.Length);
        totalRowRange.Style.Font.Bold = true;
        totalRowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC");

        ws.Cell(row, 1).Value = "合计";
        ws.Cell(row, 1).Style.Font.Bold = true;
        SetNum(ws.Cell(row, 9), totals.TotalQuantity, "0.##");
        ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 9), ExcelNumericMetric.Quantity);
        SetNum(ws.Cell(row, 18), totals.TotalNetAmount, "#,##0.00");
        ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 18), ExcelNumericMetric.NetAmount);
        SetNum(ws.Cell(row, 20), totals.TotalTaxAmount, "#,##0.00");
        ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 20), ExcelNumericMetric.TaxAmount);
        SetNum(ws.Cell(row, 21), totals.TotalGrossAmount, "#,##0.00");
        ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(row, 21), ExcelNumericMetric.GrossAmount);

        IXLRange fullRange = ws.Range(1, 1, row, headers.Length);
        fullRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        fullRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;

        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, Math.Min(row, 200));
        // 确保末行「合计」大额数值始终参与自适应列宽计算，杜绝 200+ 行报表合计格出现 ########
        if (row > 200)
        {
            ws.Columns(9, 21).AdjustToContents(row, row);
        }
        if (ws.Column(2).Width < 13) ws.Column(2).Width = 13;

        wb.SaveAs(outputPath);
    }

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
