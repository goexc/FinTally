using ClosedXML.Excel;

namespace FinTally.Infrastructure.Excel;

internal enum ExcelNumericMetric
{
    Quantity,
    Weight,
    WeightDeviation,
    BasePrice,
    UnitPrice,
    TaxRate,
    NetAmount,
    TaxAmount,
    GrossAmount,
    DiffAmount
}

/// <summary>
/// 与桌面端 App.xaml 完全一致的财务数值列分指标浅色配色规范：
/// 数量(天蓝)、重量(翠绿)、重量偏差(青绿)、公斤/批准价(琥珀黄)、含税单价(浅橙)、
/// 税率(石板灰)、非税金额(淡紫)、税额(青碧)、价税合计(重点钴蓝加粗)、差额/差异(浅玫瑰红加粗)。
/// </summary>
internal static class ExcelNumericColumnPalette
{
    private readonly record struct MetricStyleSpec(
        string HeaderFillHex,
        string CellFillHex,
        string FontHex,
        bool BoldOnData);

    private static MetricStyleSpec GetSpec(ExcelNumericMetric metric) => metric switch
    {
        ExcelNumericMetric.Quantity => new("#E0F2FE", "#F0F9FF", "#0369A1", false),
        ExcelNumericMetric.Weight => new("#D1FAE5", "#ECFDF5", "#047857", false),
        ExcelNumericMetric.WeightDeviation => new("#CCFBF1", "#F0FDFA", "#0F766E", false),
        ExcelNumericMetric.BasePrice => new("#FEF3C7", "#FEFCE8", "#92400E", false),
        ExcelNumericMetric.UnitPrice => new("#FED7AA", "#FFF3E6", "#C2410C", false),
        ExcelNumericMetric.TaxRate => new("#E2E8F0", "#F8FAFC", "#475569", false),
        ExcelNumericMetric.NetAmount => new("#EDE9FE", "#F5F3FF", "#6D28D9", false),
        ExcelNumericMetric.TaxAmount => new("#CFFAFE", "#ECFEFF", "#0E7490", false),
        ExcelNumericMetric.GrossAmount => new("#DBEAFE", "#EFF6FF", "#1D4ED8", true),
        ExcelNumericMetric.DiffAmount => new("#FFE4E6", "#FFF1F2", "#BE123C", true),
        _ => new("#E2E8F0", "#F8FAFC", "#334155", false)
    };

    public static void ApplyHeader(IXLCell cell, ExcelNumericMetric metric)
    {
        MetricStyleSpec spec = GetSpec(metric);
        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(spec.HeaderFillHex);
        cell.Style.Font.FontColor = XLColor.FromHtml(spec.FontHex);
        cell.Style.Font.Bold = true;
    }

    public static void ApplyDataCell(IXLCell cell, ExcelNumericMetric metric)
    {
        MetricStyleSpec spec = GetSpec(metric);
        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(spec.CellFillHex);
        cell.Style.Font.FontColor = XLColor.FromHtml(spec.FontHex);
        if (spec.BoldOnData)
        {
            cell.Style.Font.Bold = true;
        }
    }

    public static void ApplyTotalCell(IXLCell cell, ExcelNumericMetric metric)
    {
        MetricStyleSpec spec = GetSpec(metric);
        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(spec.HeaderFillHex);
        cell.Style.Font.FontColor = XLColor.FromHtml(spec.FontHex);
        cell.Style.Font.Bold = true;
    }
}
