using ClosedXML.Excel;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Domain.ValueObjects;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 一键生成标准示例模板（财务物料价格表模板与标准采购开单模板，均使用脱敏示例数据）。
/// </summary>
public sealed class ExcelTemplateGenerator : IExcelTemplateGenerator
{
    // 物料价格表 15 列：兼顾中英文表头、典型字段存储长度（如 14 字供应商全称、20 位图号、YYYY-MM-DD 日期及留空备注列）
    private static readonly double[] MaterialMinColumnWidths =
    [
        10, // 序号
        14, // 下发日期 (YYYY-MM-DD)
        28, // 供应商（工商全称/简称）
        22, // 货品名称
        24, // 规格型号（图号）
        16, // 图纸重量/kg
        18, // 批准价格元/kg
        14, // 起始日期 (YYYY-MM-DD)
        14, // 终止日期 (YYYY-MM-DD)
        24, // 备注（价格备注）
        22, // 供应商  是否同意
        14, // 同意时间 (YYYY-MM-DD)
        20, // 备注（确认备注，模板留空仍需足够录入空间）
        10, // 税率
        14  // 计价方式
    ];

    private static readonly double[] MaterialMaxColumnWidths =
    [
        14, 18, 44, 38, 40, 22, 24, 18, 18, 45, 28, 18, 45, 14, 18
    ];

    private readonly IFormatAExcelCodec _standardVoucherCodec;

    public ExcelTemplateGenerator(IFormatAExcelCodec? standardVoucherCodec = null)
    {
        _standardVoucherCodec = standardVoucherCodec ?? new FormatABlockCodec();
    }

    public Task GenerateMaterialTemplateAsync(string outputPath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureParentDir(outputPath);
            using var wb = new XLWorkbook();
            IXLWorksheet ws = wb.Worksheets.Add("物料价格表");
            ws.Style.Font.FontName = "Microsoft YaHei";
            ws.Style.Font.FontSize = 10;

            string[] headers =
            [
                "序号", "下发日期", "供应商", "货品名称", "规格型号",
                "图纸重量/kg", "批准价格元/kg", "起始日期", "终止日期", "备注",
                "供应商  是否同意", "同意时间", "备注", "税率", "计价方式"
            ];

            // 预置日期列格式为 yyyy-mm-dd，用户在后续空行录入日期时自动按 YYYY-MM-DD 显示
            foreach (int dateCol in new[] { 2, 8, 9, 12 })
            {
                ws.Column(dateCol).Style.NumberFormat.Format = ExcelCellHelper.ExcelDateNumberFormat;
            }

            for (int c = 0; c < headers.Length; c++)
            {
                IXLCell cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#D6DCE5");
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 6), ExcelNumericMetric.Weight);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 7), ExcelNumericMetric.BasePrice);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(1, 14), ExcelNumericMetric.TaxRate);

            // 示例行 1：公斤封顶计价（使用脱敏示例客户与图号）
            ws.Cell(2, 1).Value = "101";
            ExcelCellHelper.SetDateCell(ws.Cell(2, 2), new DateOnly(2026, 1, 5));
            ws.Cell(2, 3).Value = "示例机械";
            ws.Cell(2, 4).Value = "示例焊合件A";
            ws.Cell(2, 5).Style.NumberFormat.Format = "@";
            ws.Cell(2, 5).Value = "DEMO-SPEC-001";
            ws.Cell(2, 6).Value = 1.44m;
            ws.Cell(2, 6).Style.NumberFormat.Format = "0.##";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(2, 6), ExcelNumericMetric.Weight);
            ws.Cell(2, 7).Value = 10.55m;
            ws.Cell(2, 7).Style.NumberFormat.Format = "0.##";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(2, 7), ExcelNumericMetric.BasePrice);
            ExcelCellHelper.SetDateCell(ws.Cell(2, 8), new DateOnly(2026, 1, 1));
            ExcelCellHelper.SetDateCell(ws.Cell(2, 9), new DateOnly(2026, 12, 31));
            ws.Cell(2, 10).Value = "2026年度协议价";
            ws.Cell(2, 11).Value = "同意";
            ExcelCellHelper.SetDateCell(ws.Cell(2, 12), new DateOnly(2026, 1, 6));
            ws.Cell(2, 13).Value = "";
            ws.Cell(2, 14).Value = "13%";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(2, 14), ExcelNumericMetric.TaxRate);
            ws.Cell(2, 15).Value = "公斤封顶";

            // 示例行 2：按件固定单价（使用脱敏示例客户与图号）
            ws.Cell(3, 1).Value = "102";
            ExcelCellHelper.SetDateCell(ws.Cell(3, 2), new DateOnly(2026, 1, 5));
            ws.Cell(3, 3).Value = "示例橡塑科技有限公司";
            ws.Cell(3, 4).Value = "示例密封件B";
            ws.Cell(3, 5).Style.NumberFormat.Format = "@";
            ws.Cell(3, 5).Value = "DEMO-SPEC-002";
            ws.Cell(3, 6).Value = 0m;
            ws.Cell(3, 6).Style.NumberFormat.Format = "0.##";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(3, 6), ExcelNumericMetric.Weight);
            ws.Cell(3, 7).Value = 12.80m;
            ws.Cell(3, 7).Style.NumberFormat.Format = "0.##";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(3, 7), ExcelNumericMetric.BasePrice);
            ExcelCellHelper.SetDateCell(ws.Cell(3, 8), new DateOnly(2026, 1, 1));
            ExcelCellHelper.SetDateCell(ws.Cell(3, 9), new DateOnly(2026, 12, 31));
            ws.Cell(3, 10).Value = "按件固定含税价";
            ws.Cell(3, 11).Value = "同意";
            ExcelCellHelper.SetDateCell(ws.Cell(3, 12), new DateOnly(2026, 1, 6));
            ws.Cell(3, 13).Value = "";
            ws.Cell(3, 14).Value = "13%";
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(3, 14), ExcelNumericMetric.TaxRate);
            ws.Cell(3, 15).Value = "按件固定";

            ws.Range(1, 1, 3, headers.Length).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            ws.Range(1, 1, 3, headers.Length).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            ExcelCellHelper.ApplyAdaptiveColumnWidths(ws, MaterialMinColumnWidths, MaterialMaxColumnWidths);
            ws.SheetView.FreezeRows(1);

            wb.SaveAs(outputPath);
        }, ct);
    }

    /// <summary>
    /// 生成本应用统一规范的「标准采购开单」示例模板（15 列固定结构含税率，使用脱敏示例数据，与导出/回读完全对称）。
    /// </summary>
    public Task GeneratePurchaseSampleTemplateAsync(string outputPath, CancellationToken ct = default)
    {
        // 示例行 1：送货偏轻（1.40 < 1.44），按送货重量 1.40kg 计价，偏差 = -0.04kg，税率 13%
        decimal item1Gross = FinanceMath.RoundAmount(100m * FinanceMath.RoundMetric(1.40m * 10.55m)); // 1477.00
        decimal item1Net = FinanceMath.RoundAmount(item1Gross / 1.13m);                                // 1307.08
        decimal item1Tax = item1Gross - item1Net;                                                      // 169.92

        // 示例行 2：送货超重（2.10 > 2.00），按图纸重量 2.00kg 封顶计价，偏差 = 0，税率 13%
        decimal item2Gross = FinanceMath.RoundAmount(50m * FinanceMath.RoundMetric(2.00m * 12.00m));   // 1200.00
        decimal item2Net = FinanceMath.RoundAmount(item2Gross / 1.13m);                                // 1061.95
        decimal item2Tax = item2Gross - item2Net;                                                      // 138.05

        decimal declaredGrossTotal = FinanceMath.RoundAmount(item1Gross + item2Gross);                 // 2677.00

        IReadOnlyList<FormatAVoucherBlock> sampleVouchers =
        [
            new FormatAVoucherBlock(
                DocNo: "PK-2026-12-00001",
                DocDate: new DateOnly(2026, 12, 18),
                DocType: "估价冲回",
                SupplierName: "示例精密机械有限公司",
                InvoiceNo: "DEMO-INV-0001",
                DeclaredGrossTotal: declaredGrossTotal,
                Items:
                [
                    new FormatAItemRow(
                        SourceRowNo: 1,
                        WarehouseName: "示例仓库",
                        MaterialName: "示例焊合件A",
                        Spec: "DEMO-SPEC-001",
                        Unit: "件",
                        Quantity: 100m,
                        TaxInclusiveUnitPrice: 14.77m,
                        NetAmount: item1Net,
                        TaxRate: 0.13m,
                        TaxAmount: item1Tax,
                        GrossAmount: item1Gross,
                        RefDocNo: "PV-2026-04-00001",
                        DeliveryWeight: 1.40m,
                        DrawingWeight: 1.44m,
                        PricePerKg: 10.55m,
                        UnitWeightDeviation: -0.04m),
                    new FormatAItemRow(
                        SourceRowNo: 2,
                        WarehouseName: "示例仓库",
                        MaterialName: "示例支架件B",
                        Spec: "DEMO-SPEC-002",
                        Unit: "件",
                        Quantity: 50m,
                        TaxInclusiveUnitPrice: 24.00m,
                        NetAmount: item2Net,
                        TaxRate: 0.13m,
                        TaxAmount: item2Tax,
                        GrossAmount: item2Gross,
                        RefDocNo: "PV-2026-05-00002",
                        DeliveryWeight: 2.10m,
                        DrawingWeight: 2.00m,
                        PricePerKg: 12.00m,
                        UnitWeightDeviation: 0m)
                ])
        ];

        return _standardVoucherCodec.ExportAsync(outputPath, sampleVouchers, ct);
    }

    private static void EnsureParentDir(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }
}
