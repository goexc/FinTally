using ClosedXML.Excel;
using FinTally.Application.Abstractions;

namespace FinTally.Infrastructure.Excel;

/// <summary>
/// 一键生成标准空白导入模板（物料表模板与第三方采购开单示例模板）。
/// </summary>
public sealed class ExcelTemplateGenerator : IExcelTemplateGenerator
{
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

            // 示例行 1：公斤封顶计价
            ws.Cell(2, 1).Value = "101";
            ExcelCellHelper.SetDateCell(ws.Cell(2, 2), new DateOnly(2026, 1, 5));
            ws.Cell(2, 3).Value = "盛祥机械";
            ws.Cell(2, 4).Value = "抱箍焊合";
            ws.Cell(2, 5).Style.NumberFormat.Format = "@";
            ws.Cell(2, 5).Value = "RGV3306010006";
            ws.Cell(2, 6).Value = 1.44m;
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(2, 6), ExcelNumericMetric.Weight);
            ws.Cell(2, 7).Value = 10.55m;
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

            // 示例行 2：按件固定单价
            ws.Cell(3, 1).Value = "102";
            ExcelCellHelper.SetDateCell(ws.Cell(3, 2), new DateOnly(2026, 1, 5));
            ws.Cell(3, 3).Value = "日照兴伟橡塑有限公司";
            ws.Cell(3, 4).Value = "胶板（WX）";
            ws.Cell(3, 5).Style.NumberFormat.Format = "@";
            ws.Cell(3, 5).Value = "GV03203010019";
            ws.Cell(3, 6).Value = 0m;
            ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(3, 6), ExcelNumericMetric.Weight);
            ws.Cell(3, 7).Value = 12.80m;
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
            ws.Columns().AdjustToContents();
            foreach (int dateCol in new[] { 2, 8, 9, 12 })
            {
                if (ws.Column(dateCol).Width < 13) ws.Column(dateCol).Width = 13;
            }
            ws.SheetView.FreezeRows(1);

            wb.SaveAs(outputPath);
        }, ct);
    }

    public Task GeneratePurchaseSampleTemplateAsync(string outputPath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureParentDir(outputPath);
            using var wb = new XLWorkbook();
            IXLWorksheet ws = wb.Worksheets.Add("Sheet1");
            ws.Style.Font.FontName = "宋体";
            ws.Style.Font.FontSize = 10;

            ws.Cell(1, 6).Value = "采购开单";
            ws.Cell(1, 6).Style.Font.Bold = true;
            ws.Cell(2, 2).Value = "审核";
            ws.Cell(2, 8).Value = "日期";
            ExcelCellHelper.SetDateCell(ws.Cell(2, 9), new DateOnly(2026, 12, 18));
            ws.Cell(2, 10).Value = "单号";
            ws.Cell(2, 11).Value = "PK-2026-12-00001";

            ws.Cell(4, 1).Value = "单据类型";
            ws.Cell(4, 2).Value = "估价冲回";
            ws.Cell(4, 3).Value = "供应商";
            ws.Cell(4, 4).Value = "诸城市盛祥机械有限公司";
            ws.Cell(5, 1).Value = "结算单位";
            ws.Cell(5, 2).Value = "诸城市盛祥机械有限公司";

            string[] headers =
            [
                "仓库名称", "货品名称", "规格", "单位", "数量",
                "单价", "税率", "税款", "货款", "引用单号",
                "备注", "附项"
            ];
            for (int c = 0; c < headers.Length; c++)
            {
                ws.Cell(6, c + 1).Value = headers[c];
                ws.Cell(6, c + 1).Style.Font.Bold = true;
            }

            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(6, 5), ExcelNumericMetric.Quantity);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(6, 6), ExcelNumericMetric.UnitPrice);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(6, 7), ExcelNumericMetric.TaxRate);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(6, 8), ExcelNumericMetric.TaxAmount);
            ExcelNumericColumnPalette.ApplyHeader(ws.Cell(6, 9), ExcelNumericMetric.NetAmount);

            // 示例行 1：备注栏含「1.40Kg/件」-> 自动提取送货重量 1.40kg 并按公斤计价
            ws.Cell(7, 1).Value = "公司仓库";
            ws.Cell(7, 2).Value = "抱箍焊合";
            ws.Cell(7, 3).Value = "RGV3306010006";
            ws.Cell(7, 4).Value = "件";
            ws.Cell(7, 5).Value = 100m;
            ws.Cell(7, 10).Value = "PV-2026-04-00161";
            ws.Cell(7, 11).Value = "1.40Kg/件";
            ws.Cell(7, 12).Value = ">>";

            // 示例行 2：备注栏为空 -> 自动按数量计价
            ws.Cell(8, 1).Value = "公司仓库";
            ws.Cell(8, 2).Value = "胶板（WX）";
            ws.Cell(8, 3).Value = "GV03203010019";
            ws.Cell(8, 4).Value = "件";
            ws.Cell(8, 5).Value = 50m;
            ws.Cell(8, 10).Value = "PV-2026-05-00201";
            ws.Cell(8, 11).Value = "";
            ws.Cell(8, 12).Value = ">>";

            for (int r = 7; r <= 8; r++)
            {
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 5), ExcelNumericMetric.Quantity);
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 6), ExcelNumericMetric.UnitPrice);
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 7), ExcelNumericMetric.TaxRate);
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 8), ExcelNumericMetric.TaxAmount);
                ExcelNumericColumnPalette.ApplyDataCell(ws.Cell(r, 9), ExcelNumericMetric.NetAmount);
            }

            ws.Cell(9, 1).Value = "合计";
            ws.Cell(9, 5).Value = 150m;
            ExcelNumericColumnPalette.ApplyTotalCell(ws.Cell(9, 5), ExcelNumericMetric.Quantity);
            ws.Cell(11, 1).Value = "制单人";
            ws.Cell(11, 2).Value = "财务制单员";
            ws.Cell(12, 1).Value = "审核人";
            ws.Cell(12, 2).Value = "财务审核员";

            ws.Columns().AdjustToContents();
            if (ws.Column(9).Width < 13) ws.Column(9).Width = 13;
            wb.SaveAs(outputPath);
        }, ct);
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
